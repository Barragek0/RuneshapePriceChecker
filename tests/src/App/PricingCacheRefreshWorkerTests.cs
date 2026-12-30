using RuneshapePriceChecker.App;
using RuneshapePriceChecker.App.Dashboard;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Pricing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace RuneshapePriceChecker.Tests.App;

public class PricingCacheRefreshWorkerTests
{
    [Fact]
    public async Task LeagueChange_CancelsInFlightFetchAndImmediatelyRefreshesNewLeague()
    {
        var options = new MutableOptions(new PricingCacheOptions { League = "Old" });
        var source = new BlockingSource();
        var cache = new InMemoryPricingCache(source, options, NullLogger<InMemoryPricingCache>.Instance);
        using var sink = new DashboardLogSink();
        using var dashboard = new DashboardService(sink);
        using var worker = new PricingCacheRefreshWorker(cache, options,
            new StaticOptionsMonitor<OcrOptions>(new OcrOptions { Language = "eng" }),
            NullLogger<PricingCacheRefreshWorker>.Instance, dashboard);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.Equal("Old", await source.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            options.Update(new PricingCacheOptions { League = "New" });
            Assert.Equal("New", await source.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(source.FirstCancelled.Task.IsCompletedSuccessfully);
            await source.SecondFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(SpinWait.SpinUntil(() => cache.IsReady, TimeSpan.FromSeconds(5)));
            Assert.NotNull(cache.TryGetPriceQuote("Chaos Orb"));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private sealed class MutableOptions(PricingCacheOptions initial) : IOptionsMonitor<PricingCacheOptions>
    {
        private Action<PricingCacheOptions, string?>? _listener;
        public PricingCacheOptions CurrentValue { get; private set; } = initial;
        public PricingCacheOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PricingCacheOptions, string?> listener) { _listener = listener; return null; }
        public void Update(PricingCacheOptions value) { CurrentValue = value; _listener?.Invoke(value, null); }
    }

    private sealed class BlockingSource : IPricingSource
    {
        public TaskCompletionSource<string> FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
        public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken ct)
        {
            if (league == "Old")
            {
                FirstStarted.SetResult(league);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { FirstCancelled.SetResult(); throw; }
            }
            SecondStarted.SetResult(league);
            SecondFinished.SetResult();
            return new PricingSnapshot(new Dictionary<string, decimal> { ["Chaos Orb"] = 1m },
                new Dictionary<string, (decimal, decimal)>(), 150m, 1m);
        }
    }

    [Fact]
    public void PricingCacheRefreshWorker_IsBackgroundService()
    {
        var type = typeof(PricingCacheRefreshWorker);
        Assert.NotNull(type);
        Assert.True(typeof(Microsoft.Extensions.Hosting.BackgroundService).IsAssignableFrom(type));
    }
}
