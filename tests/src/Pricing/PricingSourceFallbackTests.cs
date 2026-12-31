using System.Net;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Pricing;
using Xunit;

namespace RuneshapePriceChecker.Tests.Pricing;

public sealed class PricingSourceFallbackTests
{
    [Fact]
    public async Task PricingFailureLogsTheRequestedLeague()
    {
        using var handler = new SourceHandler { ScoutFails = true };
        using var services = CreateServices(handler, "poe2scout");
        var logger = new CapturingLogger();
        var router = new PricingSourceRouter(services,
            services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<PricingCacheOptions>>(), logger);

        await router.FetchPricesAsync("Requested League", CancellationToken.None);

        Assert.Contains(logger.Messages, message => message.Contains("trying poe.ninja for league Requested League", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("completed for poe.ninja (league=Requested League)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("poe2scout", true, false, 22)]
    [InlineData("poe.ninja", false, true, 11)]
    public async Task FailedPreferredSource_UsesCompleteAlternate(string preferred, bool scoutFails, bool ninjaFails, decimal expectedPrice)
    {
        using var handler = new SourceHandler { ScoutFails = scoutFails, NinjaFails = ninjaFails };
        using var services = CreateServices(handler, preferred);
        var router = services.GetRequiredService<PricingSourceRouter>();

        var snapshot = await router.FetchPricesAsync("Standard", CancellationToken.None);

        Assert.Equal(expectedPrice, snapshot.ExactPrices["CHAOS ORB"]);
        Assert.Equal(3, preferred == "poe2scout" ? handler.ScoutCurrencyAttempts : handler.NinjaCurrencyAttempts);
        Assert.Equal(0, preferred == "poe2scout" ? handler.ScoutOtherCategoryAttempts : handler.NinjaOtherCategoryAttempts);
        Assert.False(snapshot.HasFetchFailures);
        Assert.Equal(preferred == "poe2scout" ? "poe.ninja" : "poe2scout", snapshot.Source);
    }

    [Fact]
    public async Task ScoutTimeouts_SwitchToNinjaAfterThreeAttempts()
    {
        using var handler = new SourceHandler { ScoutTimesOut = true };
        using var services = CreateServices(handler, "poe2scout");

        var snapshot = await services.GetRequiredService<PricingSourceRouter>().FetchPricesAsync("Standard", CancellationToken.None);

        Assert.Equal(22m, snapshot.ExactPrices["CHAOS ORB"]);
        Assert.Equal(3, handler.ScoutCurrencyAttempts);
        Assert.Equal(0, handler.ScoutOtherCategoryAttempts);
    }

    [Fact]
    public async Task CacheReportsActualSourceAndRevisionChangesWhenFallbackIsUsed()
    {
        using var handler = new SourceHandler();
        using var services = CreateServices(handler, "poe2scout");
        var cache = services.GetRequiredService<InMemoryPricingCache>();
        await cache.RefreshAsync(CancellationToken.None);
        var firstRevision = cache.Revision;
        Assert.Equal("poe2scout", cache.ActivePricingSource);
        Assert.Equal(11m, cache.TryGetPriceQuote("Chaos Orb")!.RepresentativeChaosValue);

        handler.ScoutFails = true;
        await cache.RefreshAsync(CancellationToken.None);

        Assert.True(cache.Revision > firstRevision);
        Assert.Equal("poe.ninja", cache.ActivePricingSource);
        Assert.Equal(22m, cache.TryGetPriceQuote("Chaos Orb")!.RepresentativeChaosValue);
    }

    [Fact]
    public async Task TransientParseFailure_RetriesBeforeUsingFallback()
    {
        using var handler = new SourceHandler { ScoutMalformedAttempts = 2 };
        using var services = CreateServices(handler, "poe2scout");

        var snapshot = await services.GetRequiredService<PricingSourceRouter>().FetchPricesAsync("Standard", CancellationToken.None);

        Assert.Equal(11m, snapshot.ExactPrices["Chaos Orb"]);
        Assert.Equal(3, handler.ScoutCurrencyAttempts);
        Assert.Equal(0, handler.NinjaCurrencyAttempts);
    }

    [Fact]
    public async Task BothSourcesFail_PreservesExistingCache()
    {
        using var handler = new SourceHandler();
        using var services = CreateServices(handler, "poe2scout");
        var cache = services.GetRequiredService<InMemoryPricingCache>();
        await cache.RefreshAsync(CancellationToken.None);
        var previous = cache.TryGetPriceQuote("Chaos Orb");
        var previousRevision = cache.Revision;
        var previousSource = cache.ActivePricingSource;

        handler.ScoutFails = true;
        handler.NinjaFails = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.RefreshAsync(CancellationToken.None));

        Assert.NotNull(previous);
        Assert.Equal(previous, cache.TryGetPriceQuote("Chaos Orb"));
        Assert.True(cache.IsReady);
        Assert.Equal(previousRevision, cache.Revision);
        Assert.Equal(previousSource, cache.ActivePricingSource);
    }

    [Fact]
    public async Task FailedLeagueChange_DoesNotExposePricesFromPreviousLeague()
    {
        using var handler = new SourceHandler();
        using var services = CreateServices(handler, "poe2scout");
        var cache = services.GetRequiredService<InMemoryPricingCache>();
        var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<PricingCacheOptions>>();
        await cache.RefreshAsync(CancellationToken.None);
        Assert.NotNull(cache.TryGetPriceQuote("Chaos Orb"));

        options.CurrentValue.League = "Another League";
        Assert.False(cache.IsReady);
        Assert.Null(cache.ActivePricingSource);
        Assert.Null(cache.TryGetPriceQuote("Chaos Orb"));
        handler.ScoutFails = true;
        handler.NinjaFails = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.RefreshAsync(CancellationToken.None));

        Assert.False(cache.IsReady);
        Assert.Null(cache.TryGetPriceQuote("Chaos Orb"));
    }

    private static ServiceProvider CreateServices(SourceHandler handler, string preferred)
    {
        var pricingOptions = new StaticOptionsMonitor<PricingCacheOptions>(new PricingCacheOptions { PricingSource = preferred, League = "Standard" });
        var appOptions = new StaticOptionsMonitor<AppOptions>(new AppOptions());
        var services = new ServiceCollection();
        services.AddSingleton(new Poe2ScoutClient(new HttpClient(handler, false), appOptions, NullLogger<Poe2ScoutClient>.Instance));
        services.AddSingleton(new PoeNinjaClient(new HttpClient(handler, false), pricingOptions, NullLogger<PoeNinjaClient>.Instance));
        services.AddSingleton(pricingOptions);
        services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<PricingCacheOptions>>(pricingOptions);
        services.AddSingleton<PricingSourceRouter>();
        services.AddSingleton(provider => new InMemoryPricingCache(provider.GetRequiredService<PricingSourceRouter>(), pricingOptions, NullLogger<InMemoryPricingCache>.Instance));
        return services.BuildServiceProvider();
    }

    private sealed class CapturingLogger : ILogger<PricingSourceRouter>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class SourceHandler : HttpMessageHandler
    {
        internal bool ScoutFails { get; set; }
        internal bool NinjaFails { get; set; }
        internal bool ScoutTimesOut { get; set; }
        internal int ScoutMalformedAttempts { get; set; }
        internal int ScoutCurrencyAttempts { get; private set; }
        internal int NinjaCurrencyAttempts { get; private set; }
        internal int ScoutOtherCategoryAttempts { get; private set; }
        internal int NinjaOtherCategoryAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            var scout = uri.Host.Contains("poe2scout", StringComparison.OrdinalIgnoreCase);
            var isCurrency = uri.Query.Contains(scout ? "Category=currency" : "type=Currency", StringComparison.OrdinalIgnoreCase);
            if (uri.AbsolutePath.EndsWith("/Leagues", StringComparison.OrdinalIgnoreCase))
                return Respond("{\"Items\":[{\"Value\":\"Standard\",\"ShortName\":\"standard\"}]}");
            if (isCurrency)
            {
                if (scout) ScoutCurrencyAttempts++; else NinjaCurrencyAttempts++;
                if (scout && ScoutTimesOut)
                    throw new TaskCanceledException("Simulated HttpClient timeout");
                if ((scout && ScoutFails) || (!scout && NinjaFails))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                if (scout && ScoutCurrencyAttempts <= ScoutMalformedAttempts)
                    return Respond("invalid JSON");
                return Respond(scout
                    ? "{\"Items\":[{\"Text\":\"Chaos Orb\",\"CurrentPrice\":11}]}"
                    : "{\"lines\":[{\"name\":\"Chaos Orb\",\"chaosValue\":22}]}");
            }
            if (scout) ScoutOtherCategoryAttempts++; else NinjaOtherCategoryAttempts++;
            return Respond(scout ? "{\"Items\":[]}" : "{\"lines\":[]}");
        }

        private static Task<HttpResponseMessage> Respond(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
