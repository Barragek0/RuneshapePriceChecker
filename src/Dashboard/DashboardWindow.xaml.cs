using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace RuneshapePriceChecker.App.Dashboard;

public sealed partial class DashboardWindow : Window
{
    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNoactivate = 0x0010;

    // Cached LS check — Process.GetProcessesByName is expensive
    private static readonly TimeSpan LsCheckInterval = TimeSpan.FromSeconds(5);
    private static bool _cachedLsRunning;
    private static DateTime _lastLsCheckAt = DateTime.MinValue;

    private static bool IsLosslessScalingRunning()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastLsCheckAt) < LsCheckInterval)
            return _cachedLsRunning;
        _lastLsCheckAt = now;
        try
        {
            var hwnd = FindWindow(null, "Lossless Scaling");
            _cachedLsRunning = hwnd != IntPtr.Zero;
        }
        catch { _cachedLsRunning = false; }
        return _cachedLsRunning;
    }
    private static readonly IntPtr HwndTopmost = new(-1);

    private static long _cachedWorkingSetMb;
    private static DateTime _lastWorkingSetCheck = DateTime.MinValue;
    private static readonly TimeSpan WorkingSetRefreshInterval = TimeSpan.FromSeconds(3);

    private static long GetPrivateWorkingSetMb()
    {
        // Start a background refresh if cache is stale, but always return the cached value.
        if ((DateTime.UtcNow - _lastWorkingSetCheck) >= WorkingSetRefreshInterval)
            _ = Task.Run(RefreshWorkingSetCache);
        return _cachedWorkingSetMb;
    }

    private static void RefreshWorkingSetCache()
    {
        // Re-check inside the background task so multiple rapid callers don't queue work.
        if ((DateTime.UtcNow - _lastWorkingSetCheck) < WorkingSetRefreshInterval)
            return;
        _lastWorkingSetCheck = DateTime.UtcNow;

        try
        {
            var pid = Environment.ProcessId;
            var scope = new System.Management.ManagementScope(@"\\.\root\cimv2");
            var query = new System.Management.ObjectQuery(
                $"SELECT WorkingSetPrivate FROM Win32_PerfFormattedData_PerfProc_Process WHERE IDProcess = {pid}");
            using var searcher = new System.Management.ManagementObjectSearcher(scope, query);
            using var results = searcher.Get();
            foreach (System.Management.ManagementBaseObject obj in results)
            {
                var val = obj["WorkingSetPrivate"];
                if (val is not null)
                {
                    _cachedWorkingSetMb = Convert.ToInt64(val, CultureInfo.InvariantCulture) / (1024 * 1024);
                    return;
                }
            }
        }
        catch { }
        _cachedWorkingSetMb = 0;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, char[] lpString, int nMaxCount);



    private const uint GwHwndfirst = 0;
    private IntPtr _windowHandle;
    private readonly DashboardLogSink _sink;
    private readonly ILogger<DashboardWindow>? _logger;
    private readonly DashboardViewModel _vm;
    private readonly double _baseWindowWidth = 520;
    private readonly double _baseWindowHeight = 702;
    private const double DebugPanelWidth = 440;
    private bool _loading;
    private readonly bool _hdrReady;
    private enum ContentState { Log, Settings, Changelog }
    private ContentState _previousContentState = ContentState.Log;

    private bool _setupPending;
    private bool _bugReportPending;
    private bool _settingsVisible;
    private bool _debugPanelOpen;
    private DispatcherTimer? _moveResizeTimer;
    private DateTime _statusLockedUntil = DateTime.MinValue;
    private readonly DebugMetricsCollector? _metrics;
    private DispatcherTimer? _debugTimer;
    private DispatcherTimer? _languagePackTimer;
    private DispatcherTimer? _alwaysOnTopTimer;
    private DispatcherTimer? _setupPollTimer;
    private DispatcherTimer? _bugReportPollTimer;
    private Action? _onBugReportTrigger;
    private Action<string, string>? _onBugReportContinue;
    private Action? _openBugReportFolder;
    private Action? _onBugReportDone;
    private Action? _onBugReportCancel;
    private string? _pendingLanguageAppTag;
    private bool _saveQueued;
    private readonly Brush _greenBrush = null!;
    private readonly Brush _amberBrush = null!;
    private readonly Brush _redBrush = null!;
    private readonly Brush _textPrimaryBrush = null!;
    private readonly Brush _darkGreenBgBrush = null!;

    public ObservableCollection<LogEntryViewModel> LogEntries => _vm.LogEntries;

    public event Action? ChangelogShown;
    public event Action? ChangelogDismissed;

    internal bool IsChangelogVisible { get; private set; }
    internal static volatile bool IsUpdating;

    public DashboardWindow(DashboardLogSink sink, DebugMetricsCollector? metrics = null, ILogger<DashboardWindow>? logger = null)
    {
        _sink = sink;
        _metrics = metrics;
        _logger = logger;
        var configPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
        _vm = new DashboardViewModel(configPath);
        DataContext = this;
        InitializeComponent();
        Deactivated += Window_Deactivated;
        Opacity = 0;
        InitializeScale();
        LogList.DataContext = this;

        // Cache brushes once to avoid costly FindResource calls on every timer tick.
        // Use TryFindResource so a missing resource key doesn't crash the window.
        _greenBrush = TryFindResource("GreenBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(76, 175, 80));
        _amberBrush = TryFindResource("AmberBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(255, 193, 7));
        _redBrush = TryFindResource("RedBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(244, 67, 54));
        _textPrimaryBrush = TryFindResource("TextPrimary") as Brush ?? new SolidColorBrush(Color.FromRgb(220, 220, 220));
        _darkGreenBgBrush = TryFindResource("DarkGreenBgBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(30, 50, 30));

        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.2.2";
        var plusIdx = version.IndexOf('+');
        if (plusIdx >= 0) version = version[..plusIdx];
        VersionRun.Text = $"v{version}";

        _sink.OnLogEntry += entry =>
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                _vm.OnLogEntry(entry);
                if (!entry.Message.Contains("Windows OCR language pack", StringComparison.OrdinalIgnoreCase))
                    return;

                if (entry.Message.Contains("loaded successfully", StringComparison.OrdinalIgnoreCase))
                {
                    OcrLanguageWarning.Visibility = Visibility.Collapsed;
                    StopLanguagePackWatchdog();
                }
                else if (entry.Message.Contains("not installed", StringComparison.OrdinalIgnoreCase))
                {
                    OcrLanguageWarning.Visibility = Visibility.Visible;
                    // Extract Windows language tag from the first "(xx-XX)" in the message
                    var parenStart = entry.Message.IndexOf('(');
                    var parenEnd = entry.Message.IndexOf(')', parenStart + 1);
                    if (parenStart >= 0 && parenEnd > parenStart)
                    {
                        var winTag = entry.Message[(parenStart + 1)..parenEnd];
                        try
                        {
                            var culture = new CultureInfo(winTag);
                            WarningLanguageName.Text = culture.DisplayName;
                        }
                        catch
                        {
                            WarningLanguageName.Text = winTag;
                        }
                    }
                    // Store the app language code (e.g. "por") from the tag before the first "("
                    // so the watchdog can check when the pack is installed.
                    var langStart = entry.Message.IndexOf('\'');
                    var langEnd = langStart > 0 ? entry.Message.IndexOf('\'', langStart + 1) : -1;
                    _pendingLanguageAppTag = langStart > 0 && langEnd > langStart
                        ? entry.Message[(langStart + 1)..langEnd]
                        : null;
                    StartLanguagePackWatchdog();
                }
            });
        };

        // Re-register the background service on close so it's ready for next PoE2 session.
        // Register() handles the safety checks (kills stale instances, starts fresh).
        Closed += (_, _) =>
        {
            if (_vm.OpenWithPoE2 && !_loading)
            {
                RpcServiceRunner.SignalManualClose();
                _ = Task.Run(() => RpcServiceRunner.Register());
            }
        };

        foreach (var entry in _sink.Snapshot().Reverse())
            _vm.OnLogEntry(entry);

        PopulateOcrBackendCombo();
        PopulatePricingSourceCombo();
        PopulateLogLevelCombo();
        PopulateCaptureModeCombo();
        _vm.LoadSettings();
        SyncUiFromViewModel();
        _hdrReady = true;
        UpdatePricingSourceWarning();
        // Don't re-register the background service on startup — it's only needed
        // to launch the app when PoE2 starts. Since the app is already running,
        // re-register now would unnecessarily start a --rpcservice that does nothing
        // until the app closes.  Instead, re-register on app close (in Closed handler).
        RestoreDebugPanelState();
        _ = LoadLeaguesAsync();

        CheckPendingChangelog();

        if (HasArg("--App:ShowChangelog=true")) Loaded += (_, _) => ShowChangelogPreview();
        if (HasArg("--App:ForceUpdateAvailable=true") || _vm.ConfigHasFlag("App", "ForceUpdateAvailable"))
            ShowUpdateButton();

        if (HasArg("--App:AutoApplyUpdate=true") || _vm.ConfigHasFlag("App", "AutoApplyUpdate"))
        {
            ShowUpdateButton();
            Loaded += async (_, _) =>
            {
                for (var i = 0; i < 30; i++)
                {
                    if (_vm.OnUpdateTriggered is not null) break;
                    await Task.Delay(500);
                }
                if (_vm.OnUpdateTriggered is not null)
                {
                    // Clear the flag so it doesn't trigger again after the update
                    _vm.SetConfigFlag("App", "AutoApplyUpdate", false);
                    // Wait for the version check to complete (CheckForUpdatesAsync sets _downloadUrl
                    // and calls ShowUpdateButton, making UpdateBadge visible).  The check runs in a
                    // background task and may not have finished by the time Loaded fires.
                    // The API fetch has retries with 10s/30s/90s delays, so give it ample time.
                    for (var i = 0; i < 60; i++)
                    {
                        if (UpdateBadge.Visibility == Visibility.Visible) break;
                        await Task.Delay(500);
                    }
                    Dispatcher.Invoke(() => Update_Click(this, new RoutedEventArgs()));
                }
            };
        }

        if (HasArg("--App:TestMode=true"))
        {
            TestModeIndicator.Visibility = Visibility.Visible;
        }

        if (HasArg("--App:SuppressActivation=true"))
        {
            _suppressActivation = true;
            ShowActivated = false;
            WindowState = WindowState.Minimized;
        }

        if (!_vm.BringToForeground)
            ShowActivated = false;

        if (HasArg("--App:Headless=true"))
        {
            _headless = true;
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
    }

    private readonly bool _suppressActivation;
    private readonly bool _headless;

    private static bool HasArg(string arg)
    {
        foreach (var a in Environment.GetCommandLineArgs())
        {
            if (string.Equals(a, arg, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void CheckPendingChangelog()
    {
        var pendingVersion = _vm.TryGetPendingChangelogVersion();
        if (pendingVersion is not null && UpdateProgressPanel.Visibility != Visibility.Visible)
        {
            _vm.MarkChangelogShown();
            _ = FetchAndShowChangelogAsync(pendingVersion);
            return;
        }

        if (!_vm.HasChangelogSection())
        {
            Loaded += (_, _) =>
            {
                _ = Dispatcher.BeginInvoke(new Action(async () =>
                {
                    for (var i = 0; i < 20; i++)
                    {
                        await Task.Delay(1000);
                        if (UpdateProgressPanel.Visibility == Visibility.Visible)
                            continue;
                        pendingVersion = _vm.TryGetPendingChangelogVersion();
                        if (pendingVersion is not null)
                        {
                            _vm.MarkChangelogShown();
                            await FetchAndShowChangelogAsync(pendingVersion);
                            return;
                        }
                    }
                }), DispatcherPriority.Background);
            };
        }
    }

    private void ShowChangelogPreview()
    {
        var changelogPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tests", "changelog-v0.2.0.md"));
        if (!File.Exists(changelogPath)) changelogPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "tests", "changelog-v0.2.0.md"));
        if (!File.Exists(changelogPath))
        {
            LogError("Changelog preview file not found");
            return;
        }

        var body = File.ReadAllText(changelogPath);
        ShowChangelog("0.2.0", body);
    }

    private void ShowChangelog(string version, string body)
    {
        Dispatcher.Invoke(() =>
        {
            IsChangelogVisible = true;
            var title = $"## v{version} Changelog\n\n";
            ChangelogViewer.Document = MarkdownRenderer.Render(title + body);
            RefreshContentArea();
        });
        ChangelogShown?.Invoke();
    }

    private void ChangelogClose_Click(object sender, RoutedEventArgs e)
    {
        IsChangelogVisible = false;
        RefreshContentArea();
        ChangelogDismissed?.Invoke();
    }

    private void SyncUiFromViewModel()
    {
        _loading = true;
        for (var i = 0; i < LogLevelCombo.Items.Count; i++)
        {
            if (LogLevelCombo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, _vm.LogLevel, StringComparison.OrdinalIgnoreCase))
            { LogLevelCombo.SelectedIndex = i; break; }
        }
        for (var i = 0; i < PricingSourceCombo.Items.Count; i++)
        {
            if (string.Equals(PricingSourceCombo.Items[i] as string, _vm.PricingSource, StringComparison.OrdinalIgnoreCase)) { PricingSourceCombo.SelectedIndex = i; break; }
        }
        var isExalt = string.Equals(_vm.DisplayCurrency, "exalt", StringComparison.OrdinalIgnoreCase);
        CurrencyChaosCheck.IsChecked = !isExalt;
        CurrencyExaltCheck.IsChecked = isExalt;
        AutoThresholdsCheck.IsChecked = _vm.AutoPriceThresholds;
        TradeVolumeCheck.IsChecked = _vm.TradeVolumeWarning;
        TradeVolumeMatchColorCheck.IsChecked = _vm.TradeVolumeMatchColor;
        TradeVolumeBannerCheck.IsChecked = _vm.TradeVolumeBanner;
        UpdateThresholdVisibility();
        RedThresholdBox.Text = _vm.RedThreshold.ToString(CultureInfo.InvariantCulture);
        OrangeThresholdBox.Text = _vm.OrangeThreshold.ToString(CultureInfo.InvariantCulture);
        GreenThresholdBox.Text = _vm.GreenThreshold.ToString(CultureInfo.InvariantCulture);
        DebugOverlayCheck.IsChecked = _vm.DebugOverlay;
        HdrModeCheck.IsChecked = _vm.HdrMode;
        foreach (var checkbox in DebugOverlayElementsPanel.Children.OfType<CheckBox>())
            if (checkbox.Tag is string key && _vm.DebugOverlayElements.TryGetValue(key, out var enabled))
                checkbox.IsChecked = enabled;
        HideDebugOverlayCheck.IsChecked = _vm.HideDebugOverlayWhenInterfaceNotDetected;
        SaveDebugImagesCheck.IsChecked = _vm.SaveDebugImages;

        AutoUpdateCheck.IsChecked = _vm.AutoUpdate;
        BringToForegroundCheck.IsChecked = _vm.BringToForeground;
        AlwaysOnTopCheck.IsChecked = _vm.AlwaysOnTop;
        CloseWithPoE2Check.IsChecked = _vm.CloseWithPoE2;
        OpenWithPoE2Check.IsChecked = _vm.OpenWithPoE2;
        AutoRestartCheck.IsChecked = _vm.AutoRestartOnCrash;
        AutoRestartCheck.Visibility = _vm.OpenWithPoE2 ? Visibility.Collapsed : Visibility.Visible;
        AutomaticCrashReportsCheck.IsChecked = _vm.SendAutomaticCrashReports;

        // Sync capture mode selection
        for (var i = 0; i < CaptureModeCombo.Items.Count; i++)
        {
            if (string.Equals(CaptureModeCombo.Items[i] as string, _vm.CaptureMode, StringComparison.OrdinalIgnoreCase))
            { CaptureModeCombo.SelectedIndex = i; break; }
        }
        if (_vm.AlwaysOnTop)
        {
            ForceTopmost();
            StartAlwaysOnTopTimer();
        }
        else
        {
            Topmost = false;
            StopAlwaysOnTopTimer();
        }
        // Language is auto-detected from game config
        for (var i = 0; i < OcrBackendCombo.Items.Count; i++)
        {
            if (string.Equals((OcrBackendCombo.Items[i] as string)?.ToLowerInvariant(), _vm.OcrBackend, StringComparison.OrdinalIgnoreCase)) { OcrBackendCombo.SelectedIndex = i; break; }
        }
        ScanIntervalBox.Text = _vm.ScanIntervalMs.ToString(CultureInfo.InvariantCulture);
        OverlayScaleAutoCheck.IsChecked = _vm.OverlayScaleAuto;
        OverlayScaleBox.Text = _vm.OverlayScaleValue.ToString("F2", CultureInfo.InvariantCulture);
        UpdateOverlayScaleInputVisibility();
        _loading = false;
        UpdateOcrBackendWarning();
        HideDebugOverlayCheck.Visibility = _vm.DebugOverlay ? Visibility.Visible : Visibility.Collapsed;
        DebugOverlayElementsPanel.Visibility = _vm.DebugOverlay ? Visibility.Visible : Visibility.Collapsed;
        SaveDebugImagesCheck.Visibility = _vm.DebugOverlay ? Visibility.Visible : Visibility.Collapsed;
        UpdateBringToForegroundVisibility();
        ValidateThresholds();
    }

    private void SyncViewModelFromUi()
    {
        _vm.LogLevel = (LogLevelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Information";
        _vm.PricingSource = PricingSourceCombo.SelectedItem as string ?? "poe2scout";
        _vm.CurrentLeague = LeagueCombo.SelectedItem as string ?? "";
        _vm.AutoPriceThresholds = AutoThresholdsCheck.IsChecked == true;
        _vm.DisplayCurrency = CurrencyExaltCheck.IsChecked == true ? "exalt" : "chaos";
        _ = decimal.TryParse(RedThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var red); _vm.RedThreshold = red;
        _ = decimal.TryParse(OrangeThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var orange); _vm.OrangeThreshold = orange;
        _ = decimal.TryParse(GreenThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var green); _vm.GreenThreshold = green;
        _vm.DebugOverlay = DebugOverlayCheck.IsChecked == true;
        _vm.HdrMode = HdrModeCheck.IsChecked == true;
        foreach (var checkbox in DebugOverlayElementsPanel.Children.OfType<CheckBox>())
            if (checkbox.Tag is string key) _vm.DebugOverlayElements[key] = checkbox.IsChecked == true;
        _vm.HideDebugOverlayWhenInterfaceNotDetected = HideDebugOverlayCheck.IsChecked == true;
        _vm.SaveDebugImages = SaveDebugImagesCheck.IsChecked == true;
        // Language is auto-detected from game config - leave _vm.OcrLanguage as-is
        _vm.OcrBackend = (OcrBackendCombo.SelectedItem as string)?.ToLowerInvariant() ?? "windows";
        _vm.CaptureMode = (CaptureModeCombo.SelectedItem as string)?.ToLowerInvariant() ?? "printwindow";
        _vm.ScanIntervalMs = int.TryParse(ScanIntervalBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var si) ? Math.Clamp(si, 50, 200) : 100;
        _vm.OverlayScaleAuto = OverlayScaleAutoCheck.IsChecked == true;
        if (float.TryParse(OverlayScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var osv))
            _vm.OverlayScaleValue = Math.Clamp(osv, 0.5f, 4f);
        _vm.CloseWithPoE2 = CloseWithPoE2Check.IsChecked == true;
        _vm.OpenWithPoE2 = OpenWithPoE2Check.IsChecked == true;
        _vm.AutoRestartOnCrash = AutoRestartCheck.IsChecked == true;
        _vm.SendAutomaticCrashReports = AutomaticCrashReportsCheck.IsChecked == true;


        _vm.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _vm.BringToForeground = BringToForegroundCheck.IsChecked == true;
        _vm.AlwaysOnTop = AlwaysOnTopCheck.IsChecked == true;
        if (_vm.AlwaysOnTop)
            ForceTopmost();
        else
            Topmost = false;
    }

    private void InitializeScale()
    {
        var h = SystemParameters.PrimaryScreenHeight;
        var scale = Math.Clamp(h / 1080.0, 1, 1.5);
        Width = _baseWindowWidth * scale;
        Height = _baseWindowHeight * scale;
    }

    public void SetStatus(string text, string color = "green")
    {
        if (color != "red" && DateTime.UtcNow < _statusLockedUntil)
            return;

        Dispatcher.Invoke(() =>
        {
            StatusLabel.Text = $"● {text}";
            StatusLabel.Foreground = color switch
            {
                "amber" => _amberBrush,
                "red" => _redBrush,
                _ => _greenBrush
            };
        });

        if (color == "red")
            _statusLockedUntil = DateTime.UtcNow.AddSeconds(3);
    }

    public void LogError(string message)
    {
        _sink.Emit(message, "red");
        _logger?.LogWarning("Dashboard: {Message}", message);
        if (!IsLogVisibleToUser)
            SetStatus(message, "red");
    }

    private bool IsLogVisibleToUser =>
        SetupPromptSection.Visibility != Visibility.Visible &&
        BugReportPromptSection.Visibility != Visibility.Visible &&
        !IsChangelogVisible &&
        !_settingsVisible;

    public void SetOnSetupContinue(Action callback)
    {
        _vm.OnSetupContinue = callback;
    }

    public void ShowSetupPrompt()
    {
        Dispatcher.Invoke(() =>
        {
            _setupPending = true;
            SetupContinueButton.IsEnabled = false;
            SavePreviousContentState();
            DisableActionButtons();
            StartSetupPollTimer();
            RefreshContentArea();
        });
    }

    public void HideSetupPrompt()
    {
        Dispatcher.Invoke(() =>
        {
            _setupPending = false;
            StopSetupPollTimer();
            RestorePreviousContentState();
            EnableActionButtons();
            RefreshContentArea();
        });
    }

    private void StartSetupPollTimer()
    {
        StopSetupPollTimer();
        _setupPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _setupPollTimer.Tick += OnSetupPollTick;
        _setupPollTimer.Start();
    }

    private void StopSetupPollTimer()
    {
        if (_setupPollTimer is null) return;
        _setupPollTimer.Stop();
        _setupPollTimer.Tick -= OnSetupPollTick;
        _setupPollTimer = null;
    }

    private void OnSetupPollTick(object? sender, EventArgs e)
    {
        if (!_setupPending) return;

        // Lightweight FindWindow — no process enumeration needed.
        _ = Task.Run(() =>
        {
            var poe2Running = FindWindow(null, "Path of Exile 2") != IntPtr.Zero;

            if (poe2Running)
            {
                Dispatcher.Invoke(() =>
                {
                    SetupContinueButton.IsEnabled = true;
                    StopSetupPollTimer();
                });
            }
        });
    }

    private void RefreshContentArea()
    {
        SetupPromptSection.Visibility = Visibility.Collapsed;
        BugReportPromptSection.Visibility = Visibility.Collapsed;
        SettingsSection.Visibility = Visibility.Collapsed;
        LogSection.Visibility = Visibility.Collapsed;

        // Keep changelog visible independently — it's controlled by ShowChangelog/ChangelogClose_Click
        // and should not be hidden by other panels.
        ChangelogSection.Visibility = IsChangelogVisible ? Visibility.Visible : Visibility.Collapsed;

        if (_debugPanelOpen)
        {
            // Debug panel stays visible; only toggle left side content
            if (_setupPending)
            {
                SetupPromptSection.Visibility = Visibility.Visible;
                return;
            }

            if (_bugReportPending)
            {
                BugReportPromptSection.Visibility = Visibility.Visible;
                return;
            }

            if (_settingsVisible)
            {
                SettingsSection.Visibility = Visibility.Visible;
                return;
            }

            LogSection.Visibility = Visibility.Visible;
            return;
        }

        StopDebugTimer();

        if (_setupPending)
        {
            SetupPromptSection.Visibility = Visibility.Visible;
            return;
        }

        if (_bugReportPending)
        {
            BugReportPromptSection.Visibility = Visibility.Visible;
            return;
        }

        if (_settingsVisible)
        {
            SettingsSection.Visibility = Visibility.Visible;
            return;
        }

        LogSection.Visibility = Visibility.Visible;
        UpdateButtonHighlights();
    }

    private void SetupContinue_Click(object sender, RoutedEventArgs e)
    {
        _vm.OnSetupContinue?.Invoke();
    }

    public void SetBugReportTrigger(Action trigger)
    {
        _onBugReportTrigger = trigger;
    }

    public void SetOnBugReportContinue(Action<string, string> callback)
    {
        _onBugReportContinue = callback;
    }

    public void SetOnBugReportDone(Action callback)
    {
        _onBugReportDone = callback;
    }

    public void SetOnBugReportCancel(Action callback)
    {
        _onBugReportCancel = callback;
    }

    public void ShowBugReportPrompt()
    {
        Dispatcher.Invoke(() =>
        {
            _bugReportPending = true;
            BugReportContinueButton.IsEnabled = false;
            BugReportTitleBox.Clear();
            BugReportDescriptionBox.Clear();
            SavePreviousContentState();
            _settingsVisible = false;
            DisableActionButtons();
            StartBugReportPollTimer();
            RefreshContentArea();
            UpdateButtonHighlights();
        });
    }

    public void HideBugReportAll()
    {
        Dispatcher.Invoke(() =>
        {
            _bugReportPending = false;
            BugReportReproducePanel.Visibility = Visibility.Visible;
            BugReportDetailsPanel.Visibility = Visibility.Collapsed;
            _openBugReportFolder = null;
            BugReportDonePanel.Visibility = Visibility.Collapsed;
            StopBugReportPollTimer();
            RestorePreviousContentState();
            EnableActionButtons();
            RefreshContentArea();
            UpdateButtonHighlights();
        });
    }

    private void StartBugReportPollTimer()
    {
        StopBugReportPollTimer();
        _bugReportPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _bugReportPollTimer.Tick += OnBugReportPollTick;
        _bugReportPollTimer.Start();
    }

    private void StopBugReportPollTimer()
    {
        if (_bugReportPollTimer is null) return;
        _bugReportPollTimer.Stop();
        _bugReportPollTimer.Tick -= OnBugReportPollTick;
        _bugReportPollTimer = null;
    }

    private void OnBugReportPollTick(object? sender, EventArgs e)
    {
        if (!_bugReportPending) return;

        // In test mode, enable the Continue button immediately so automated tests
        // don't need to bring PoE2 to the foreground.
        if (HasArg("--App:TestMode=true"))
        {
            Dispatcher.Invoke(() =>
            {
                BugReportContinueButton.IsEnabled = true;
                StopBugReportPollTimer();
            });
            return;
        }

        _ = Task.Run(() =>
        {
            var fgHwnd = GetForegroundWindow();
            var sb = new char[256];
            var len = GetWindowText(fgHwnd, sb, sb.Length);
            var isForeground = len > 0 &&
                new string(sb, 0, len).Equals("Path of Exile 2", StringComparison.OrdinalIgnoreCase);

            if (isForeground)
            {
                Dispatcher.Invoke(() =>
                {
                    BugReportContinueButton.IsEnabled = true;
                    StopBugReportPollTimer();
                });
            }
        });
    }

    public void ShowBugReportDataCollected(int fileCount, string zipFileName, Action openFolder)
    {
        Dispatcher.Invoke(() =>
        {
            BugReportReproducePanel.Visibility = Visibility.Collapsed;
            BugReportDetailsPanel.Visibility = Visibility.Collapsed;
            _openBugReportFolder = openFolder;
            BugReportDonePanel.Visibility = Visibility.Visible;
            BugReportFileCountText.Text = $"{fileCount} file(s) collected";
            BugReportZipNameText.Text = zipFileName;
            StopBugReportPollTimer();
            RefreshContentArea();
        });
    }

    private void BugReportContinue_Click(object sender, RoutedEventArgs e)
    {
        BugReportReproducePanel.Visibility = Visibility.Collapsed;
        BugReportDetailsPanel.Visibility = Visibility.Visible;
        StopBugReportPollTimer();
        BugReportTitleBox.Focus();
    }

    internal static bool IsBugReportDetailsValid(string? title, string? description) =>
        title?.Trim().Length >= 10 && description?.Trim().Length >= 5;

    private void BugReportDetails_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BugReportSubmitButton is null || BugReportTitleBox is null || BugReportDescriptionBox is null) return;
        BugReportSubmitButton.IsEnabled = IsBugReportDetailsValid(BugReportTitleBox.Text, BugReportDescriptionBox.Text);
    }

    private void BugReportSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (IsBugReportDetailsValid(BugReportTitleBox.Text, BugReportDescriptionBox.Text))
            _onBugReportContinue?.Invoke(BugReportTitleBox.Text, BugReportDescriptionBox.Text);
    }

    private void BugReportOpenFolder_Click(object sender, RoutedEventArgs e) => _openBugReportFolder?.Invoke();

    private void BugReportDone_Click(object sender, RoutedEventArgs e)
    {
        _bugReportPending = false;
        HideBugReportAll();
        _onBugReportDone?.Invoke();
    }

    private void BugReportCancel_Click(object sender, RoutedEventArgs e)
    {
        _bugReportPending = false;
        HideBugReportAll();
        _onBugReportCancel?.Invoke();
    }

    private void BugReport_Click(object sender, RoutedEventArgs e)
    {
        if (_onBugReportTrigger is null)
        {
            _logger?.LogWarning("Bug report service not available.");
            return;
        }

        // Starts the bug report flow: settings snapshot, diagnostic mode, prompt.
        _onBugReportTrigger();
    }

    private void AlwaysOnTop_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var isOn = AlwaysOnTopCheck.IsChecked == true;
        _vm.AlwaysOnTop = isOn;
        if (isOn)
            ForceTopmost();
        else
            Topmost = false;
        UpdateBringToForegroundVisibility();

        if (isOn)
            StartAlwaysOnTopTimer();
        else
            StopAlwaysOnTopTimer();

        QueueAutoSave();
    }

    private void UpdateBringToForegroundVisibility()
    {
        BringToForegroundCheck.Visibility = AlwaysOnTopCheck.IsChecked == true
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_vm.AlwaysOnTop)
            ForceTopmost();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private static readonly SolidColorBrush HeaderFooterHover = new(Color.FromRgb(0x2A, 0x2E, 0x38));

    private void Section_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border border)
            border.Background = HeaderFooterHover;
    }

    private void Section_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border border)
            border.Background = new SolidColorBrush(Color.FromRgb(0x22, 0x26, 0x2E));
    }

    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        RestoreWindowPosition();
        _windowHandle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_windowHandle);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_NCCALCSIZE = 0x0083;
        const int WM_NCHITTEST = 0x0084;
        const int WM_NCACTIVATE = 0x0086;
        const int HTCLIENT = 1;

        if (msg == WM_NCACTIVATE)
        {
            handled = true;
            return 1;
        }

        if (msg == WM_NCCALCSIZE)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return HTCLIENT;
        }

        return IntPtr.Zero;
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsVisible)
            UnlockStatus();
        ToggleSettings();
    }

    private async void ViewChangelog_Click(object sender, RoutedEventArgs e)
    {
        StartChangelogSpinner();
        try
        {
            var version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion ?? "";
            var plusIdx = version.IndexOf('+');
            if (plusIdx >= 0) version = version[..plusIdx];
            if (string.IsNullOrWhiteSpace(version))
            {
                LogError("Cannot determine current version.");
                return;
            }

            await FetchAndShowChangelogAsync(version);
        }
        finally
        {
            StopChangelogSpinner();
        }
    }

    private async Task FetchAndShowChangelogAsync(string version)
    {
        try
        {
            var configPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            var owner = "Barragek0";
            var repo = "RuneshapePriceChecker";
            var apiBase = "https://api.github.com";
            if (File.Exists(configPath))
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configPath));
                owner = json?["Update"]?["GitHubRepoOwner"]?.GetValue<string>() ?? owner;
                repo = json?["Update"]?["GitHubRepoName"]?.GetValue<string>() ?? repo;
                apiBase = json?["Update"]?["GitHubApiBaseUrl"]?.GetValue<string>() ?? apiBase;
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("RuneshapePriceChecker", "1.0"));
            http.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            var (body, statusCode) = await FetchReleaseBodyAsync(http, $"{apiBase.TrimEnd('/')}/repos/{owner}/{repo}/releases/tags/{version}");

            if (body is not null) ShowChangelog(version, body);
            else if (statusCode == 404)
            {
                LogError($"Changelog for v{version} is not yet available on GitHub.");
            }
            else
            {
                var code = statusCode.HasValue ? $" (HTTP {(int)statusCode})" : "";
                LogError($"Error fetching changelog for v{version}{code}");
            }
        }
        catch (Exception ex)
        {
            LogError($"Error fetching changelog for v{version}: {ex.Message}");
        }
    }

    private static async Task<(string? Body, int? StatusCode)> FetchReleaseBodyAsync(HttpClient http, string url)
    {
        var response = await http.GetAsync(url).ConfigureAwait(true);
        if (!response.IsSuccessStatusCode) return (null, (int)response.StatusCode);
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        var bodyStr = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == System.Text.Json.JsonValueKind.String
            ? bodyProp.GetString() : null;
        return (bodyStr, (int)response.StatusCode);
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.OnUpdateTriggered is null) return;
        ShowUpdateOverlay();
        SetUpdateProgress(0);
        _vm.OnUpdateTriggered(new Progress<int>(SetUpdateProgress));
    }

    private static readonly SolidColorBrush UpdateBadgeHoverBg = new(Color.FromRgb(0x14, 0x4A, 0x30));

    private void UpdateBadge_MouseEnter(object sender, MouseEventArgs e)
    {
        UpdateBadge.Background = UpdateBadgeHoverBg;
    }

    private void UpdateBadge_MouseLeave(object sender, MouseEventArgs e)
    {
        UpdateBadge.Background = _darkGreenBgBrush;
    }

    public void SetUpdateTrigger(Action<IProgress<int>> trigger)
    {
        _vm.OnUpdateTriggered = trigger;
    }

    public void ShowUpdateButton()
    {
        Dispatcher.Invoke(() =>
        {
            if (UpdateProgressPanel.Visibility == Visibility.Visible) return;
            UpdateBadge.Visibility = Visibility.Visible;
        });
    }

    public void HideUpdateButton()
    {
        _ = Dispatcher.Invoke(() => UpdateBadge.Visibility = Visibility.Collapsed);
    }

    public void SetReRunSetupTrigger(Action<bool?> trigger)
    {
        _vm.OnReRunSetup = trigger;
    }

    public void ShowUpdateOverlay()
    {
        Dispatcher.Invoke(() =>
        {
            UpdateBadge.Visibility = Visibility.Collapsed;
            UpdateProgressPanel.Visibility = Visibility.Visible;
            StartSpinner();
        });
    }

    public void HideUpdateOverlay()
    {
        Dispatcher.Invoke(() =>
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            StopSpinner();
        });
    }

    public void SetUpdateProgress(int percent)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateProgressText.Text = $"{Math.Clamp(percent, 0, 100)}%";
        });
    }

    private void StartSpinner()
    {
        var animation = new DoubleAnimation(0, 360,
            new Duration(TimeSpan.FromSeconds(1.2)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopSpinner()
    {
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        SpinnerRotate.Angle = 0;
    }

    private void StartChangelogSpinner()
    {
        ChangelogSpinner.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation(0, 360,
            new Duration(TimeSpan.FromSeconds(1)))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        ChangelogSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, animation);
    }

    private void StopChangelogSpinner()
    {
        ChangelogSpinner.Visibility = Visibility.Collapsed;
        ChangelogSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        ChangelogSpinnerRotate.Angle = 0;
    }

    private void ToggleSettings()
    {
        if (_settingsVisible)
        {
            SyncViewModelFromUi();
            _ = _vm.SaveSettings();
            ClearValidation();
            ClearValidationStatus();
        }
        if (!_settingsVisible) IsChangelogVisible = false;
        _settingsVisible = !_settingsVisible;
        RefreshContentArea();
        UpdateButtonHighlights();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void InstallLanguageLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        _ = Process.Start(new ProcessStartInfo(e.Uri.ToString())
        { UseShellExecute = true });
        e.Handled = true;
    }

    private void SwitchToTesseractLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        _vm.OcrBackend = "tesseract";
        _ = _vm.SaveSettings();
        OcrLanguageWarning.Visibility = Visibility.Collapsed;
        StopLanguagePackWatchdog();
        PopulateOcrBackendCombo();
        e.Handled = true;
    }

    private void ReRunSetup_Click(object sender, RoutedEventArgs e) => StartFrameSetup(null);
    private void SetController_Click(object sender, RoutedEventArgs e) => StartFrameSetup(true);
    private void SetKeyboard_Click(object sender, RoutedEventArgs e) => StartFrameSetup(false);

    private void StartFrameSetup(bool? controller)
    {
        ToggleSettings();
        _vm.OnReRunSetup?.Invoke(controller);
    }

    private void ToolTip_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ToolTip tip || tip.Content is not string text) return;
        if (text.Contains("\\n"))
            tip.Content = text.Replace("\\n", Environment.NewLine);
    }

    private void Window_ContentRendered(object sender, EventArgs e)
    {
        FadeIn();
        UpdateButtonHighlights();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (IsUpdating || File.Exists(Path.Combine(AppContext.BaseDirectory, ".update-pending")))
        {
            e.Cancel = true;
            return;
        }
        if (_debugPanelOpen)
            _vm.RememberDebugPanel = true;
        else
            _vm.RememberDebugPanel = false;
        _vm.SaveRememberDebugPanel();
        SyncViewModelFromUi();
        _ = _vm.SaveSettings();
        StopAlwaysOnTopTimer();
        SaveWindowPosition();
    }

    private void FadeIn()
    {
        if (_headless)
            return;

        if (_suppressActivation || !_vm.BringToForeground)
        {
            Opacity = 1;
            return;
        }

        var anim = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) => BringToFront();
        BeginAnimation(OpacityProperty, anim);
    }

    internal void BringToFront()
    {
        if (_suppressActivation) return;

        if (_vm.BringToForeground)
        {
            ForceTopmost();
            _ = Activate();
        }

        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_vm.AlwaysOnTop)
                ForceTopmost();
            else
                Topmost = false;
        }), DispatcherPriority.Background);
    }

    private void LogBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!IsLogVisibleToUser)
        {
            _settingsVisible = false;
            IsChangelogVisible = false;
            RefreshContentArea();
        }
        UpdateButtonHighlights();
    }

    private void Debug_Click(object sender, RoutedEventArgs e)
    {
        ToggleDebug();
    }

    private void UpdateButtonHighlights()
    {
        LogBtn.Background = IsLogVisibleToUser
            ? new SolidColorBrush(Color.FromArgb(0x33, 0x58, 0xD9, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        SettingsBtn.Background = _settingsVisible
            ? new SolidColorBrush(Color.FromArgb(0x33, 0x58, 0xD9, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        DebugBtn.Background = _debugPanelOpen
            ? new SolidColorBrush(Color.FromArgb(0x33, 0x58, 0xD9, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        BugReportBtn.Background = _bugReportPending
            ? new SolidColorBrush(Color.FromArgb(0x33, 0x58, 0xD9, 0xFF))
            : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
    }

    private void SavePreviousContentState()
    {
        if (IsChangelogVisible)
            _previousContentState = ContentState.Changelog;
        else if (_settingsVisible)
            _previousContentState = ContentState.Settings;
        else
            _previousContentState = ContentState.Log;
    }

    private void RestorePreviousContentState()
    {
        switch (_previousContentState)
        {
            case ContentState.Log:
            default:
                _settingsVisible = false;
                IsChangelogVisible = false;
                break;
            case ContentState.Settings:
                _settingsVisible = true;
                IsChangelogVisible = false;
                break;
            case ContentState.Changelog:
                _settingsVisible = false;
                IsChangelogVisible = true;
                break;
        }
    }

    private void DisableActionButtons()
    {
        SettingsBtn.IsEnabled = false;
        LogBtn.IsEnabled = false;
    }

    private void EnableActionButtons()
    {
        SettingsBtn.IsEnabled = true;
        LogBtn.IsEnabled = true;
    }

    private void ToggleDebug()
    {
        if (_debugPanelOpen)
        {
            // Close: restore normal layout
            _debugPanelOpen = false;
            _vm.RememberDebugPanel = false;
            _vm.SaveRememberDebugPanel();
            DebugDivider.Visibility = Visibility.Collapsed;
            DebugPanelContainer.Visibility = Visibility.Collapsed;
            DebugColumn.Width = new GridLength(0);
            UpdateSectionCornerRadii();
            StopDebugTimer();
            RestoreWindowWidth();
            RefreshContentArea();
        }
        else
        {
            // Open: expand right for debug panel, left side follows current state
            _debugPanelOpen = true;
            _vm.RememberDebugPanel = true;
            _vm.SaveRememberDebugPanel();
            ExpandWindowForDebug();
            DebugColumn.Width = new GridLength(1, GridUnitType.Star);
            DebugDivider.Visibility = Visibility.Visible;
            DebugPanelContainer.Visibility = Visibility.Visible;
            UpdateSectionCornerRadii();
            RefreshContentArea();
            RefreshDebugMetrics();
            StartDebugTimer();
        }
        UpdateButtonHighlights();
    }

    private void StartDebugTimer()
    {
        StopDebugTimer();
        _debugTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _debugTimer.Tick += (_, _) => RefreshDebugMetrics();
        _debugTimer.Start();
    }

    private void StopDebugTimer()
    {
        if (_debugTimer is null) return;
        _debugTimer.Stop();
        _debugTimer = null;
    }

    private void StartAlwaysOnTopTimer()
    {
        StopAlwaysOnTopTimer();
        _alwaysOnTopTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _alwaysOnTopTimer.Tick += (_, _) =>
        {
            if (!_suppressActivation && _vm.AlwaysOnTop)
                ForceTopmost();
        };
        _alwaysOnTopTimer.Start();
    }

    private void StopAlwaysOnTopTimer()
    {
        if (_alwaysOnTopTimer is null) return;
        _alwaysOnTopTimer.Stop();
        _alwaysOnTopTimer = null;
    }

    private void ForceTopmost()
    {
        if (WindowState == WindowState.Minimized)
            return;

        // Only set Topmost when it's not already true — avoids unnecessary WPF
        // dependency property invalidation.
        if (!Topmost)
            Topmost = true;
        if (_windowHandle != IntPtr.Zero
            && GetWindow(IntPtr.Zero, GwHwndfirst) != _windowHandle)
        {
            _ = SetWindowPos(_windowHandle, HwndTopmost, 0, 0, 0, 0,
                SwpNosize | SwpNomove | SwpNoactivate);
        }
    }

    private void ExpandWindowForDebug()
    {
        var scale = Math.Clamp(SystemParameters.PrimaryScreenHeight / 1080.0, 1, 1.5);
        Width = (_baseWindowWidth + DebugPanelWidth) * scale;
        MaxWidth = (int)((_baseWindowWidth + DebugPanelWidth) * 1.1);
    }

    private void RestoreDebugPanelState()
    {
        if (!_vm.RememberDebugPanel || _debugPanelOpen) return;
        ToggleDebug();
    }

    private void UpdateSectionCornerRadii()
    {
        var leftCorners = _debugPanelOpen
            ? new CornerRadius(0, 0, 10, 0)  // bottom-left only, square at separator
            : new CornerRadius(0, 0, 10, 10); // both bottom corners
        LogSection.CornerRadius = leftCorners;
        ChangelogSection.CornerRadius = leftCorners;
        SetupPromptSection.CornerRadius = leftCorners;
        SettingsSection.CornerRadius = leftCorners;
    }

    private void RestoreWindowWidth()
    {
        var scale = Math.Clamp(SystemParameters.PrimaryScreenHeight / 1080.0, 1, 1.5);
        Width = _baseWindowWidth * scale;
        MaxWidth = 960;
    }
    private void StartLanguagePackWatchdog()
    {
        if (_languagePackTimer is not null) return;
        _languagePackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _languagePackTimer.Tick += LanguagePackWatchdogTick;
        _languagePackTimer.Start();
    }

    private void StopLanguagePackWatchdog()
    {
        if (_languagePackTimer is null) return;
        _languagePackTimer.Stop();
        _languagePackTimer = null;
    }

    private void LanguagePackWatchdogTick(object? sender, EventArgs e)
    {
        if (_pendingLanguageAppTag is null) return;

        var winTag = AppLangToWindowsTag(_pendingLanguageAppTag);
        if (winTag is null) return;

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
            return;

        // Check on background thread — OcrEngine.TryCreateFromLanguage can block for 50-200ms.
        _ = Task.Run(() =>
        {
#pragma warning disable CA1416 // Validate the platform above guards entry, but analyzer can't track through lambda
            var lang = new Language(winTag);
            var engine = OcrEngine.TryCreateFromLanguage(lang);
#pragma warning restore CA1416
            if (engine is null)
                return;

            // Pack is now installed — dispatch back to UI thread to update state
            Dispatcher.Invoke(() =>
            {
                StopLanguagePackWatchdog();
                _pendingLanguageAppTag = null;
                OcrLanguageWarning.Visibility = Visibility.Collapsed;
                _sink.Emit("Windows OCR language pack installed — OCR engine will reinitialize. OCR will only update after you reopen the league panel interface.", "green");
            });
        });
    }

    private static string? AppLangToWindowsTag(string appLang)
    {
        return appLang?.ToLowerInvariant() switch
        {
            "eng" => "en-US",
            "fra" => "fr-FR",
            "deu" => "de-DE",
            "spa" => "es-ES",
            "por" => "pt-BR",
            "rus" => "ru-RU",
            "tha" => "th-TH",
            "chi_tra" => "zh-TW",
            "kor" => "ko-KR",
            "jpn" => "ja-JP",
            _ => null
        };
    }

    private void RefreshDebugMetrics()
    {
        if (_metrics is null) return;

        var snap = _metrics.GetSnapshot();

        DbgOcrActivity.Text = snap.OcrActivity;
        DbgServices.ItemsSource = snap.BackgroundServices;

        DbgScansPerSec.Text = snap.ScansPerSecond > 0 ? $"{snap.ScansPerSecond:F1}" : "—";
        DbgUncachedAvg.Text = snap.AverageUncachedDurationMs > 0 ? $"{snap.AverageUncachedDurationMs:F1}ms" : "—";
        DbgCachedAvg.Text = snap.AverageCachedDurationMs > 0 ? $"{snap.AverageCachedDurationMs:F1}ms" : "—";
        DbgMinDuration.Text = snap.AverageOverheadMs > 0 ? $"{snap.AverageOverheadMs:F1}ms" : "—";

        DbgCacheHits.Text = snap.CacheHits > 0 ? $"{snap.CacheHits:N0}" : "—";
        DbgCachedScans.Text = snap.CacheHits > 0 ? $"{snap.CacheHits:N0}" : "—";
        DbgUncachedScans.Text = snap.FullOcrScans > 0 ? $"{snap.FullOcrScans:N0}" : "—";

        var rate = snap.CacheHitRate;
        DbgCacheRate.Text = rate > 0 ? $"{rate:F1}%" : "—";
        DbgCacheRate.Foreground = rate switch
        {
            >= 60 => _greenBrush,
            >= 30 => _amberBrush,
            > 0 => _redBrush,
            _ => _textPrimaryBrush
        };

        var slots = snap.SlotAveragesMs;
        SetSlotText(DbgSlotTotal, slots, DebugMetricsCollector.SlotIndex.Total);
        SetSlotText(DbgSlotCapture, slots, DebugMetricsCollector.SlotIndex.Capture);
        SetSlotText(DbgSlotAnchor, slots, DebugMetricsCollector.SlotIndex.AnchorCheck);
        SetSlotText(DbgSlotRecognize, slots, DebugMetricsCollector.SlotIndex.Recognize);
        DbgSlotCacheHit.Text = snap.CacheHits > 0 ? $"{snap.CacheHits:N0}" : "—";
        // Populate full layout slots (Tesseract)
        SetSlotText(DbgSlotTotalFull, slots, DebugMetricsCollector.SlotIndex.Total);
        SetSlotText(DbgSlotCaptureFull, slots, DebugMetricsCollector.SlotIndex.Capture);
        SetSlotText(DbgSlotAnchorFull, slots, DebugMetricsCollector.SlotIndex.AnchorCheck);
        SetSlotText(DbgSlotFrameHash, slots, DebugMetricsCollector.SlotIndex.FrameHash);
        SetSlotText(DbgSlotKeepBlack, slots, DebugMetricsCollector.SlotIndex.KeepBlack);
        SetSlotText(DbgSlotPreproc, slots, DebugMetricsCollector.SlotIndex.Preprocess);
        SetSlotText(DbgSlotUpscale, slots, DebugMetricsCollector.SlotIndex.Upscale);
        SetSlotText(DbgSlotPixEnc, slots, DebugMetricsCollector.SlotIndex.PixEncode);
        SetSlotText(DbgSlotRecognizeFull, slots, DebugMetricsCollector.SlotIndex.Recognize);
        SetSlotText(DbgSlotTsv, slots, DebugMetricsCollector.SlotIndex.TsvParse);
        SetSlotText(DbgSlotPost, slots, DebugMetricsCollector.SlotIndex.PostProcess);
        _ = (DbgSlotCacheHitFull?.Text = snap.CacheHits > 0 ? $"{snap.CacheHits:N0}" : "—");

        // Toggle slot breakdown layout based on OCR backend.
        // Fall back to the combo box if the metrics snapshot hasn't updated yet.
        var backendFromSnapshot = snap.OcrBackend;
        var backendFromCombo = (OcrBackendCombo.SelectedItem as string)?.ToLowerInvariant() ?? "";
        var isTesseract = backendFromSnapshot.Contains("tesseract", StringComparison.OrdinalIgnoreCase)
            || backendFromCombo.Contains("tesseract", StringComparison.OrdinalIgnoreCase);
        _ = (SlotBreakdownCompact?.Visibility = isTesseract ? Visibility.Collapsed : Visibility.Visible);
        _ = (SlotBreakdownFull?.Visibility = isTesseract ? Visibility.Visible : Visibility.Collapsed);

        // Check PoE2 foreground directly so the status updates independently of OCR capture timing.
        var isForeground = false;
        try
        {
            var fgHwnd = GetForegroundWindow();
            var sb = new char[256];
            var len = GetWindowText(fgHwnd, sb, sb.Length);
            if (len > 0)
                isForeground = new string(sb, 0, len).Equals("Path of Exile 2", StringComparison.OrdinalIgnoreCase);
        }
        catch { }
        DbgWindowStatus.Text = isForeground ? "\u2713 Active" : "\u2717 Not active";
        DbgWindowStatus.Foreground = isForeground ? _greenBrush : _redBrush;

        DbgInterfaceStatus.Text = snap.InterfaceDetected ? "✓ Detected" : "✗ Not visible";
        DbgInterfaceStatus.Foreground = snap.InterfaceDetected ? _greenBrush : _redBrush;

        var method = snap.CaptureMethod;
        if (!string.IsNullOrEmpty(method))
        {
            // Shorten capture method names: remove prefix and abbreviate
            var dash = method.IndexOf('-');
            if (dash > 0) method = method[(dash + 1)..];
            method = method switch
            {
                "printwindow" => "PrintWindow",
                "copyfromscreen" => "Desktop",
                _ when method.StartsWith("desktop-", StringComparison.OrdinalIgnoreCase) => "Desktop",
                _ => method.Length > 10 ? method[..10] : method
            };
            if (method.Length > 0)
                method = char.ToUpperInvariant(method[0]) + method[1..];
        }
        DbgCaptureMethod.Text = string.IsNullOrEmpty(method) ? "—" : method;

        // Sync capture mode dropdown when the selected mode actually failed.
        // Only overrides the user's setting if their chosen mode couldn't work.
        if (snap is { CaptureMethod.Length: > 0 } && !IsLosslessScalingRunning())
        {
            var actualMethod = snap.CaptureMethod;
            var dash = actualMethod.IndexOf('-');
            var actualSimple = dash > 0 ? actualMethod[(dash + 1)..] : actualMethod;
            actualSimple = actualSimple switch
            {
                "printwindow" => "printwindow",
                _ => "desktop"
            };
            // Only auto-switch when the user's chosen mode is in the failed set
            if (_metrics?.FailedCaptureModes.ContainsKey(_vm.CaptureMode) == true)
            {
                if (!string.Equals(_vm.CaptureMode, actualSimple, StringComparison.OrdinalIgnoreCase))
                {
                    _vm.CaptureMode = actualSimple;
                    PopulateCaptureModeCombo();
                }
            }
            // Re-evaluate warning icon (may need to show/hide based on failed modes)
            UpdateCaptureModeWarning();
        }

        var lsRunning = IsLosslessScalingRunning();
        DbgLsStatus.Text = lsRunning ? "\u2713 Running" : "\u2717 Not running";
        DbgLsStatus.Foreground = lsRunning ? _greenBrush : _redBrush;

        var backendLabel = snap.OcrBackend;
        if (!string.IsNullOrEmpty(backendLabel))
            backendLabel = char.ToUpperInvariant(backendLabel[0]) + backendLabel[1..];
        DbgOcrBackend.Text = string.IsNullOrEmpty(backendLabel) ? "—" : backendLabel;
        DbgRegion.Text = string.IsNullOrEmpty(snap.RegionInfo) ? "—" : snap.RegionInfo;

        // Anchor check hit rate: how often the quick pre-check correctly detects
        // the league panel.  Low hit rate = wasteful full captures.
        if (snap.AnchorCheckPasses > 0 || snap.AnchorCheckFails > 0)
        {
            var total = snap.AnchorCheckPasses + snap.AnchorCheckFails;
            var pct = (double)snap.AnchorCheckPasses / total * 100;
            DbgAnchorHit.Text = $"{pct:F1}%";
            DbgAnchorHit.Foreground = pct switch
            {
                >= 80 => _greenBrush,
                >= 40 => _amberBrush,
                _ => _redBrush
            };
        }
        else
        {
            DbgAnchorHit.Text = "—";
            DbgAnchorHit.Foreground = _textPrimaryBrush;
        }

        // Periodically re-evaluate capture mode warning so it updates when LS starts/stops
        UpdateCaptureModeWarning();

        DbgUptime.Text = snap.Uptime.TotalHours >= 1
            ? $"{(int)snap.Uptime.TotalHours}h {snap.Uptime.Minutes}m {snap.Uptime.Seconds}s"
            : snap.Uptime.TotalMinutes >= 1
                ? $"{snap.Uptime.Minutes}m {snap.Uptime.Seconds}s"
                : $"{snap.Uptime.Seconds}s";
        DbgCpuPercent.Text = snap.CpuPercent > 0 ? $"{snap.CpuPercent:F1}%" : "—";
        DbgCpuPercent.Foreground = snap.CpuPercent switch
        {
            > 30 => _redBrush,
            > 15 => _amberBrush,
            > 0 => _greenBrush,
            _ => _textPrimaryBrush
        };
        var currentMb = GetPrivateWorkingSetMb();
        DbgMemory.Text = currentMb > 0 ? $"{currentMb}MB" : "—";
        DbgScanCpu.Text = snap.ScanCpuPercent > 0 ? $"{snap.ScanCpuPercent:F1}%" : "—";
        DbgScanCpu.Foreground = snap.ScanCpuPercent switch
        {
            > 20 => _redBrush,
            > 10 => _amberBrush,
            > 0 => _greenBrush,
            _ => _textPrimaryBrush
        };

        var recognizeMs = snap.SlotAveragesMs is { Length: > 8 } ? snap.SlotAveragesMs[8] : 0d;
        DbgRecognizeCpu.Text = recognizeMs > 0
            ? $"{recognizeMs:F0}ms/scan"
            : "—";

        DbgDiskRead.Text = snap.DiskReadBytesPerSec > 0
            ? FormatDiskIo(snap.DiskReadBytesPerSec)
            : "—";
        DbgDiskWrite.Text = snap.DiskWriteBytesPerSec > 0
            ? FormatDiskIo(snap.DiskWriteBytesPerSec)
            : "—";

    }

    private static string FormatDiskIo(double bytesPerSec)
    {
        if (bytesPerSec < 1024)
            return $"{bytesPerSec:F0} B/s";
        if (bytesPerSec < 1024 * 1024)
            return $"{bytesPerSec / 1024:F1} KB/s";
        return $"{bytesPerSec / (1024 * 1024):F1} MB/s";
    }

    private static void SetSlotText(TextBlock block, double[] slots, int slotIndex)
    {
        if (slots is null || slotIndex < 0 || slotIndex >= slots.Length)
        {
            block.Text = "—";
            return;
        }
        var ms = slots[slotIndex];
        block.Text = ms > 0 ? $"{ms:F1}ms" : "—";
    }

    private void CopyDebug_Click(object sender, RoutedEventArgs e)
    {
        if (_metrics is null) return;
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var sb = new System.Text.StringBuilder();
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"=== RuneshapePriceChecker {VersionRun.Text} - Debug Metrics - copied at {now} ===");
        _ = sb.AppendLine();

        var snap = _metrics.GetSnapshot();

        _ = sb.AppendLine("── Activity ──");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  OCR: {snap.OcrActivity}");
        foreach (var service in snap.BackgroundServices)
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  {service.Name}: {service.State}");
        _ = sb.AppendLine();

        _ = sb.AppendLine("── OCR Engine ──");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Scans/s:        {snap.ScansPerSecond:F1}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Uncached Avg:   {snap.AverageUncachedDurationMs:F1}ms");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Cached Avg:     {snap.AverageCachedDurationMs:F1}ms");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Overhead:       {snap.AverageOverheadMs:F1}ms");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Cache Hit Rate: {snap.CacheHitRate:F1}%");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Total Scans:    {snap.TotalScans:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Full OCR:       {snap.FullOcrScans:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Cache Hits:     {snap.CacheHits:N0}");
        _ = sb.AppendLine();

        _ = sb.AppendLine("── Slot Breakdown (avg ms) ──");
        var slots = snap.SlotAveragesMs;
        if (slots is { Length: > 0 })
        {
            for (var i = 0; i < slots.Length; i++)
            {
                var name = i switch
                {
                    DebugMetricsCollector.SlotIndex.Total => "Total",
                    DebugMetricsCollector.SlotIndex.Capture => "Capture",
                    DebugMetricsCollector.SlotIndex.AnchorCheck => "AnchorCheck",
                    DebugMetricsCollector.SlotIndex.FrameHash => "FrameHash",
                    DebugMetricsCollector.SlotIndex.KeepBlack => "KeepBlack",
                    DebugMetricsCollector.SlotIndex.Preprocess => "Preprocess",
                    DebugMetricsCollector.SlotIndex.Upscale => "Upscale",
                    DebugMetricsCollector.SlotIndex.PixEncode => "PixEncode",
                    DebugMetricsCollector.SlotIndex.Recognize => "Recognize",
                    DebugMetricsCollector.SlotIndex.TsvParse => "TsvParse",
                    DebugMetricsCollector.SlotIndex.PostProcess => "PostProcess",
                    DebugMetricsCollector.SlotIndex.CacheHit => "CacheHit",
                    _ => $"Slot{i}"
                };
                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  {name}: {slots[i]:F1}ms");
            }
        }
        _ = sb.AppendLine();

        _ = sb.AppendLine("── Status ──");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Window:    {DbgWindowStatus.Text}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Interface: {DbgInterfaceStatus.Text}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Capture:   {snap.CaptureMethod}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  LS:        {DbgLsStatus.Text}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  OCR:       {snap.OcrBackend}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Region:    {snap.RegionInfo}");
        _ = sb.AppendLine();

        var recognizeMs = snap.SlotAveragesMs is { Length: > 8 } ? snap.SlotAveragesMs[8] : 0d;
        _ = sb.AppendLine("── System ──");
        var uptime = snap.Uptime;
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Uptime:       {(int)uptime.TotalHours}h {uptime.Minutes}m {uptime.Seconds}s");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Memory:       {GetPrivateWorkingSetMb()}MB");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  CPU (proc):   {snap.CpuPercent:F1}%");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  CPU (scan):   {snap.ScanCpuPercent:F1}%");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Recognize:    {recognizeMs:F0}ms/scan");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Disk Read:    {DbgDiskRead.Text}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"  Disk Write:   {DbgDiskWrite.Text}");

        Clipboard.SetText(sb.ToString());
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var header = $"=== RuneshapePriceChecker {VersionRun.Text} — copied at {now} ==={Environment.NewLine}{Environment.NewLine}";
        var lines = new string[LogEntries.Count];
        for (var i = 0; i < LogEntries.Count; i++)
        {
            var entry = LogEntries[LogEntries.Count - 1 - i];
            var count = string.IsNullOrEmpty(entry.CountText) ? "" : $" {entry.CountText}";
            lines[i] = $"{entry.Timestamp:HH:mm:ss.fff}  {entry.MessageText}{count}";
        }
        var body = string.Join(Environment.NewLine, lines);
        Clipboard.SetText(header + body);
    }

    private async Task LoadLeaguesAsync()
    {
        try
        {
            string initialLeague = _vm.CurrentLeague;
            var (leagues, current) = await LeagueListService.FetchWithCurrentAsync();

            await Dispatcher.InvokeAsync(() =>
            {
                var changed = _vm.ApplyNewLeague(current, initialLeague);
                if (changed is { } change)
                {
                    LeagueChangedText.Text = $"League changed from {change.Previous} to {change.Current}. You can change it in Settings.";
                    LeagueChangedNotice.Visibility = Visibility.Visible;
                }
                _loading = true;
                try
                {
                    LeagueCombo.Items.Clear();
                    foreach (var league in leagues)
                        _ = LeagueCombo.Items.Add(league);

                    for (var i = 0; i < LeagueCombo.Items.Count; i++)
                    {
                        if (string.Equals(LeagueCombo.Items[i] as string, _vm.CurrentLeague, StringComparison.OrdinalIgnoreCase))
                        {
                            LeagueCombo.SelectedIndex = i;
                            return;
                        }
                    }

                    _ = LeagueCombo.Items.Add(_vm.CurrentLeague);
                    LeagueCombo.SelectedIndex = LeagueCombo.Items.Count - 1;
                }
                finally { _loading = false; }
            });
        }
        catch
        {
            await Dispatcher.InvokeAsync(() =>
            {
                _ = LeagueCombo.Items.Add(_vm.CurrentLeague);
                LeagueCombo.SelectedIndex = 0;
            });
        }
    }

    private void DismissLeagueChanged_Click(object sender, RoutedEventArgs e)
        => LeagueChangedNotice.Visibility = Visibility.Collapsed;

    private void ScanIntervalBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        var box = (TextBox)sender;
        var proposed = box.Text.Insert(box.SelectionStart, e.Text);
        if (proposed.Length > box.MaxLength) { e.Handled = true; return; }
        e.Handled = !int.TryParse(proposed, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private void ScanIntervalBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (int.TryParse(ScanIntervalBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var val) && val >= 50 && val <= 200)
            QueueAutoSave();
    }

    private void ScanIntervalUp_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(ScanIntervalBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
            ScanIntervalBox.Text = Math.Min(val + 10, 200).ToString(CultureInfo.InvariantCulture);
    }

    private void ScanIntervalDown_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(ScanIntervalBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var val))
            ScanIntervalBox.Text = Math.Max(val - 10, 50).ToString(CultureInfo.InvariantCulture);
    }

    private void OverlayScaleAuto_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateOverlayScaleInputVisibility();
        QueueAutoSave();
    }

    private void UpdateOverlayScaleInputVisibility()
    {
        var isAuto = OverlayScaleAutoCheck.IsChecked == true;
        OverlayScaleBox.Visibility = isAuto ? Visibility.Collapsed : Visibility.Visible;
        OverlayScaleSpinner.Visibility = isAuto ? Visibility.Collapsed : Visibility.Visible;
        OverlayScaleInputRow.HorizontalAlignment = isAuto ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        OverlayScaleCheckboxArea.Margin = isAuto
            ? new Thickness(0, 6, 0, 0)
            : new Thickness(0);
    }

    private void OverlayScaleBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        var box = (TextBox)sender;
        var proposed = box.Text.Insert(box.SelectionStart, e.Text);
        if (proposed.Length > box.MaxLength) { e.Handled = true; return; }
        e.Handled = !float.TryParse(proposed, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private void OverlayScaleBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        if (float.TryParse(OverlayScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val >= 0.5f && val <= 4f)
            QueueAutoSave();
    }

    private void OverlayScaleUp_Click(object sender, RoutedEventArgs e)
    {
        if (float.TryParse(OverlayScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            OverlayScaleBox.Text = Math.Min(val + 0.25f, 4f).ToString("F2", CultureInfo.InvariantCulture);
    }

    private void OverlayScaleDown_Click(object sender, RoutedEventArgs e)
    {
        if (float.TryParse(OverlayScaleBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            OverlayScaleBox.Text = Math.Max(val - 0.25f, 0.5f).ToString("F2", CultureInfo.InvariantCulture);
    }

    private void ThresholdBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        var box = (TextBox)sender;
        var proposed = box.Text.Insert(box.SelectionStart, e.Text);
        if (proposed.Length > box.MaxLength) { e.Handled = true; return; }
        e.Handled = !decimal.TryParse(proposed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _);
    }

    private void ThresholdBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading) return;
        ValidateThresholds();

        // Auto-save only when all thresholds are valid
        var redOk = decimal.TryParse(RedThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var red);
        var orangeOk = decimal.TryParse(OrangeThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var orange);
        var greenOk = decimal.TryParse(GreenThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var green);

        if (redOk && orangeOk && greenOk && red < orange && orange < green)
            QueueAutoSave();
    }

    private void AutoThresholds_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        UpdateThresholdVisibility();
        SyncViewModelFromUi();
        _vm.AutoPriceThresholds = AutoThresholdsCheck.IsChecked == true;
        QueueAutoSave();
    }

    private void TradeVolume_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.TradeVolumeWarning = TradeVolumeCheck.IsChecked == true;
        QueueAutoSave();
    }

    private void TradeVolumeMatchColor_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.TradeVolumeMatchColor = TradeVolumeMatchColorCheck.IsChecked == true;
        QueueAutoSave();
    }

    private void TradeVolumeBanner_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _vm.TradeVolumeBanner = TradeVolumeBannerCheck.IsChecked == true;
        QueueAutoSave();
    }

    private void UpdateThresholdVisibility()
    {
        if (ThresholdBoxes is null) return;
        ThresholdBoxes.Visibility = AutoThresholdsCheck.IsChecked == true
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void ValidateThresholds()
    {
        ClearValidation();
        var valid = true;
        string? error = null;

        var redOk = decimal.TryParse(RedThresholdBox.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var red)
                    && red >= 0.1m && red <= 999m;
        var orangeOk = decimal.TryParse(OrangeThresholdBox.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var orange)
                       && orange >= 0.1m && orange <= 999m;
        var greenOk = decimal.TryParse(GreenThresholdBox.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var green)
                      && green >= 0.1m && green <= 999m;

        if (!redOk) { valid = false; MarkInvalid(RedThresholdBox); }
        if (!orangeOk) { valid = false; MarkInvalid(OrangeThresholdBox); }
        if (!greenOk) { valid = false; MarkInvalid(GreenThresholdBox); }
        if (redOk && orangeOk && !(red < orange))
        {
            valid = false;
            error = "Red should be less than orange";
            MarkInvalid(RedThresholdBox);
        }
        else if (orangeOk && greenOk && !(orange < green))
        {
            valid = false;
            error = "Orange should be less than green";
            MarkInvalid(OrangeThresholdBox);
        }

        if (error is not null)
        {
            LogError(error);
            SetStatus(error, "red");
        }
        else if (!valid)
        {
            LogError("Invalid threshold values");
            SetStatus("Invalid threshold values", "red");
        }
        else
            ClearValidationStatus();
    }

    private static void MarkInvalid(Control target)
    {
        target.Tag = "invalid";
        target.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        target.BorderThickness = new Thickness(1);
    }

    private void ClearValidationStatus()
    {
        if (StatusLabel.Foreground is SolidColorBrush b && b.Color.R == 0xF8)
        {
            StatusLabel.Text = "\u25cf Ready";
            StatusLabel.Foreground = _greenBrush;
            _statusLockedUntil = DateTime.MinValue;
        }
    }

    private void UnlockStatus()
    {
        _statusLockedUntil = DateTime.MinValue;
    }

    private void Window_LocationChanged(object sender, EventArgs e)
    {
        ScheduleMoveResizeSave();
    }

    private void TooltipIcon_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            var tip = element.ToolTip as string;
            if (string.IsNullOrEmpty(tip))
                return;

            TooltipPopupText.Text = tip;

            // Measure while Hidden (participates in layout, not rendered) to get real size
            TooltipBorder.Visibility = Visibility.Hidden;
            TooltipBorder.Measure(new Size(320, double.PositiveInfinity));
            TooltipBorder.Arrange(new Rect(TooltipBorder.DesiredSize));
            var tipW = TooltipBorder.DesiredSize.Width;
            var tipH = TooltipBorder.DesiredSize.Height;

            var mouseX = e.GetPosition(this).X;
            var elemBounds = element.TransformToAncestor(this).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            var m = 4d;

            // Center horizontally on the mouse cursor
            var x = mouseX - (tipW / 2);
            // Show below the element by default
            var y = elemBounds.Bottom + 4;

            // If would overflow right edge, flip to left of element
            if (x + tipW > ActualWidth - m)
                x = elemBounds.Left - tipW - m;
            // If would overflow left edge, flip to right of element
            if (x < m)
                x = elemBounds.Right + m;
            // Last resort: clamp to window edges (tooltip wider than window)
            if (x + tipW > ActualWidth - m)
                x = ActualWidth - tipW - m;
            if (x < m)
                x = m;

            // If would overflow bottom, flip above
            if (y + tipH > ActualHeight - m)
                y = elemBounds.Top - tipH - m;
            if (y < m)
                y = m;

            TooltipBorder.SetValue(Canvas.LeftProperty, x);
            TooltipBorder.SetValue(Canvas.TopProperty, y);
            TooltipBorder.Visibility = Visibility.Visible;
        }
    }

    private void TooltipIcon_MouseLeave(object sender, MouseEventArgs e)
    {
        TooltipBorder.Visibility = Visibility.Collapsed;
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ScheduleMoveResizeSave();
    }

    private void ScheduleMoveResizeSave()
    {
        _moveResizeTimer?.Stop();
        _moveResizeTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(600),
            DispatcherPriority.Background,
            (_, _) =>
            {
                _moveResizeTimer?.Stop();
                SaveWindowPosition();
            },
            Dispatcher);
        _moveResizeTimer.Start();
    }

    private void ClearValidation()
    {
        ClearValidationFor(RedThresholdBox);
        ClearValidationFor(OrangeThresholdBox);
        ClearValidationFor(GreenThresholdBox);
    }

    private static void ClearValidationFor(Control target)
    {
        target.Tag = null;
        target.ClearValue(BorderBrushProperty);
        target.ClearValue(BorderThicknessProperty);
    }

    private void CurrencyChaos_Checked(object sender, RoutedEventArgs e) { if (!_loading) CurrencyExaltCheck.IsChecked = false; }
    private void CurrencyExalt_Checked(object sender, RoutedEventArgs e) { if (!_loading) { CurrencyChaosCheck.IsChecked = false; QueueAutoSave(); } }
    private void CurrencyChaos_Unchecked(object sender, RoutedEventArgs e) { if (!_loading && CurrencyExaltCheck.IsChecked != true) { CurrencyChaosCheck.IsChecked = true; QueueAutoSave(); } }
    private void CurrencyExalt_Unchecked(object sender, RoutedEventArgs e) { if (!_loading && CurrencyChaosCheck.IsChecked != true) { CurrencyExaltCheck.IsChecked = true; QueueAutoSave(); } }

    private void QueueAutoSave()
    {
        if (_loading || _saveQueued) return;
        _saveQueued = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _saveQueued = false;
            SyncViewModelFromUi();

            // Validate thresholds before saving
            var redOk = decimal.TryParse(RedThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var red);
            var orangeOk = decimal.TryParse(OrangeThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var orange);
            var greenOk = decimal.TryParse(GreenThresholdBox.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out var green);

            if (redOk && orangeOk && greenOk && red < orange && orange < green)
                _ = _vm.SaveSettings();
            // If thresholds are invalid, don't save — validation highlighting stays visible

        }));
    }

    private void HdrModeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !_hdrReady) return;
        if (_vm.SetManualHdr(HdrModeCheck.IsChecked == true)) return;
        _loading = true;
        try { HdrModeCheck.IsChecked = _vm.HdrMode; }
        finally { _loading = false; }
        _sink.Emit("Could not save HDR Mode.", "red");
    }

    internal void SetDetectedHdrMode(bool? detected)
    {
        if (!_vm.ApplyDetectedHdr(detected)) return;
        _loading = true;
        try { HdrModeCheck.IsChecked = _vm.HdrMode; }
        finally { _loading = false; }
    }

    private void DebugOverlayCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = DebugOverlayCheck.IsChecked == true;
        DebugOverlayElementsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        HideDebugOverlayCheck.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        SaveDebugImagesCheck.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        QueueAutoSave();
    }

    private void RestoreWindowPosition()
    {
        Width = _debugPanelOpen
            ? (_baseWindowWidth + DebugPanelWidth) * Math.Clamp(SystemParameters.PrimaryScreenHeight / 1080.0, 1, 1.5)
            : 500;
        var pos = _vm.RestoreWindowPosition();

        if (pos is { } p && !double.IsNaN(p.Left) && !double.IsNaN(p.Top)
            && p.Left >= SystemParameters.VirtualScreenLeft
            && p.Top >= SystemParameters.VirtualScreenTop
            && p.Left + Width <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth
            && p.Top + (double.IsNaN(p.Height) ? Height : Math.Min(p.Height, SystemParameters.VirtualScreenHeight)) <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
        {
            Left = p.Left;
            Top = p.Top;
            if (!double.IsNaN(p.Height) && p.Height >= MinHeight)
                Height = Math.Min(p.Height, SystemParameters.VirtualScreenHeight);
        }
        else
        {
            Left = ((SystemParameters.WorkArea.Width - Width) / 2) + SystemParameters.WorkArea.Left;
            Top = ((SystemParameters.WorkArea.Height - Height) / 2) + SystemParameters.WorkArea.Top;
        }
    }

    private void SaveWindowPosition()
    {
        if (WindowState != WindowState.Normal) return;
        _vm.SaveWindowPosition(Left, Top, 500);
    }
    public void SetGameLanguage(string code, bool supported = true)
    {
        _vm.OcrLanguage = code;

        OcrUnsupportedLanguageWarning.Visibility = supported ? Visibility.Collapsed : Visibility.Visible;
        if (!supported)
        {
            UnsupportedLanguageName.Text = code;
            // Language pack warning is irrelevant when the language isn't supported at all
            OcrLanguageWarning.Visibility = Visibility.Collapsed;
            StopLanguagePackWatchdog();
        }

        // Auto-switch to Tesseract if Windows OCR was selected but doesn't support this language
        if ((string.Equals(code, "rus", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(code, "kor", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(_vm.OcrBackend, "windows", StringComparison.OrdinalIgnoreCase))
        {
            _vm.OcrBackend = "tesseract";
        }
        PopulateOcrBackendCombo(code);
    }
    public string GameLanguage => _vm.OcrLanguage;

    private static readonly bool _windowsOcrSupported = Environment.OSVersion.Version.Build >= 17763;

    private void PopulateOcrBackendCombo(string? language = null)
    {
        var lang = language ?? _vm.OcrLanguage;
        OcrBackendCombo.Items.Clear();
        if (_windowsOcrSupported && !string.Equals(lang, "rus", StringComparison.OrdinalIgnoreCase) && !string.Equals(lang, "kor", StringComparison.OrdinalIgnoreCase))
        {
            _ = OcrBackendCombo.Items.Add("Windows");
            _ = OcrBackendCombo.Items.Add("Tesseract");
            OcrBackendCombo.ToolTip = "Windows OCR is faster and uses less CPU, but is less accurate in some cases.&#10;&#10;It's recommended to only switch to Tesseract if Windows OCR isn't working correctly for you.";
            OcrBackendCombo.IsEnabled = true;
        }
        else if (_windowsOcrSupported && (string.Equals(lang, "rus", StringComparison.OrdinalIgnoreCase) || string.Equals(lang, "kor", StringComparison.OrdinalIgnoreCase)))
        {
            _ = OcrBackendCombo.Items.Add("Tesseract");
            OcrBackendCombo.ToolTip = "Windows OCR does not support Korean text recognition reliably.&#10;&#10;Tesseract is used automatically for Korean.";
            OcrBackendCombo.IsEnabled = false;
        }
        else
        {
            _ = OcrBackendCombo.Items.Add("Tesseract");
            OcrBackendCombo.ToolTip = "Windows OCR requires Windows 10 build 1809 or later.&#10;&#10;Only Tesseract is available on this system.";
            OcrBackendCombo.IsEnabled = false;
        }
        // Select the item matching the current backend setting
        var selected = string.Equals(_vm.OcrBackend, "tesseract", StringComparison.OrdinalIgnoreCase) ? "Tesseract" : "Windows";
        var idx = OcrBackendCombo.Items.IndexOf(selected);
        OcrBackendCombo.SelectedIndex = idx >= 0 ? idx : 0;
        UpdateOcrBackendWarning();
    }

    private void UpdateOcrBackendWarning()
    {
        if (OcrBackendWarning is null || OcrBackendTooltip is null) return;
        var isTesseract = string.Equals(OcrBackendCombo.SelectedItem as string, "Tesseract", StringComparison.OrdinalIgnoreCase);
        var isRussian = string.Equals(_vm.OcrLanguage, "rus", StringComparison.OrdinalIgnoreCase);
        var isKorean = string.Equals(_vm.OcrLanguage, "kor", StringComparison.OrdinalIgnoreCase);
        // Show warning icon when Tesseract is used (Russian, Korean, or manual switch)
        var showWarning = _windowsOcrSupported && isTesseract;
        OcrBackendWarning.Visibility = showWarning ? Visibility.Visible : Visibility.Collapsed;
        OcrBackendTooltip.Visibility = showWarning ? Visibility.Collapsed : Visibility.Visible;
        // Update tooltip text for language-specific restrictions
        if (isRussian)
            OcrBackendWarning.ToolTip = "Russian is only supported with Tesseract — Windows OCR cannot recognize Cyrillic text reliably.";
        else if (isKorean)
            OcrBackendWarning.ToolTip = "Korean is only supported with Tesseract — Windows OCR cannot recognize Hangul text reliably.";
        else
            OcrBackendWarning.ToolTip = "Tesseract is significantly slower and uses more CPU than Windows OCR. Switch back unless you have issues with Windows OCR.";
    }

    private void AutoSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        QueueAutoSave();
    }

    private void OpenWithPoE2_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = OpenWithPoE2Check.IsChecked == true;
        _vm.OpenWithPoE2 = enabled;
        AutoRestartCheck.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        if (enabled)
            RpcServiceRunner.Register();
        else
        {
            RpcServiceRunner.Unregister();
            RpcServiceRunner.SignalExit();
        }
        QueueAutoSave();
    }

    private void ComboSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        QueueAutoSave();
    }

    private void OcrBackendCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateOcrBackendWarning();
        QueueAutoSave();
    }

    private void CaptureModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateCaptureModeWarning();
        QueueAutoSave();
    }

    private void UpdateCaptureModeWarning()
    {
        if (CaptureModeWarning is null || CaptureModeTooltip is null) return;
        var lsRunning = IsLosslessScalingRunning();
        var hasFailedModes = _metrics?.FailedCaptureModes.Count > 0;
        var showWarning = lsRunning || hasFailedModes;
        CaptureModeWarning.Visibility = showWarning ? Visibility.Visible : Visibility.Collapsed;
        CaptureModeTooltip.Visibility = showWarning ? Visibility.Collapsed : Visibility.Visible;
        if (lsRunning)
        {
            CaptureModeCombo.IsEnabled = false;
            CaptureModeWarning.ToolTip = "Lossless Scaling is running — capture locked to Desktop mode for compatibility.";
            // Lock to Desktop mode when LS is running; find and select it
            for (var i = 0; i < CaptureModeCombo.Items.Count; i++)
            {
                if (string.Equals(CaptureModeCombo.Items[i] as string, "Desktop", StringComparison.OrdinalIgnoreCase))
                { CaptureModeCombo.SelectedIndex = i; break; }
            }
        }
        else if (hasFailedModes)
        {
            CaptureModeCombo.IsEnabled = true;
            var failedList = string.Join(", ", _metrics!.FailedCaptureModes.Keys);
            CaptureModeWarning.ToolTip = $"The following capture modes are not working on your system and will be ignored: {failedList}.\nThe active mode will update automatically.";
        }
        else
        {
            CaptureModeCombo.IsEnabled = true;
        }
    }

    private void PopulatePricingSourceCombo()
    {
        PricingSourceCombo.Items.Clear();
        _ = PricingSourceCombo.Items.Add("poe2scout");
        _ = PricingSourceCombo.Items.Add("poe.ninja");
        PricingSourceCombo.SelectedIndex = 0;
    }

    private void PricingSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdatePricingSourceWarning();
        QueueAutoSave();
    }

    private void UpdatePricingSourceWarning()
    {
        var isPoeNinja = string.Equals(
            PricingSourceCombo.SelectedItem as string, "poe.ninja", StringComparison.OrdinalIgnoreCase);
        PricingSourceWarning.Visibility = isPoeNinja ? Visibility.Visible : Visibility.Collapsed;
        PricingSourceTooltip.Visibility = isPoeNinja ? Visibility.Collapsed : Visibility.Visible;

        // Disable and dim trade volume controls when poe.ninja is selected (not supported)
        var tvOpacity = isPoeNinja ? 0.35 : 1.0;
        TradeVolumeCheck.IsEnabled = !isPoeNinja;
        TradeVolumeCheck.Opacity = tvOpacity;
        TradeVolumeMatchColorCheck.IsEnabled = !isPoeNinja;
        TradeVolumeMatchColorCheck.Opacity = tvOpacity;
        TradeVolumeBannerCheck.IsEnabled = !isPoeNinja;
        TradeVolumeBannerCheck.Opacity = tvOpacity;
        TradeVolumePoeNinjaWarning.Visibility = isPoeNinja ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PopulateLogLevelCombo()
    {
        LogLevelCombo.Items.Clear();
        _ = LogLevelCombo.Items.Add(new ComboBoxItem { Content = "Trace", Tag = "Trace" });
        _ = LogLevelCombo.Items.Add(new ComboBoxItem { Content = "Debug", Tag = "Debug" });
        _ = LogLevelCombo.Items.Add(new ComboBoxItem { Content = "Information", Tag = "Information" });
        LogLevelCombo.SelectedIndex = 2; // Information
    }

    private void PopulateCaptureModeCombo()
    {
        CaptureModeCombo.Items.Clear();
        _ = CaptureModeCombo.Items.Add("PrintWindow");
        _ = CaptureModeCombo.Items.Add("Desktop");

        var mode = _vm.CaptureMode;
        for (var i = 0; i < CaptureModeCombo.Items.Count; i++)
        {
            if (string.Equals(CaptureModeCombo.Items[i] as string, mode, StringComparison.OrdinalIgnoreCase))
            { CaptureModeCombo.SelectedIndex = i; break; }
        }
        if (CaptureModeCombo.SelectedIndex < 0)
            CaptureModeCombo.SelectedIndex = 0;

        UpdateCaptureModeWarning();
    }
}

public sealed class LogEntryViewModel : INotifyPropertyChanged
{
    public string RawMessage { get; set; } = "";
    public DateTime Timestamp { get; set; }
    public int Count { get; set; } = 1;
    public Brush? ForegroundBrush { get; set; }
    public Microsoft.Extensions.Logging.LogLevel LogLevel { get; set; }

    public string TimestampText { get; set { field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimestampText))); } } = "";

    public string MessageText { get; set { field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MessageText))); } } = "";

    public string CountText { get; set { field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText))); } } = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void UpdateDisplayText()
    {
        TimestampText = $"{Timestamp:HH:mm:ss}";
        CountText = Count > 1 ? $"(x{Count})" : "";
    }

    public void SetInitialText()
    {
        MessageText = RawMessage;
        UpdateDisplayText();
    }
}
// force rebuild 17:04:26
