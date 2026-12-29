using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using RuneshapePriceChecker.App;
using RuneshapePriceChecker.App.Dashboard;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Overlay;
using RuneshapePriceChecker.Pricing;
using RuneshapePriceChecker.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

try
{
    AppSettingsBootstrapper.EnsureExists();
    AppSettingsBootstrapper.TryRecoverBugReportSnapshot();
    CrashLogger.PrepareSession();

    var bootstrapConfiguration = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("config/appsettings.json", optional: false, reloadOnChange: false)
        .AddCommandLine(args)
        .Build();
#pragma warning disable CA2000 // Providers live for the entire application lifetime and are disposed during shutdown.
    var fileLogProvider = new FileLogProvider();
    var entryAssembly = Assembly.GetEntryAssembly();
    var releaseVersion = entryAssembly?.GetName().Version?.ToString() ?? "unknown";
    var sentryDsn = entryAssembly?.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => string.Equals(attribute.Key, "SentryDsn", StringComparison.Ordinal))?.Value ?? string.Empty;
    var sentryReporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
        bootstrapConfiguration.GetValue("App:SendAutomaticCrashReports", true),
        sentryDsn,
        $"runeshape-price-checker@{releaseVersion}",
        "production",
        SentryPaths.DatabaseDirectory,
        SentryPaths.HandlerPath,
        fileLogProvider.CurrentLogPath,
        fileLogProvider.PreviousLogPath,
        CrashLogger.CurrentManagedCrashPath,
        SentryPaths.ContextPath));
    CrashLogger.CrashReportWritten = sentryReporter.AttachCrashReport;
#pragma warning restore CA2000

    // Sentry Native reports fatal process crashes; these handlers only preserve local diagnostic context.
    AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
    {
        var ex = args.ExceptionObject as Exception;
        if (args.IsTerminating)
            CrashLogger.WriteCrash("AppDomain unhandled exception", ex);
        else
            CrashLogger.WriteCaught("AppDomain non-terminating exception", ex);
    };

    TaskScheduler.UnobservedTaskException += (sender, args) =>
    {
        CrashLogger.WriteCaught("Unobserved task exception", args.Exception);
        args.SetObserved();
    };

    // Catch WinForms UI thread exceptions (OnPaint, event handlers, etc.) that WinForms
    // swallows internally without routing to AppDomain.UnhandledException.
    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
    Application.ThreadException += (sender, args) =>
    {
        CrashLogger.WriteCaught($"WinForms thread exception ({args.Exception.GetType().Name})", args.Exception);
    };

    if (args.Contains("--rpcservice"))
    {
        RpcServiceRunner.Run();
        return;
    }

    var suppressWarning = false;
    foreach (var a in args)
    {
        if (a.StartsWith("--App:SuppressAlreadyRunningWarning=", StringComparison.OrdinalIgnoreCase))
        {
            suppressWarning = true;
            break;
        }
    }
    if (!suppressWarning)
    {
        // Also check config file — post-update restarts won't have CLI args.
        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            if (File.Exists(cfgPath))
            {
                using var cfgDoc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (cfgDoc.RootElement.TryGetProperty("App", out var app) &&
                    app.TryGetProperty("SuppressAlreadyRunningWarning", out var sw) &&
                    sw.ValueKind == JsonValueKind.True)
                    suppressWarning = true;
            }
        }
        catch { }
    }

    Mutex? mutex = null;
    var createdNew = false;
#pragma warning disable CA2000 // Mutex held for app lifetime; disposed at program exit
    try
    {
        mutex = new Mutex(true, @"Global\RuneshapePriceChecker_SingleInstance", out createdNew);
    }
    catch (AbandonedMutexException ex)
    {
        mutex = ex.Mutex!;
        createdNew = false;
    }

    if (!createdNew && !suppressWarning)
    {
        var result = MessageBox.Show(
            "RuneshapePriceChecker is already running.\n\nYes = close the old instance and start a new one\nNo = do nothing",
            "Already Running",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (result == DialogResult.Yes)
        {
            var selfName = Process.GetCurrentProcess().ProcessName;
            var selfId = Environment.ProcessId;
            foreach (var pid in NativeMethods.FindProcessIdsByName(selfName))
            {
                if (pid == selfId) continue;
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    proc.Kill(); _ = proc.WaitForExit(3000);
                }
                catch { }
            }

            Thread.Sleep(500);

            mutex?.Dispose();
            mutex = new Mutex(true, @"Global\RuneshapePriceChecker_SingleInstance", out createdNew);
        }
        else
        {
            mutex?.Dispose();
            return;
        }
    }
#pragma warning restore CA2000

    // Auto-restart on crash: launch a hidden PowerShell watchdog that monitors
    // the app process and re-launches it if it exits with a non-zero exit code
    // (crash).  The watchdog is only launched for the initial instance — instances
    // started with --watchdog skip this to prevent recursion.
    if (!args.Contains("--watchdog"))
    {
        try
        {
            var cfgPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            if (File.Exists(cfgPath))
            {
                using var cfgDoc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (cfgDoc.RootElement.TryGetProperty("App", out var app) &&
                    app.TryGetProperty("AutoRestartOnCrash", out var ar) &&
                    ar.ValueKind == JsonValueKind.True)
                    AutoRestartHelper.StartWatchdog();
            }
        }
        catch { }
    }

    var dashboardSink = new DashboardLogSink();
    var dashboardLoggerProvider = new DashboardLoggerProvider(dashboardSink);
    var metricsCollector = new DebugMetricsCollector();
    var dashboardService = new DashboardService(dashboardSink, metricsCollector);
    var hostCts = new CancellationTokenSource();
    dashboardService.SetOnWindowClosed(hostCts.Cancel);
    dashboardService.Start();

    TryDeleteFile(Path.Combine(AppContext.BaseDirectory, "RuneshapePriceChecker.exe.old"));
    TryDeleteFile(Path.Combine(AppContext.BaseDirectory, "Update.exe"));

    var exeNewPath = Path.Combine(AppContext.BaseDirectory, "RuneshapePriceChecker.exe.new");
    if (File.Exists(exeNewPath))
    {
        var exePath = Path.Combine(AppContext.BaseDirectory, "RuneshapePriceChecker.exe");
        try { File.Delete(exePath); } catch { }
        try { File.Move(exeNewPath, exePath); } catch { }
    }

    var resolvedTesseractDataPath = TesseractBootstrapper.ResolveTessDataPath();

    var host = Host.CreateDefaultBuilder(args)
        .ConfigureHostOptions(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromSeconds(1);
        })
        .ConfigureAppConfiguration(config =>
        {
            _ = config.SetBasePath(AppContext.BaseDirectory);
            _ = config.AddJsonFile("config/appsettings.json", optional: false, reloadOnChange: true);
            _ = config.AddCommandLine(args);
        })
        .ConfigureServices((context, services) =>
        {
            MetadataGate.Initialize(context.Configuration.GetValue<bool>("App:UseMetadataSerialization"));

            _ = services.Configure<AppOptions>(context.Configuration.GetSection("App"));
            _ = services.Configure<UpdateOptions>(context.Configuration.GetSection("Update"));
            _ = services.Configure<WindowOptions>(context.Configuration.GetSection("Window"));

            _ = services.AddHostedService<UpdateChecker>();

            _ = services.AddSingleton(dashboardSink);
            _ = services.AddSingleton(dashboardService);
            _ = services.AddSingleton(metricsCollector);
            _ = services.AddSingleton(sentryReporter);
            _ = services.AddSingleton<CrashReportingContextService>();
            _ = services.AddHostedService(sp => sp.GetRequiredService<CrashReportingContextService>());

            _ = services.AddOptions<PricingCacheOptions>()
                .Bind(context.Configuration.GetSection("Pricing"))
                .Validate(options =>
                    !string.IsNullOrWhiteSpace(options.PricingSource) &&
                    !string.IsNullOrWhiteSpace(options.League) &&
                    options.RedThreshold >= 0m &&
                    options.OrangeThreshold > options.RedThreshold &&
                    options.GreenThreshold > options.OrangeThreshold &&
                    (string.Equals(options.DisplayCurrency, "chaos", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(options.DisplayCurrency, "exalt", StringComparison.OrdinalIgnoreCase)),
                    "Pricing configuration is invalid. Check appsettings.json:Pricing values.")
                .ValidateOnStart();
            _ = services.AddOptions<OcrOptions>()
                .Bind(context.Configuration.GetSection("OCR"));
            _ = services.PostConfigure<OcrOptions>(options =>
            {
                options.TesseractDataPath = resolvedTesseractDataPath;
            });

            _ = services.AddHttpClient<PoeNinjaClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
            });
            _ = services.AddHttpClient<Poe2ScoutClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
            });
            _ = services.AddHttpClient("GitHub", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(60);
                client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("RuneshapePriceChecker", "1.0"));
                client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                var token = context.Configuration["Update:GitHubToken"];
                if (!string.IsNullOrWhiteSpace(token))
                    client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            });

            _ = services.AddSingleton<IPricingSource, PricingSourceRouter>();

            _ = services.AddSingleton<Poe2WindowResolutionService>();
            _ = services.AddSingleton<IPoe2WindowResolutionProvider>(sp => sp.GetRequiredService<Poe2WindowResolutionService>());

            _ = services.AddSingleton<OcrLeagueWindowReader>();
            _ = services.AddSingleton<PricingOverlayRenderer>();
            _ = services.AddSingleton(sp =>
            {
                var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");
                var logger = sp.GetRequiredService<ILogger<TranslationCache>>();
                return new TranslationCache(client, logger);
            });
            _ = services.AddSingleton<ItemNameTranslator>();

            _ = services.AddSingleton<InMemoryPricingCache>();

            _ = services.AddHostedService(sp => sp.GetRequiredService<Poe2WindowResolutionService>());
            _ = services.AddHostedService<SettingsController>();
            _ = services.AddSingleton<BannerService>();
            _ = services.AddSingleton<DebugOverlayService>();
            _ = services.AddHostedService(sp => sp.GetRequiredService<DebugOverlayService>());
            _ = services.AddHostedService<PricingCacheRefreshWorker>();
            _ = services.AddHostedService<LeaguePricingWorker>();
        })
        .ConfigureLogging((context, logging) =>
        {
            var logLevelStr = context.Configuration["App:LogLevel"] ?? "Information";
            var minLevel = Enum.TryParse<LogLevel>(logLevelStr, ignoreCase: true, out var parsed)
                ? parsed : LogLevel.Information;

            _ = logging.ClearProviders();
            _ = logging.AddProvider(dashboardLoggerProvider);
            _ = logging.AddProvider(fileLogProvider);
            _ = logging.AddSimpleConsole(options =>
            {
                options.TimestampFormat = "HH:mm:ss.fff ";
                options.SingleLine = true;
            });
            CrashLogger.MinimumLogLevel = minLevel;
            _ = logging.AddFilter((category, level) => level >= CrashLogger.MinimumLogLevel);
            _ = logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
            _ = logging.AddFilter("Microsoft.Extensions.Http.DefaultHttpClientFactory", LogLevel.Warning);
            _ = logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Error);
        })
        .Build();

    var crashContext = host.Services.GetRequiredService<CrashReportingContextService>();
    CrashLogger.CrashReportWritten = path =>
    {
        crashContext.RefreshForCrash();
        sentryReporter.AttachCrashReport(path);
    };
    crashContext.RefreshForCrash();

    // Inject logger into static Poe2ConfigFile so config-file reads are visible in logs
    Poe2ConfigFile.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Poe2ConfigFile"));
    RpcServiceRunner.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RpcServiceRunner"));
    LeagueListService.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LeagueListService"));
    LosslessScaling.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LosslessScaling"));
    AutoRestartHelper.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AutoRestart"));
    OcrPipeline.SetLogger(host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OcrPipeline"));

    var debugOverlay = host.Services.GetRequiredService<DebugOverlayService>();
    dashboardService.SetReRunSetupTrigger(debugOverlay.RunInitialSetup);
    var backgroundServices = host.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();
    var ocrWorker = backgroundServices.OfType<LeaguePricingWorker>().Single();
    var windowProvider = host.Services.GetRequiredService<IPoe2WindowResolutionProvider>();
    metricsCollector.ConfigureActivity(() => backgroundServices.Select(service => new ServiceActivity(
        service.GetType().Name switch
        {
            "LeaguePricingWorker" => "OCR and pricing",
            "PricingCacheRefreshWorker" => "Price updates",
            "Poe2WindowResolutionService" => "Game window detection",
            "DebugOverlayService" => "Debug overlay service",
            "SettingsController" => "Settings monitoring",
            var name => name
        }, HostedServiceActivity.GetState(service))).ToArray(), () =>
    {
        var workerState = HostedServiceActivity.GetState(ocrWorker);
        if (workerState != "Running") return workerState;
        if (debugOverlay.IsSetupInProgress) return "Paused: setup";
        if (!windowProvider.IsPoe2WindowForeground) return "Paused: game not in foreground";
        if (windowProvider.CurrentCaptureRegion is null) return "Paused: no scan region";
        return "Monitoring game";
    });

    var bugReportLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger<BugReportService>();
    var ocrOptions = host.Services.GetRequiredService<IOptionsMonitor<OcrOptions>>();
    var bugReportService = new BugReportService(dashboardService, bugReportLogger, ocrOptions);
    dashboardService.SetBugReportTrigger(bugReportService.StartBugReportFlow);

    _ = host.Services.GetRequiredService<IOptionsMonitor<AppOptions>>()
        .OnChange(opts => CrashLogger.MinimumLogLevel = opts.LogLevel);

    if (!args.Contains("--watchdog"))
    {
        var appOptionsMon = host.Services.GetRequiredService<IOptionsMonitor<AppOptions>>();
        var changeLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AutoRestart");
        _ = appOptionsMon.OnChange(opts =>
        {
            changeLogger.LogTrace("AutoRestart: OnChange fired, AutoRestartOnCrash={Enabled}", opts.AutoRestartOnCrash);
            if (opts.AutoRestartOnCrash)
                AutoRestartHelper.StartWatchdog();
            else
                AutoRestartHelper.StopWatchdog();
        });
        // Log initial state
        var initial = appOptionsMon.CurrentValue;
        var initLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AutoRestart");
        initLogger.LogTrace("AutoRestart: initial state = {Enabled}, has --watchdog = {Watchdog}",
            initial.AutoRestartOnCrash, args.Contains("--watchdog"));
    }

    // Watch for translations.json changes so user edits take effect immediately
    var translator = host.Services.GetRequiredService<ItemNameTranslator>();
    translator.WatchForChanges();

    // Seed metrics collector with config values
    try
    {
        var metricsCfgPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
        if (File.Exists(metricsCfgPath))
        {
            using var cfgDoc = JsonDocument.Parse(File.ReadAllText(metricsCfgPath));
            var root = cfgDoc.RootElement;
            if (root.TryGetProperty("Pricing", out var pricing))
            {
                if (pricing.TryGetProperty("PricingSource", out var ps))
                    metricsCollector.PricingSource = ps.GetString() ?? "poe2scout";
                if (pricing.TryGetProperty("League", out var lg))
                    metricsCollector.CurrentLeague = lg.GetString() ?? "";
            }
        }
    }
    catch { }

    // Clean up old directory layouts from before v1.0.2
    foreach (var staleDir in new[] { "tesseract", "ocr-debug" })
    {
        var path = Path.Combine(AppContext.BaseDirectory, staleDir);
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    var ocrReader = host.Services.GetRequiredService<OcrLeagueWindowReader>();
    try
    {
        ocrReader.Warmup();
    }
    catch (Exception ex)
    {
        dashboardSink.Emit($"Tesseract warmup failed: {ex.Message}", "amber");
        dashboardService.SetStatus($"Tesseract warmup failed: {ex.Message}", "amber");
    }

    dashboardService.SetOnWindowLoaded(() =>
    {
        if (debugOverlay.NeedsInitialSetup())
            debugOverlay.RunInitialSetup();
    });

    try
    {
        await host.RunAsync(hostCts.Token).ConfigureAwait(false);
    }
    catch (Exception ex) when (!hostCts.Token.IsCancellationRequested)
    {
        CrashLogger.WriteCrash("Host.RunAsync threw an unhandled exception", ex);
        throw; // Still let the process terminate — this is a crash
    }

    AutoRestartHelper.StopWatchdog();
    dashboardService.Stop();
    dashboardService.Dispose();
    dashboardLoggerProvider.Dispose();
    dashboardSink.Dispose();
    hostCts.Dispose();
    mutex?.Dispose();
    sentryReporter.Dispose();
    try
    {
        File.Delete(SentryPaths.ContextPath);
        Directory.Delete(Path.GetDirectoryName(SentryPaths.ContextPath)!);
    }
    catch { }

    static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
catch (Exception ex)
{
    try { CrashLogger.WriteCrash("Application entry point threw an unhandled exception", ex); } catch { }
    throw;
}
