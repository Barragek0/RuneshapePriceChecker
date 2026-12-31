using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.App.Dashboard;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.OCR;

namespace RuneshapePriceChecker.Startup;

internal sealed class UpdateChecker(
    IOptions<UpdateOptions> updateOptions,
    IOptionsMonitor<AppOptions> appOptions,
    IHostApplicationLifetime lifetime,
    ILogger<UpdateChecker> logger,
    DashboardService dashboard,
    IHttpClientFactory httpClientFactory) : IHostedService
{
    private const string GitHubApiBaseUrl = "https://api.github.com";
    private const string GitHubRepoOwner = "Barragek0";
    private const string GitHubRepoName = "RuneshapePriceChecker";
    private string? _downloadUrl;
    private string? _localZipPath;
    private string? _changelogVersion;
    private string? _cachedVersionText;
    private CancellationToken _stoppingToken;

    internal const string UpdateMarkerName = ".update-pending";
    internal static string UpdateMarkerPath => Path.Combine(AppContext.BaseDirectory, UpdateMarkerName);
    internal const string StagingDirPrefix = "runeshape-staging-";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stoppingToken = cancellationToken;
        DashboardService.UpdateTrigger = progress => _ = ApplyUpdateAsync(progress);

        // Repair broken v1.0.0 self-contained updater on startup
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            await RepairBrokenUpdaterIfNeededAsync();
        }, cancellationToken);

        _ = Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await CheckForUpdatesAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    private async Task RepairBrokenUpdaterIfNeededAsync()
    {
        var installDir = AppContext.BaseDirectory;
        var updaterPath = Path.Combine(installDir, "Update.exe");
        if (!File.Exists(updaterPath)) return;
        if (new FileInfo(updaterPath).Length < 10_000_000) return;

        logger.LogWarning("Found broken v1.0.0 self-contained updater. Repairing...");
        try
        {
            var latest = await FetchLatestReleaseWithRetryAsync(
                GitHubRepoOwner, GitHubRepoName, updateOptions.Value.IgnorePrereleases);
            if (latest is null) return;
            var zipAsset = latest.Assets?.FirstOrDefault(a =>
                a.Name?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true &&
                a.BrowserDownloadUrl is not null);
            if (zipAsset is null) return;

            var tempZip = Path.Combine(Path.GetTempPath(), $"runeshape-repair-{Guid.NewGuid():N}.zip");
            try
            {
                using var http = httpClientFactory.CreateClient("GitHub");
                await using var stream = await http.GetStreamAsync(zipAsset.BrowserDownloadUrl);
                await using var fs = File.Create(tempZip);
                await stream.CopyToAsync(fs);

                using var archive = ZipFile.OpenRead(tempZip);
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase));
                if (entry is null) return;

                var tmp = updaterPath + ".repairtmp";
                entry.ExtractToFile(tmp, overwrite: true);
                try { File.Delete(updaterPath); } catch { }
                File.Move(tmp, updaterPath);
                logger.LogInformation("Update.exe repaired successfully.");
            }
            finally { try { File.Delete(tempZip); } catch { } }
        }
        catch (Exception ex) { logger.LogWarning(ex, "Updater repair failed."); }
    }

    private void RunPowerShellUpdate(string zipPath, string stagingDir, string installDir)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"runeshape-update-{Guid.NewGuid():N}.ps1");
        var logDir = Path.Combine(installDir, "logs");
        var logPath = Path.Combine(logDir, $"{DateTime.Now:yyyyMMdd-HHmmss.fff}-{Guid.NewGuid():N}-update.txt");
        try
        {
            Directory.CreateDirectory(logDir);
            File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss.fff} Preparing PowerShell update.\n");
        }
        catch { /* Diagnostics must not prevent the update. */ }

        File.WriteAllText(scriptPath, CreateUpdateScript(zipPath, stagingDir, installDir, scriptPath, logPath, Environment.ProcessId));
        try
        {
            _ = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to launch PowerShell update script from {Path}: {Context}", scriptPath, ErrorContext.FromException(ex));
            try { File.Delete(scriptPath); } catch { }
            try { File.Delete(UpdateMarkerPath); } catch { }
            DashboardWindow.IsUpdating = false;
            throw;
        }
        logger.LogInformation("PowerShell update script launched.");
    }

    internal static string CreateUpdateScript(string zipPath, string stagingDir, string installDir, string scriptPath, string logPath, int appProcessId)
    {
        var escapedZip = zipPath.Replace("'", "''");
        var escapedInstall = installDir.Replace("'", "''");
        var escapedStage = stagingDir.Replace("'", "''");
        return $@"
        $ErrorActionPreference = 'Stop'
        function Write-UpdateLog([string]$message) {{
            try {{ [System.IO.File]::AppendAllText('{logPath.Replace("'", "''")}', ('{{0:HH:mm:ss.fff}} {{1}}' -f (Get-Date), $message) + [Environment]::NewLine) }} catch {{ }}
        }}
        $stage = 'startup'
        try {{
            Write-UpdateLog ('PowerShell started. Version={{0}}; process id={{1}}; app process id={{2}}; OS={{3}}; 64-bit process={{4}}.' -f $PSVersionTable.PSVersion, $PID, {appProcessId}, [Environment]::OSVersion.VersionString, [Environment]::Is64BitProcess)
            Write-UpdateLog ('Archive: {{0}}; staging: {{1}}; install: {{2}}.' -f '{escapedZip}', '{escapedStage}', '{escapedInstall}')
            Start-Sleep -Seconds 2
            Write-UpdateLog ('App process still running after wait: {{0}}.' -f [bool](Get-Process -Id {appProcessId} -ErrorAction SilentlyContinue))
            $stage = 'load archive module'
            Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Archive\Microsoft.PowerShell.Archive.psd1') -Force
            $archiveModule = Get-Module Microsoft.PowerShell.Archive
            Write-UpdateLog ('Archive module: {{0}}; version={{1}}.' -f $archiveModule.Path, $archiveModule.Version)
            $stage = 'extract archive'
            Write-UpdateLog 'Extracting update archive.'
            Microsoft.PowerShell.Archive\Expand-Archive -LiteralPath '{escapedZip}' -DestinationPath '{escapedStage}' -Force
            Write-UpdateLog 'Archive extracted.'
            Remove-Item '{escapedZip}' -Force -ErrorAction SilentlyContinue
            $stage = 'enumerate files'
            $files = @(Get-ChildItem '{escapedStage}' -Recurse -File)
            Write-UpdateLog ('Files to copy: {{0}}.' -f $files.Count)
            $stage = 'copy files'
            $index = 0
            $files | ForEach-Object {{
                $index++
                $relative = $_.FullName.Substring('{escapedStage}'.Length + 1)
                $fileKind = if ($relative -eq 'RuneshapePriceChecker.exe') {{ 'application executable' }} else {{ 'other file' }}
                Write-UpdateLog ('Copying file {{0}} of {{1}} ({{2}}): {{3}}.' -f $index, $files.Count, $fileKind, $relative)
                $target = Join-Path '{escapedInstall}' $relative
                $targetDir = Split-Path $target -Parent
                if (-not (Test-Path $targetDir)) {{ New-Item -ItemType Directory -Path $targetDir -Force | Out-Null }}
                Copy-Item $_.FullName $target -Force
                Write-UpdateLog ('Copied file {{0}} of {{1}}.' -f $index, $files.Count)
            }}
            $stage = 'remove staging directory'
            Write-UpdateLog 'Removing staging directory.'
            Remove-Item '{escapedStage}' -Recurse -Force
            $stage = 'remove update marker'
            Remove-Item (Join-Path '{escapedInstall}' '{UpdateMarkerName}') -Force -ErrorAction SilentlyContinue
            Write-UpdateLog ('Update marker still exists: {{0}}.' -f (Test-Path (Join-Path '{escapedInstall}' '{UpdateMarkerName}')))
            $stage = 'restart application'
            Write-UpdateLog 'Starting updated application.'
            $restarted = Start-Process (Join-Path '{escapedInstall}' 'RuneshapePriceChecker.exe') -PassThru
            Write-UpdateLog ('Restart requested. Process id={{0}}.' -f $restarted.Id)
        }} catch {{
            $errorType = $_.Exception.GetType().FullName
            $errorCode = $_.Exception.HResult
            $line = $_.InvocationInfo.ScriptLineNumber
            Write-UpdateLog ('Update failed at {{0}}. Exception={{1}}; HResult={{2}}; script line={{3}}.' -f $stage, $errorType, $errorCode, $line)
            Write-UpdateLog ('Error details: {{0}}' -f ($_ | Format-List * -Force | Out-String))
            Write-UpdateLog ('Exception and .NET stack trace: {{0}}' -f $_.Exception.ToString())
            Write-UpdateLog ('PowerShell stack trace: {{0}}' -f $_.ScriptStackTrace)
            $inner = $_.Exception.InnerException
            while ($null -ne $inner) {{
                Write-UpdateLog ('Inner exception={{0}}; HResult={{1}}.' -f $inner.GetType().FullName, $inner.HResult)
                $inner = $inner.InnerException
            }}
        }} finally {{
            Remove-Item '{scriptPath.Replace("'", "''")}' -Force -ErrorAction SilentlyContinue
        }}
        ";
    }

    private async Task CheckForUpdatesAsync()
    {
        var opts = updateOptions.Value;
        var forceUpdate = appOptions.CurrentValue.ForceUpdateAvailable;

        if (!opts.AutoUpdate && !forceUpdate)
            return;

        dashboard.SetStatus("Checking for updates...", "green");
        logger.LogInformation("Checking for updates...");

        try
        {
            var currentVersionText = _cachedVersionText;
            if (currentVersionText is null)
            {
                var attr = typeof(UpdateChecker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                currentVersionText = _cachedVersionText = attr?.InformationalVersion ?? "";
            }
            if (string.IsNullOrWhiteSpace(currentVersionText))
            {
                logger.LogInformation("No embedded version found. Skipping update check.");
                return;
            }

            var plusIndex = currentVersionText.IndexOf('+');
            if (plusIndex >= 0) currentVersionText = currentVersionText[..plusIndex];

            if (!TryParseVersion(currentVersionText, out var currentVersion))
            {
                logger.LogInformation("Cannot parse current version '{Version}'. Skipping update check.", currentVersionText);
                return;
            }

            logger.LogInformation("Current version: {Version}", currentVersion);

            GitHubRelease? latest;
            try
            {
                latest = await FetchLatestReleaseWithRetryAsync(GitHubRepoOwner, GitHubRepoName, opts.IgnorePrereleases);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (latest is null)
            {
                logger.LogInformation("No GitHub releases found. Assuming up to date.");
                if (forceUpdate)
                {
                    _localZipPath = FindLocalReleaseZip();
                    if (_localZipPath is not null)
                    {
                        _downloadUrl = "local";
                        dashboard.ShowUpdateButton();
                    }
                }
                return;
            }

            var zipAsset = latest.Assets?.FirstOrDefault(a =>
                a.Name?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true &&
                a.BrowserDownloadUrl is not null);

            if (zipAsset is null && !forceUpdate)
            {
                logger.LogInformation("Latest release has no .zip asset. Skipping update.");
                return;
            }

            var latestVersionText = (latest.TagName ?? string.Empty).TrimStart('v', 'V');
            if (!TryParseVersion(latestVersionText, out var latestVersion))
            {
                logger.LogInformation("Cannot parse GitHub tag '{Tag}' as semver. Skipping update.", latest.TagName);
                return;
            }

            if (latestVersion <= currentVersion && !forceUpdate)
            {
                logger.LogInformation("Already up to date ({Current} >= {Latest}).", currentVersion, latestVersion);

                if (latestVersion == currentVersion && !string.IsNullOrWhiteSpace(latest.Body))
                {
                    _changelogVersion = latestVersionText;
                    WriteChangelogIfNotAlreadyShown();
                }

                return;
            }

            if (forceUpdate)
            {
                _localZipPath = FindLocalReleaseZip();
                if (_localZipPath is not null)
                {
                    _downloadUrl = "local";
                    logger.LogInformation("ForceUpdateAvailable: using local zip {Path}", _localZipPath);
                }
                else if (zipAsset?.BrowserDownloadUrl is not null)
                {
                    _downloadUrl = zipAsset.BrowserDownloadUrl;
                }
            }
            else if (zipAsset?.BrowserDownloadUrl is not null)
            {
                _downloadUrl = zipAsset.BrowserDownloadUrl;
            }

            _changelogVersion = latestVersionText;
            dashboard.ShowUpdateButton();

            // If auto-apply was requested (e.g. via --App:AutoApplyUpdate=true), trigger now.
            // The earlier auto-apply attempt in DashboardWindow.Loaded may have fired before
            // CheckForUpdatesAsync had set _downloadUrl, so we retry here.
            if (appOptions.CurrentValue.AutoApplyUpdate && _downloadUrl is not null)
                _ = ApplyUpdateAsync();

            if (latestVersion > currentVersion)
                logger.LogInformation("Update available: {Current} -> {Latest}", currentVersion, latestVersion);
        }
        finally
        {
            dashboard.SetStatus("Waiting for PoE2 window", "amber");
        }
    }

    private static string? FindLocalReleaseZip()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "bin", "Release", "RuneshapePriceChecker.zip"),
            Path.Combine(AppContext.BaseDirectory, "RuneshapePriceChecker.zip"),
        };

        foreach (var path in candidates)
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full)) return full;
        }

        return null;
    }

    public async Task ApplyUpdateAsync(IProgress<int>? progress = null)
    {
        // Save and clear _downloadUrl to guard against concurrent calls
        var downloadUrl = Interlocked.Exchange(ref _downloadUrl, null);
        if (downloadUrl is null)
        {
            dashboard.HideUpdateOverlay();
            return;
        }

        DashboardWindow.IsUpdating = true;
        WriteChangelogToSettings();

        var installDir = AppContext.BaseDirectory;
        var tempZip = Path.Combine(Path.GetTempPath(), $"runeshape-update-{Guid.NewGuid():N}.zip");

        try
        {
            logger.LogInformation("Starting update download...");
            progress?.Report(0);

            if (downloadUrl == "local" && _localZipPath is not null)
            {
                File.Copy(_localZipPath, tempZip);
                logger.LogInformation("Copied local zip for update simulation.");
            }
            else
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                using var response = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead);
                _ = response.EnsureSuccessStatusCode();

                var total = response.Content.Headers.ContentLength ?? -1;
                await using var stream = await response.Content.ReadAsStreamAsync();
                await using var fileStream = File.Create(tempZip);

                var buffer = new byte[8192];
                var downloaded = 0L;
                var lastReported = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read));
                    downloaded += read;
                    int pct;
                    if (total > 0)
                        pct = (int)(downloaded * 100 / total);
                    else
                        pct = Math.Min(99, lastReported + 1);

                    if (pct != lastReported && progress is not null)
                    {
                        lastReported = pct;
                        progress.Report(pct);
                    }
                }
            }

            // Write marker before launching PowerShell so startup can detect interrupted updates
            var stagingDir = Path.Combine(Path.GetTempPath(), $"{StagingDirPrefix}{Guid.NewGuid():N}");
            try { File.WriteAllText(UpdateMarkerPath, stagingDir); } catch { }

            logger.LogInformation("Download complete. Extracting updater...");
            progress?.Report(100);

            if (downloadUrl == "local")
            {
                progress?.Report(100);
            }

            logger.LogInformation("Extracting update...");

            // Kill background --rpcservice so the EXE file isn't locked during copy.
            logger.LogInformation("Kill loop: scanning for other RuneshapePriceChecker processes (self={SelfPid})", Environment.ProcessId);
            var selfId = Environment.ProcessId;
            for (var i = 0; i < 60; i++)
            {
                var pids = NativeMethods.FindProcessIdsByName("RuneshapePriceChecker");
                var anyKilled = false;
                foreach (var pid in pids)
                {
                    if (pid == selfId) continue;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        logger.LogInformation("Kill loop: killing PID {Pid}", pid);
                        p.Kill();
                        anyKilled = true;
                        if (!p.WaitForExit(500))
                            logger.LogWarning("Kill loop: PID {Pid} did not respond to kill within 500ms", pid);
                        else
                            logger.LogInformation("Kill loop: PID {Pid} exited", pid);
                    }
                    catch (Exception ex) { logger.LogWarning(ex, "Kill loop: failed to kill PID {Pid}", pid); }
                }
                if (!anyKilled) { logger.LogInformation("Kill loop: no other processes found, breaking"); break; }
                logger.LogInformation("Kill loop: waiting 100ms for processes to exit (iteration {Iter})", i);
                await Task.Delay(100);
            }
            // Final pass right before PowerShell to catch any straggler
            logger.LogInformation("Kill loop: final KillExistingService pass");
            RpcServiceRunner.KillExistingService();
            RunPowerShellUpdate(tempZip, stagingDir, installDir);
            await Task.Delay(500);
            DashboardWindow.IsUpdating = false;
            lifetime.StopApplication();
        }
        catch (Exception ex)
        {
            try { File.Delete(tempZip); } catch { }
            try { File.Delete(UpdateMarkerPath); } catch { }
            logger.LogError(ex, "Update failed: {Context} (URL: {Url})", ErrorContext.FromException(ex), downloadUrl);
            throw;
        }
        finally
        {
            DashboardWindow.IsUpdating = false;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private async Task<GitHubRelease?> FetchLatestReleaseWithRetryAsync(string owner, string repo, bool ignorePrereleases)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            _stoppingToken.ThrowIfCancellationRequested();

            try
            {
                return await FetchLatestReleaseAsync(owner, repo, ignorePrereleases).ConfigureAwait(false);
            }
            catch (RateLimitExceededException rle)
            {
                logger.LogWarning(
                    "Github rate limit exceeded. Resets at {ResetTime:yyyy-MM-dd HH:mm:ss} UTC ({Remaining} remaining until then).",
                    rle.ResetTime, rle.RemainingString);
                dashboard.SetStatus("Github rate limited — waiting...", "orange");

                var waitTime = rle.ResetTime - DateTimeOffset.UtcNow;
                if (waitTime > TimeSpan.Zero && waitTime < TimeSpan.FromHours(1))
                {
                    try
                    {
                        await Task.Delay(waitTime, _stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
                else
                {
                    // Don't wait more than an hour; let the next scheduled check handle it
                    break;
                }
            }
            catch (Exception ex)
            {
                var delay = attempt switch
                {
                    0 => TimeSpan.FromSeconds(10),
                    1 => TimeSpan.FromSeconds(30),
                    _ => TimeSpan.FromSeconds(90)
                };

                logger.LogError(
                    "GitHub API unreachable ({Reason}). Retrying in {Delay}s... (attempt {Attempt}/3)",
                    ex.Message, (int)delay.TotalSeconds, attempt + 1);
                dashboard.SetStatus("GitHub API unreachable — retrying...", "red");

                try
                {
                    await Task.Delay(delay, _stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        _stoppingToken.ThrowIfCancellationRequested();
        return null;
    }

    private async Task<GitHubRelease?> FetchLatestReleaseAsync(string owner, string repo, bool ignorePrereleases)
    {
        using var http = httpClientFactory.CreateClient("GitHub");

        var baseUrl = updateOptions.Value.GitHubApiBaseUrl ?? GitHubApiBaseUrl;
        var url = $"{baseUrl}/repos/{owner}/{repo}/releases?per_page=10";

        var response = await http.GetAsync(url);
        LogRateLimitHeaders(response);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or (System.Net.HttpStatusCode)429)
        {
            var resetTime = ReadRateLimitReset(response);
            var remaining = ReadRateLimitRemaining(response);
            throw new RateLimitExceededException(resetTime, remaining);
        }

        _ = response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (json.ValueKind != JsonValueKind.Array) return null;

        foreach (var release in json.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object) continue;

            var isPrerelease = release.TryGetProperty("prerelease", out var prereleaseProp) &&
                               prereleaseProp.ValueKind == JsonValueKind.True;

            if (ignorePrereleases && isPrerelease) continue;

            var tagName = release.TryGetProperty("tag_name", out var tagProp) &&
                          tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()!
                : string.Empty;

            var body = release.TryGetProperty("body", out var bodyProp) &&
                       bodyProp.ValueKind == JsonValueKind.String
                ? bodyProp.GetString()
                : null;

            List<GitHubAsset> assets = [];
            if (release.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    var downloadUrl = asset.TryGetProperty("browser_download_url", out var dlProp) ? dlProp.GetString() : null;
                    var size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var s) ? s : (long?)null;
                    assets.Add(new GitHubAsset(name, downloadUrl, size));
                }
            }

            return new GitHubRelease(tagName, assets, body);
        }

        return null;
    }

    private void WriteChangelogToSettings()
    {
        try
        {
            var configPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            var configDir = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(configDir) && !Directory.Exists(configDir))
                _ = Directory.CreateDirectory(configDir);

            System.Text.Json.Nodes.JsonNode root;
            if (File.Exists(configPath))
            {
                var json = File.ReadAllText(configPath, System.Text.Encoding.UTF8);
                root = System.Text.Json.Nodes.JsonNode.Parse(json) ?? new System.Text.Json.Nodes.JsonObject();
            }
            else
            {
                root = new System.Text.Json.Nodes.JsonObject();
            }

            if (root["Changelog"] is not System.Text.Json.Nodes.JsonObject changelog)
            {
                changelog = [];
                root["Changelog"] = changelog;
            }

            changelog["Shown"] = false;
            if (!string.IsNullOrWhiteSpace(_changelogVersion))
                changelog["Version"] = _changelogVersion;

            var jsonResult = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, jsonResult + Environment.NewLine, System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write changelog to settings.");
        }
    }

    private void WriteChangelogIfNotAlreadyShown()
    {
        try
        {
            var configPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            if (!File.Exists(configPath))
            {
                WriteChangelogToSettings();
                return;
            }

            var json = File.ReadAllText(configPath, System.Text.Encoding.UTF8);
            var root = System.Text.Json.Nodes.JsonNode.Parse(json);
            if (root?["Changelog"] is System.Text.Json.Nodes.JsonObject existing)
            {
                var shown = existing["Shown"]?.GetValue<bool>() ?? false;
                var existingVersion = existing["Version"]?.GetValue<string>();

                if (shown && string.Equals(existingVersion, _changelogVersion, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogTrace("Changelog for {Version} already shown, skipping.", _changelogVersion);
                    return;
                }
            }

            WriteChangelogToSettings();
            logger.LogInformation("Wrote pending changelog for {Version} to settings.", _changelogVersion);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to check/write changelog to settings.");
        }
    }

    internal static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0);
        var match = Regex.Match(text, @"^(\d+)\.(\d+)\.(\d+)$");
        if (!match.Success) return false;

        version = new Version(
            int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture));
        return true;
    }

    private void LogRateLimitHeaders(HttpResponseMessage response)
    {
        var remaining = ReadRateLimitRemaining(response);
        var reset = ReadRateLimitReset(response);

        if (remaining >= 0)
        {
            var resetStr = reset > DateTimeOffset.MinValue
                ? $", resets at {reset:yyyy-MM-dd HH:mm:ss} UTC"
                : string.Empty;
            if (remaining <= 5)
                logger.LogWarning("Github rate limit: {Remaining} remaining{ResetInfo}", remaining, resetStr);
            else if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Github rate limit: {Remaining} remaining{ResetInfo}", remaining, resetStr);
        }
    }

    private static int ReadRateLimitRemaining(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
            int.TryParse(values.FirstOrDefault(), out var remaining))
        {
            return remaining;
        }
        return -1;
    }

    private static DateTimeOffset ReadRateLimitReset(HttpResponseMessage response)
    {
        // Primary: X-RateLimit-Reset (Unix epoch seconds)
        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) &&
            long.TryParse(resetValues.FirstOrDefault(), out var unixSeconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }

        // Secondary: Retry-After header (seconds or HTTP-date)
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Date.HasValue)
                return retryAfter.Date.Value;
            if (retryAfter.Delta.HasValue)
                return DateTimeOffset.UtcNow + retryAfter.Delta.Value;
        }

        return DateTimeOffset.MinValue;
    }
}

internal sealed class RateLimitExceededException : Exception
{
    public DateTimeOffset ResetTime { get; }
    public string RemainingString { get; } = "?";

    public RateLimitExceededException()
    {
    }

    public RateLimitExceededException(string message) : base(message)
    {
    }

    public RateLimitExceededException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public RateLimitExceededException(DateTimeOffset resetTime, int remaining)
        : base($"Github API rate limit exceeded. Resets at {resetTime:yyyy-MM-dd HH:mm:ss} UTC.")
    {
        ResetTime = resetTime;
        RemainingString = remaining >= 0 ? remaining.ToString(CultureInfo.InvariantCulture) : "?";
    }
}

internal sealed class UpdateOptions
{
    public bool AutoUpdate { get; set; } = true;
    public bool IgnorePrereleases { get; set; }
    public string? GithubToken { get; set; }
    public string? GitHubApiBaseUrl { get; set; }
}

internal sealed record GitHubRelease(string TagName, List<GitHubAsset>? Assets, string? Body = null);
internal sealed record GitHubAsset(string? Name, string? BrowserDownloadUrl, long? Size);
