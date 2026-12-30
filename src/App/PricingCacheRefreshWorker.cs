using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Pricing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RuneshapePriceChecker.App.Dashboard;

namespace RuneshapePriceChecker.App;

public sealed class PricingCacheRefreshWorker(
    InMemoryPricingCache cache,
    IOptionsMonitor<PricingCacheOptions> options,
    IOptionsMonitor<OcrOptions> ocrOptions,
    ILogger<PricingCacheRefreshWorker> logger,
    DashboardService dashboard) : BackgroundService
{
    private readonly IOptionsMonitor<PricingCacheOptions> _options = options;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var refreshLock = new object();
        var refreshCts = new CancellationTokenSource();
        var lastPricingSource = _options.CurrentValue.PricingSource;
        var lastLeague = _options.CurrentValue.League;

        // When the PoE2 config file language changes, reload translations immediately
        // so OCR-detected items don't return N/A while waiting for the next refresh cycle.
        Poe2ConfigFile.ConfigChanged += OnGameConfigChanged;

        var subscription = _options.OnChange((updated, _) =>
        {
            lock (refreshLock)
            {
                if (string.Equals(updated.PricingSource, lastPricingSource, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(updated.League, lastLeague, StringComparison.OrdinalIgnoreCase)) return;
                lastPricingSource = updated.PricingSource;
                lastLeague = updated.League;
                refreshCts.Cancel();
            }
        });

        while (!stoppingToken.IsCancellationRequested)
        {
            CancellationToken refreshToken;
            lock (refreshLock)
            {
                if (refreshCts.IsCancellationRequested)
                {
                    refreshCts.Dispose();
                    refreshCts = new CancellationTokenSource();
                }
                refreshToken = refreshCts.Token;
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, refreshToken);
            TimeSpan delay;
            var startedLeague = _options.CurrentValue.League;
            var startedSource = _options.CurrentValue.PricingSource;

            try
            {
                logger.LogDebug("Pricing cache refresh starting (source={Source}, league={League})...",
                    _options.CurrentValue.PricingSource, _options.CurrentValue.League);
                await cache.RefreshAsync(linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (dashboard.Metrics is { } metrics)
                    metrics.PricingSource = cache.ActivePricingSource ?? _options.CurrentValue.PricingSource;
                // Use the actual game language (from PoE2 config)
                var gameLang = Poe2ConfigFile.Language ?? ocrOptions.CurrentValue.Language;
                cache.SetOcrLanguage(gameLang);
                logger.LogInformation("Pricing cache refreshed at {Timestamp} (lang={Lang})", DateTimeOffset.UtcNow, gameLang);
                dashboard.ClearPricingFailure();

                delay = TimeSpan.FromMinutes(15);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (refreshToken.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception) when (refreshToken.IsCancellationRequested
                || !string.Equals(startedLeague, _options.CurrentValue.League, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(startedSource, _options.CurrentValue.PricingSource, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Pricing cache refresh failed — retrying in 5s.");
                dashboard.SetStatus("Failed to fetch prices", "red");
                delay = TimeSpan.FromSeconds(5);
            }

            try { await Task.Delay(delay, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
        }

        Poe2ConfigFile.ConfigChanged -= OnGameConfigChanged;
        subscription?.Dispose();
        lock (refreshLock) refreshCts.Dispose();
    }

    private void OnGameConfigChanged()
    {
        try
        {
            var gameLang = Poe2ConfigFile.Language ?? ocrOptions.CurrentValue.Language;
            if (string.IsNullOrEmpty(gameLang)) return;
            cache.SetOcrLanguage(gameLang);
            logger.LogInformation("Translations reloaded for game language change to '{Lang}'", gameLang);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to reload translations after game language change.");
        }
    }
}
