using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.App.Dashboard;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Startup;

namespace RuneshapePriceChecker.App;

internal sealed class BugReportService(
    DashboardService dashboard,
    ILogger<BugReportService> logger,
    IOptionsMonitor<OcrOptions> ocrOptions)
{
    internal static bool IsTestMode
    {
        get
        {
            foreach (var a in Environment.GetCommandLineArgs())
                if (string.Equals(a, "--App:TestMode=true", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    private const string GitHubRepo = "Barragek0/RuneshapePriceChecker";
    private static readonly string BackupFileName = $"bug-report-snapshot.{DateTime.Now:yyyyMMdd-HHmmss}.json";

    private string? _settingsBackupPath;
    private LogLevel _originalLogLevel = LogLevel.Information;

    public void StartBugReportFlow()
    {
        try
        {
            var configDir = Path.Combine(AppContext.BaseDirectory, "config");
            var configPath = Path.Combine(configDir, "appsettings.json");
            if (!File.Exists(configPath))
            {
                logger.LogError("Bug report: appsettings.json not found at {Path}", configPath);
                dashboard.LogError("Bug report: settings file not found — cannot proceed.");
                return;
            }

            _settingsBackupPath = Path.Combine(configDir, BackupFileName);
            File.Copy(configPath, _settingsBackupPath, overwrite: true);

            // Snapshot the current effective log level so we can restore it later.
            _originalLogLevel = CrashLogger.MinimumLogLevel;

            EnableDiagnosticMode(configPath);

            dashboard.SetOnBugReportContinue(OnBugReportContinue);
            dashboard.SetOnBugReportDone(FinishAndRestore);
            dashboard.SetOnBugReportCancel(FinishAndRestore);
            dashboard.ShowBugReportPrompt();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bug report: failed to start flow: {Context}", ErrorContext.FromException(ex));
            dashboard.LogError($"Bug report: {ex.Message}");
        }
    }

    private void OnBugReportContinue(string title, string description)
    {
        try
        {
            dashboard.SetStatus("Collecting bug report data…", "amber");

            var outputDir = PrepareOutputDirectory();
            var fileCount = CollectData(outputDir);

            // Zip into the parent directory first (to avoid locking conflicts
            // when the .zip is inside the source directory), then move it in.
            var stamp = new DirectoryInfo(outputDir).Name;
            var zipName = stamp + ".zip";
            var parentDir = Path.GetDirectoryName(outputDir)!;
            var tempZip = Path.Combine(parentDir, zipName);
            if (File.Exists(tempZip)) File.Delete(tempZip);
            ZipFile.CreateFromDirectory(outputDir, tempZip);

            // Delete source files individually — safer than recursive Directory.Delete
            // which can fail silently when files are locked, leaving stale artifacts.
            foreach (var f in Directory.GetFiles(outputDir))
                try { File.Delete(f); } catch { }

            File.Move(tempZip, Path.Combine(outputDir, zipName));

            if (!IsTestMode)
            {
                OpenUrl(BuildGitHubIssueUrl(title, description));
                OpenFolderInExplorer(Path.Combine(outputDir, zipName));
            }

            dashboard.ShowBugReportDataCollected(fileCount, zipName, () => OpenFolderInExplorer(Path.Combine(outputDir, zipName)));
            dashboard.SetStatus("Bug report data collected — complete the issue on GitHub", "green");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bug report: data collection failed: {Context}", ErrorContext.FromException(ex));
            dashboard.LogError($"Bug report: {ex.Message}");
            FinishAndRestore();
        }
    }

    private void FinishAndRestore()
    {
        RestoreSettings();
        dashboard.HideBugReportAll();
    }

    private void EnableDiagnosticMode(string configPath)
    {
        try
        {
            var json = File.ReadAllText(configPath, Encoding.UTF8);
            if (JsonNode.Parse(json) is not JsonObject root) return;

            root["App"] ??= new JsonObject();
            if (root["App"] is JsonObject app)
                app["LogLevel"] = "Trace";

            CrashLogger.MinimumLogLevel = LogLevel.Trace;

            root["OCR"] ??= new JsonObject();
            if (root["OCR"] is JsonObject ocr)
            {
                ocr["DebugOverlay"] = true;
                ocr["SaveDebugImages"] = true;
                ocr["DebugImageIntervalSeconds"] = 1;
            }

            if (root["App"] is JsonObject app2)
                app2["AlwaysOnTop"] = true;

            var newJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
            File.WriteAllText(configPath, newJson, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bug report: failed to enable diagnostic mode: {Context}", ErrorContext.FromException(ex));
        }
    }

    private void RestoreSettings()
    {
        if (_settingsBackupPath is null || !File.Exists(_settingsBackupPath)) return;

        try
        {
            var configPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            File.Copy(_settingsBackupPath, configPath, overwrite: true);
            File.Delete(_settingsBackupPath);
            _settingsBackupPath = null;

            // Restore the runtime log level to its pre-bug-report value.
            CrashLogger.MinimumLogLevel = _originalLogLevel;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bug report: failed to restore settings: {Context}", ErrorContext.FromException(ex));
        }
    }

    private static string PrepareOutputDirectory()
    {
        var reportsDir = Path.Combine(AppContext.BaseDirectory, "logs", "bug-reports");
        _ = Directory.CreateDirectory(reportsDir);

        // Keep last 5 bug-reports
        foreach (var stale in Directory.GetDirectories(reportsDir)
            .OrderByDescending(d => d).Skip(5))
        {
            try { Directory.Delete(stale, recursive: true); } catch { }
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var dir = Path.Combine(reportsDir, $"bug-report-{stamp}");
        _ = Directory.CreateDirectory(dir);

        // If this exact path already existed (same-second collision), empty it first.
        foreach (var f in Directory.GetFiles(dir))
            try { File.Delete(f); } catch { }

        return dir;
    }

    private int CollectData(string outputDir)
    {
        var count = 0;
        var logsDir = Path.Combine(AppContext.BaseDirectory, "logs");

        if (!Directory.Exists(logsDir)) logsDir = Directory.CreateDirectory(logsDir).FullName;

        count += CopyRecentDiagnosticFiles(logsDir, outputDir);

        // Debug images — only from the actively used OCR backend.
        // Config always stores "windows" or "tesseract" (no "auto" in the UI).
        var cfg = ocrOptions.CurrentValue.OcrBackend;
        var be = string.Equals(cfg, "tesseract", StringComparison.OrdinalIgnoreCase) ? "tesseract"
            : Environment.OSVersion.Version.Build < 17763 ? "tesseract"
            : "windows";
        var imagesDir = Path.Combine(AppContext.BaseDirectory, "ocr", be, "images");
        if (Directory.Exists(imagesDir))
        {
            foreach (var img in Directory.GetFiles(imagesDir, "*.png")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(10))
            {
                try { File.Copy(img, Path.Combine(outputDir, Path.GetFileName(img))); count++; } catch { /* best effort */ }
            }
        }

        // System info
        WriteSystemInfo(outputDir);
        count++;

        return count;
    }

    internal static int CopyRecentDiagnosticFiles(string logsDir, string outputDir)
    {
        var count = 0;
        foreach (var pattern in new[] { "*-log.txt", "*-crash.txt", "*-caught.txt", "*-update.txt" })
        {
            var files = Directory.GetFiles(logsDir, pattern, SearchOption.TopDirectoryOnly)
                .Where(path => !Path.GetFileName(path).Equals("managed-crash.txt", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(3);
            foreach (var path in files)
            {
                string[] segments = pattern == "*-log.txt" ? [path, path + ".previous"] : [path];
                foreach (var file in segments)
                {
                    if (!File.Exists(file)) continue;
                    try { File.Copy(file, Path.Combine(outputDir, Path.GetFileName(file))); count++; } catch { /* best effort */ }
                }
            }
        }

        var managedCrashes = Directory.GetDirectories(logsDir, "session-*", SearchOption.TopDirectoryOnly)
            .Select(dir => Path.Combine(dir, "managed-crash.txt"))
            .Append(Path.Combine(logsDir, "managed-crash.txt"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(3);
        foreach (var path in managedCrashes)
        {
            var dir = Path.GetDirectoryName(path)!;
            var name = string.Equals(dir, logsDir, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(path) : $"{Path.GetFileName(dir)}-managed-crash.txt";
            try { File.Copy(path, Path.Combine(outputDir, name)); count++; } catch { /* best effort */ }
        }
        return count;
    }

    private void WriteSystemInfo(string outputDir)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== System Information ===");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Date: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"App Version: {GetAppVersion()}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"OS: {Environment.OSVersion}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"64-bit OS: {Environment.Is64BitOperatingSystem}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"64-bit Process: {Environment.Is64BitProcess}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Processors: {Environment.ProcessorCount}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Working Set: {Environment.WorkingSet / 1024 / 1024} MB");
            sb.AppendLine(CultureInfo.InvariantCulture, $"CLR Version: {Environment.Version}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Current Directory: {Environment.CurrentDirectory}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Base Directory: {AppContext.BaseDirectory}");
            sb.AppendLine();
            sb.AppendLine("=== Installed .NET Runtimes ===");
            sb.AppendLine(GetDotnetInfo());
            sb.AppendLine();
            sb.AppendLine("=== Settings Snapshot ===");
            if (_settingsBackupPath is not null && File.Exists(_settingsBackupPath))
                sb.AppendLine(SafeSettingsSnapshot(File.ReadAllText(_settingsBackupPath, Encoding.UTF8)));

            File.WriteAllText(Path.Combine(outputDir, "system-info.txt"), sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Bug report: failed to write system info.");
        }
    }

    internal static string SafeSettingsSnapshot(string json)
    {
        try
        {
            var root = JsonNode.Parse(json);
            var result = new JsonObject();
            foreach (var (section, keys) in new (string, string[])[]
            {
                ("App", ["LogLevel", "BringToForeground", "AlwaysOnTop", "RememberDebugPanel", "CloseWithPoE2", "OpenWithPoE2", "AutoRestartOnCrash", "SendAutomaticCrashReports", "UseMetadataSerialization", "AllOverlaysDisabled", "PricingOverlay", "Banner", "ForceUpdateAvailable", "AutoApplyUpdate", "TestMode"]),
                ("Pricing", ["PricingSource", "League", "FirstLeagueCheckPending", "AutoPriceThresholds", "RedThreshold", "OrangeThreshold", "GreenThreshold", "DisplayCurrency", "TradeVolumeWarning", "TradeVolumeMatchColor", "TradeVolumeBanner"]),
                ("OCR", ["Language", "SaveDebugImages", "DebugOverlay", "HideDebugOverlayWhenInterfaceNotDetected", "OcrBackend", "CaptureMode", "EnableImagePreprocessing", "BinarizationThreshold", "EnableTextColorFiltering", "HdrMode", "TextColorTargetR", "TextColorTargetG", "TextColorTargetB", "TextColorTolerance", "TextColorMaxLuminance", "TextColorMaxChannelSpread", "DebugImageIntervalSeconds", "OcrEngineMode", "ScanIntervalMs", "BypassOcrCache", "PerfMetricsInterval", "OverlayScale", "PanelLeftFraction", "PanelRightFraction", "PanelTopRowFraction", "PanelBrightnessThreshold", "PanelBlackPixelMaxSum", "PanelMinBlackPixels"]),
                ("Update", ["AutoUpdate", "IgnorePrereleases"]),
                ("Window", ["InitialSetupComplete", "CustomOffsetX", "CustomOffsetY", "CustomWidth", "CustomHeight"]),
                ("Changelog", ["Version", "Shown"])
            })
            {
                if (root?[section] is not JsonObject source) continue;
                var target = new JsonObject();
                foreach (var key in keys)
                {
                    if (!source.TryGetPropertyValue(key, out var value)) continue;
                    if (value is null) { target[key] = null; continue; }
                    var kind = value.GetValueKind();
                    if (kind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)
                        target[key] = value.DeepClone();
                    else if (kind == JsonValueKind.String && IsSafeSettingValue(key, value.GetValue<string>()))
                        target[key] = value.DeepClone();
                }
                result[section] = target;
            }
            foreach (var (section, key, names) in new (string, string, string[])[]
            {
                ("OCR", "DebugOverlayElements", ["CaptureFrame", "CropBounds", "DetectedRows", "RejectedRows", "TextBoundary", "CaptureStatus", "OcrText", "TranslatedText", "BannerOutline"]),
                ("Window", "ControllerFrame", ["OffsetX", "OffsetY", "Width", "Height"])
            })
            {
                if (root?[section]?[key] is not JsonObject source || result[section] is not JsonObject target) continue;
                var nested = new JsonObject();
                foreach (var name in names)
                    if (source[name] is { } value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number)
                        nested[name] = value.DeepClone();
                target[key] = nested;
            }
            return result.ToJsonString(new() { WriteIndented = true });
        }
        catch { return "(settings unavailable)"; }
    }

    private static bool IsSafeSettingValue(string key, string value)
    {
        value = value.ToLowerInvariant();
        return key switch
        {
            "League" => true,
            "Version" => Version.TryParse(value, out _),
            "LogLevel" => value is "trace" or "debug" or "information" or "warning" or "error" or "critical" or "none",
            "PricingSource" => value is "poe2scout" or "poe.ninja",
            "DisplayCurrency" => value is "chaos" or "exalt",
            "OcrBackend" => value is "windows" or "tesseract",
            "CaptureMode" => value is "printwindow" or "desktop" or "wgc" or "dxgi",
            "Language" => value is "eng" or "fra" or "deu" or "spa" or "por" or "rus" or "kor" or "jpn" or "chi_tra",
            _ => false
        };
    }

    internal static string BuildGitHubIssueUrl(string title, string description)
    {
        if (!DashboardWindow.IsBugReportDetailsValid(title, description))
            throw new ArgumentException("The title must contain at least 10 characters and the description at least 5 characters.");

        var body = "**Describe the bug**\n" + description.Trim() + "\n\n**Diagnostic report**\nAttach the ZIP file from the app here.";
        return $"https://github.com/{GitHubRepo}/issues/new?title={Uri.EscapeDataString(title.Trim())}&body={Uri.EscapeDataString(body)}&assignees=Barragek0&labels=bug";
    }

    private static void OpenFolderInExplorer(string zipPath)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{zipPath}\"",
                    UseShellExecute = true
                }
            };
            _ = proc.Start();
        }
        catch (Exception ex)
        {
            // Non-critical — logging is enough
            try { System.Diagnostics.Debug.WriteLine($"Failed to open folder: {ex.Message}"); } catch { }
        }
    }

    private static void OpenUrl(string url)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                }
            };
            _ = proc.Start();
        }
        catch (Exception ex)
        {
            // Fallback: try cmd /c start
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "cmd",
                        Arguments = $"/c start \"\" \"{url}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                _ = proc.Start();
            }
            catch
            {
                throw new InvalidOperationException($"Could not open browser. Please manually open:\n{url}", ex);
            }
        }
    }

    private static string GetAppVersion()
    {
        try
        {
            var asm = typeof(BugReportService).Assembly;
            var ver = asm.GetName().Version;
            return ver?.ToString() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private static string GetDotnetInfo()
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = "--list-runtimes",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                }
            };
            _ = proc.Start();
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            var runtimes = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.IndexOf(" [", StringComparison.Ordinal) is var end && end > 0 ? line[..end].Trim() : null)
                .Where(line => line is not null);
            var result = string.Join(Environment.NewLine, runtimes);
            return result.Length == 0 ? "(not available)" : result;
        }
        catch
        {
            return "(not available)";
        }
    }
}
