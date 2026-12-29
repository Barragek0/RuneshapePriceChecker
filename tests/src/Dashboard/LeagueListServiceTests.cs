using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using RuneshapePriceChecker.App.Dashboard;
using Xunit;

namespace RuneshapePriceChecker.Tests.Dashboard;

public class LeagueListServiceTests
{
    private static TestHandler SuccessHandler()
    {
        var json = JsonSerializer.Serialize(new
        {
            result = new[]
            {
                new { id = "Standard" },
                new { id = "Hardcore" },
                new { id = "SSF Standard" },
                new { id = "  " },
                new { id = (string)null! }
            }
        });
        return new TestHandler(json, HttpStatusCode.OK);
    }

    private static TestHandler EmptyResultHandler()
    {
        var json = JsonSerializer.Serialize(new { result = Array.Empty<object>() });
        return new(json, HttpStatusCode.OK);
    }

    private static TestHandler ErrorHandler()
    {
        return new("{}", HttpStatusCode.InternalServerError);
    }

    private static TestHandler MissingResultHandler()
    {
        var json = JsonSerializer.Serialize(new { other = "data" });
        return new(json, HttpStatusCode.OK);
    }

    [Fact]
    public async Task FetchLeagues_Success_ReturnsFilteredLeagues()
    {
        using var handler = SuccessHandler();
        var leagues = await LeagueListService.FetchLeaguesAsync(handler, CancellationToken.None);
        Assert.Equal(2, leagues.Count);
        Assert.Contains("Standard", leagues);
        Assert.Contains("Hardcore", leagues);
        Assert.DoesNotContain("SSF Standard", leagues); // SSF filtered
    }

    [Fact]
    public async Task FetchLeagues_EmptyResult_ReturnsFallback()
    {
        using var handler = EmptyResultHandler();
        var leagues = await LeagueListService.FetchLeaguesAsync(handler, CancellationToken.None);
        Assert.Equal(2, leagues.Count);
        Assert.Contains("Standard", leagues);
    }

    [Fact]
    public async Task FetchLeagues_HttpError_ReturnsFallback()
    {
        using var handler = ErrorHandler();
        var leagues = await LeagueListService.FetchLeaguesAsync(handler, CancellationToken.None);
        Assert.Equal(2, leagues.Count);
    }

    [Fact]
    public async Task FetchLeagues_MissingResult_ReturnsFallback()
    {
        using var handler = MissingResultHandler();
        var leagues = await LeagueListService.FetchLeaguesAsync(handler, CancellationToken.None);
        Assert.Equal(2, leagues.Count);
    }

    [Fact]
    public async Task FetchLeagues_EmptyStringId_Filtered()
    {
        var json = JsonSerializer.Serialize(new
        {
            result = new[]
            {
                new { id = "Standard" },
                new { id = "" }
            }
        });
        using var handler = new TestHandler(json, HttpStatusCode.OK);
        var leagues = await LeagueListService.FetchLeaguesAsync(handler, CancellationToken.None);
        _ = Assert.Single(leagues);
        Assert.Equal("Standard", leagues[0]);
    }

    [Fact]
    public async Task CurrentLeague_MustMatchBothTradeListAndScoutCurrentFlag()
    {
        using var handler = new TestHandler("""
            {"result":[{"id":"HC New League"},{"id":"New League"},{"id":"HC Old League"},{"id":"Old League"},{"id":"Standard"},{"id":"Hardcore"}]}
            """, HttpStatusCode.OK, """
            [{"Value":"Old League","IsCurrent":false},{"Value":"New League","IsCurrent":true},{"Value":"HC New League","IsCurrent":true}]
            """);
        var (leagues, current) = await LeagueListService.FetchWithCurrentAsync(handler);
        Assert.Equal("New League", current);
        Assert.Contains("HC New League", leagues);
    }

    [Theory]
    [InlineData("{\"result\":[{\"id\":\"Standard\"},{\"id\":\"Hardcore\"}]}")]
    [InlineData("{\"result\":[{\"id\":\"Unverified League\"},{\"id\":\"Standard\"}]}")]
    [InlineData("{\"result\":[]}")]
    public async Task CurrentLeague_RejectsPermanentOrIncompleteLists(string json)
    {
        using var handler = new TestHandler(json, HttpStatusCode.OK);
        var (_, current) = await LeagueListService.FetchWithCurrentAsync(handler);
        Assert.Null(current);
    }

    [Fact]
    public async Task CurrentLeague_NetworkFailureDoesNotUseTheFallback()
    {
        using var handler = ErrorHandler();
        var (leagues, current) = await LeagueListService.FetchWithCurrentAsync(handler);
        Assert.Contains("Runes of Aldur", leagues);
        Assert.Null(current);
    }

    [Fact]
    public async Task ConsecutiveFutureLeagueResponsesSwitchOnlyOnceEach()
    {
        string path = Path.Combine(Path.GetTempPath(), $"league-cycle-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"HC Earlier League\"}}");
            string selected = "HC Earlier League";
            foreach (string name in new[] { "Future League One", "Future League Two", "Future League Three" })
            {
                string trade = JsonSerializer.Serialize(new { result = new[] { new { id = name }, new { id = "HC " + name }, new { id = "Standard" } } });
                string scout = JsonSerializer.Serialize(new[] { new { Value = name, IsCurrent = true }, new { Value = "HC " + name, IsCurrent = true } });
                using var handler = new TestHandler(trade, HttpStatusCode.OK, scout);
                var (_, current) = await LeagueListService.FetchWithCurrentAsync(handler);
                var vm = new DashboardViewModel(path);
                vm.LoadSettings();
                Assert.Equal((selected, name), vm.ApplyNewLeague(current, selected));
                vm.CurrentLeague = "Standard";
                Assert.Null(vm.SaveSettings());
                var reopened = new DashboardViewModel(path);
                reopened.LoadSettings();
                Assert.Null(reopened.ApplyNewLeague(current, "Standard"));
                Assert.Equal("Standard", reopened.CurrentLeague);
                selected = "Standard";
            }
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("[{\"Value\":\"Old League\",\"IsCurrent\":true}]")]
    [InlineData("[{\"Value\":\"New League\",\"IsCurrent\":false}]")]
    [InlineData("[{\"Value\":\"New League\",\"IsCurrent\":true},{\"Value\":\"Event League\",\"IsCurrent\":true}]")]
    [InlineData("{}")]
    public async Task CurrentLeague_RequiresUnambiguousAgreement(string scout)
    {
        using var handler = new TestHandler("{\"result\":[{\"id\":\"New League\"},{\"id\":\"Old League\"}]}", HttpStatusCode.OK, scout);
        var (leagues, current) = await LeagueListService.FetchWithCurrentAsync(handler);
        Assert.Contains("New League", leagues);
        Assert.Null(current);
    }

    [Fact]
    public async Task CurrentLeague_DoesNotRequireAHardcoreVariant()
    {
        using var handler = new TestHandler("{\"result\":[{\"id\":\"New League\"},{\"id\":\"Standard\"}]}", HttpStatusCode.OK,
            "[{\"Value\":\"New League\",\"IsCurrent\":true}]");
        var (_, current) = await LeagueListService.FetchWithCurrentAsync(handler);
        Assert.Equal("New League", current);
    }

    private sealed class TestHandler(string json, HttpStatusCode statusCode, string scoutJson = "[]") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(request.RequestUri?.Host == "api.poe2scout.com" ? scoutJson : json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
