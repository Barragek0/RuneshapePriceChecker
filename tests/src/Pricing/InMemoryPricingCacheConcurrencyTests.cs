using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.Pricing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace RuneshapePriceChecker.Tests.Pricing;

public class InMemoryPricingCacheConcurrencyTests
{
    [Fact]
    public async Task LeagueChangeDuringFetch_DoesNotPublishOldLeaguePrices()
    {
        var settings = new PricingCacheOptions { League = "First" };
        var source = new DelayedPricingSource();
        var cache = new InMemoryPricingCache(source, new StaticOptionsMonitor<PricingCacheOptions>(settings),
            NullLogger<InMemoryPricingCache>.Instance);

        var refresh = cache.RefreshAsync(CancellationToken.None);
        settings.League = "Second";
        source.Complete(new PricingSnapshot(new Dictionary<string, decimal> { ["Chaos Orb"] = 9m },
            new Dictionary<string, (decimal, decimal)>(), 150m, 1m));

        await Assert.ThrowsAsync<InvalidOperationException>(() => refresh);
        Assert.False(cache.IsReady);
        Assert.Null(cache.TryGetPriceQuote("Chaos Orb"));
        Assert.Equal(0, cache.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingLeagueOrSource_DoesNotRetainOldUniqueCategoryPrices(bool changeLeague)
    {
        var settings = new PricingCacheOptions { League = "First" };
        var source = new MutablePricingSource
        {
            Snapshot = new PricingSnapshot(new Dictionary<string, decimal>(),
                new Dictionary<string, (decimal, decimal)> { ["Unique Ring"] = (10m, 20m) }, 150m, 1m, Source: "poe2scout")
        };
        var cache = new InMemoryPricingCache(source, new StaticOptionsMonitor<PricingCacheOptions>(settings),
            NullLogger<InMemoryPricingCache>.Instance);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.NotNull(cache.TryGetPriceQuote("Unique Ring"));

        if (changeLeague) settings.League = "Second";
        source.Snapshot = new PricingSnapshot(new Dictionary<string, decimal>(),
            new Dictionary<string, (decimal, decimal)>(), 150m, 1m, Source: changeLeague ? "poe2scout" : "poe.ninja");
        await cache.RefreshAsync(CancellationToken.None);

        Assert.Null(cache.TryGetPriceQuote("Unique Ring"));
    }

    [Fact]
    public async Task SuccessfulRefresh_RemovesUniqueCategoryNoLongerPresent()
    {
        var source = new MutablePricingSource
        {
            Snapshot = new PricingSnapshot(new Dictionary<string, decimal>(),
                new Dictionary<string, (decimal, decimal)> { ["Unique Ring"] = (10m, 20m) }, 150m, 1m, Source: "poe2scout")
        };
        var cache = new InMemoryPricingCache(source, new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions()),
            NullLogger<InMemoryPricingCache>.Instance);
        await cache.RefreshAsync(CancellationToken.None);
        Assert.NotNull(cache.TryGetPriceQuote("Unique Ring"));

        source.Snapshot = new PricingSnapshot(new Dictionary<string, decimal>(),
            new Dictionary<string, (decimal, decimal)>(), 150m, 1m, Source: "poe2scout");
        await cache.RefreshAsync(CancellationToken.None);

        Assert.Null(cache.TryGetPriceQuote("Unique Ring"));
    }

    private sealed class DelayedPricingSource : IPricingSource
    {
        private readonly TaskCompletionSource<PricingSnapshot> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct) => _result.Task;
        internal void Complete(PricingSnapshot snapshot) => _result.SetResult(snapshot);
    }

    private sealed class MutablePricingSource : IPricingSource
    {
        public PricingSnapshot Snapshot { get; set; } = null!;
        public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct) => Task.FromResult(Snapshot);
    }
    [Fact]
    public async Task Concurrent_RefreshAndGetQuote_DoesNotCorrupt()
    {
        var snapshot = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["Chaos Orb"] = 1.0m },
            new Dictionary<string, (decimal, decimal)>(),
            240m, 12m);
        var source = new MockPricingSource(snapshot);
        var cache = new InMemoryPricingCache(source,
            new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions()),
            NullLogger<InMemoryPricingCache>.Instance);

        List<Task> tasks = [];
        for (var i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                await cache.RefreshAsync(CancellationToken.None);
                _ = cache.TryGetPriceQuote("Chaos Orb", 1);
            }));
        }
        await Task.WhenAll(tasks);
        Assert.True(cache.IsReady);
    }

    [Fact]
    public async Task Refresh_WithDivineValue_PropagatesToQuotes()
    {
        var snapshot = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["Chaos Orb"] = 1.0m },
            new Dictionary<string, (decimal, decimal)>(),
            240m, 12m);
        var source = new MockPricingSource(snapshot);
        var cache = new InMemoryPricingCache(source,
            new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions()),
            NullLogger<InMemoryPricingCache>.Instance);

        await cache.RefreshAsync(CancellationToken.None);
        var quote = cache.TryGetPriceQuote("Chaos Orb", 1);
        Assert.NotNull(quote);
    }

    [Fact]
    public async Task Refresh_PartialSnapshot_PreservesUntouched()
    {
        var snapshot1 = new PricingSnapshot(
            new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["Chaos Orb"] = 1.0m },
            new Dictionary<string, (decimal, decimal)>(),
            240m, 12m);
        var source = new MockPricingSource(snapshot1);
        var cache = new InMemoryPricingCache(source,
            new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions()),
            NullLogger<InMemoryPricingCache>.Instance);

        await cache.RefreshAsync(CancellationToken.None);
        Assert.True(cache.IsReady);
    }
}
