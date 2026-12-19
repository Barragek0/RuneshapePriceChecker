using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RuneshapePriceChecker.Pricing;

public sealed class PricingSourceRouter(
    IServiceProvider serviceProvider,
    IOptionsMonitor<PricingCacheOptions> options,
    ILogger<PricingSourceRouter>? logger = null) : IPricingSource
{
    private IPricingSource Current
    {
        get
        {
            var isPoe2Scout = string.Equals(options.CurrentValue.PricingSource, "poe2scout", StringComparison.OrdinalIgnoreCase);
            logger?.LogDebug("Pricing source resolved: {Source}", isPoe2Scout ? "poe2scout" : "poe.ninja");
            return isPoe2Scout
                ? serviceProvider.GetRequiredService<Poe2ScoutClient>()
                : serviceProvider.GetRequiredService<PoeNinjaClient>();
        }
    }

    public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken cancellationToken)
    {
        logger?.LogTrace("FetchLeaguesAsync via {Source}", options.CurrentValue.PricingSource);
        return Current.FetchLeaguesAsync(cancellationToken);
    }

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken cancellationToken)
    {
        var preferredIsScout = string.Equals(options.CurrentValue.PricingSource, "poe2scout", StringComparison.OrdinalIgnoreCase);
        var preferredName = preferredIsScout ? "poe2scout" : "poe.ninja";
        var alternateName = preferredIsScout ? "poe.ninja" : "poe2scout";
        var preferred = preferredIsScout ? (IPricingSource)serviceProvider.GetRequiredService<Poe2ScoutClient>() : serviceProvider.GetRequiredService<PoeNinjaClient>();
        var alternate = preferredIsScout ? (IPricingSource)serviceProvider.GetRequiredService<PoeNinjaClient>() : serviceProvider.GetRequiredService<Poe2ScoutClient>();
        logger?.LogDebug("FetchPricesAsync: league={League}, source={Source}", league, preferredName);

        var result = await TryFetchAsync(preferred, preferredName, league, cancellationToken).ConfigureAwait(false);
        if (result is not null) return result with { Source = preferredName };

        logger?.LogWarning("Pricing source {Source} failed; trying {Alternate} for league {League}.", preferredName, alternateName, league);
        result = await TryFetchAsync(alternate, alternateName, league, cancellationToken).ConfigureAwait(false);
        return result is not null ? result with { Source = alternateName }
            : throw new InvalidOperationException($"Both pricing sources failed for league '{league}'.");
    }

    private async Task<PricingSnapshot?> TryFetchAsync(IPricingSource source, string name, string league, CancellationToken cancellationToken)
    {
        try
        {
            var result = await source.FetchPricesAsync(league, cancellationToken).ConfigureAwait(false);
            if (result.HasFetchFailures || (result.ExactPrices.Count == 0 && result.UniqueCategoryRanges.Count == 0))
            {
                logger?.LogWarning("Pricing source {Source} returned incomplete or empty data for league {League}.", name, league);
                return null;
            }
            logger?.LogDebug("FetchPricesAsync completed for {Source} (league={League})", name, league);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger?.LogError(ex, "FetchPricesAsync failed for {Source} (league={League}): {Context}",
                name, league, ErrorContext.FromException(ex));
            return null;
        }
    }
}
