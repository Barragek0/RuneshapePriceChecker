using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace RuneshapePriceChecker.App.Dashboard;

public sealed class LeagueListService
{
    private static ILogger? _leagueLogger;
    public static void SetLogger(ILogger logger) => _leagueLogger = logger;

    private static readonly string[] FallbackLeagues = ["Runes of Aldur", "Standard"];

    public static Task<IReadOnlyList<string>> FetchLeaguesAsync(CancellationToken ct = default) =>
        FetchLeaguesAsync(null, ct);

    internal static async Task<IReadOnlyList<string>> FetchLeaguesAsync(HttpMessageHandler? handler, CancellationToken ct = default)
        => (await FetchWithCurrentAsync(handler, ct, identifyCurrent: false).ConfigureAwait(false)).Leagues;

    internal static async Task<(IReadOnlyList<string> Leagues, string? Current)> FetchWithCurrentAsync(HttpMessageHandler? handler = null, CancellationToken ct = default, bool identifyCurrent = true)
    {
        try
        {
            using var http = handler is not null ? new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) } : new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RuneshapePriceChecker/1.0");

            var response = await http.GetAsync(
                "https://www.pathofexile.com/api/trade2/data/leagues",
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _leagueLogger?.LogWarning("HTTP {StatusCode} fetching leagues — using fallback.", (int)response.StatusCode);
                return (FallbackLeagues, null);
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);

            if (!json.TryGetProperty("result", out var result))
                return (FallbackLeagues, null);

            List<string> leagues = [];
            foreach (var league in result.EnumerateArray())
            {
                var id = league.GetProperty("id").GetString();
                if (!string.IsNullOrWhiteSpace(id) && !id.StartsWith("SSF", StringComparison.OrdinalIgnoreCase))
                    leagues.Add(id);
            }

            if (leagues.Count == 0) return (FallbackLeagues, null);
            string? candidate = leagues.FirstOrDefault(IsRegularChallengeLeague);
            if (!identifyCurrent || candidate is null) return (leagues, null);

            try
            {
                using var scoutResponse = await http.GetAsync("https://api.poe2scout.com/poe2/Leagues", ct).ConfigureAwait(false);
                if (!scoutResponse.IsSuccessStatusCode) return (leagues, null);
                var scout = await scoutResponse.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                if (scout.ValueKind == JsonValueKind.Object && scout.TryGetProperty("Items", out var items)) scout = items;
                if (scout.ValueKind != JsonValueKind.Array) return (leagues, null);
                var current = scout.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("IsCurrent", out var active) && active.ValueKind == JsonValueKind.True
                        && item.TryGetProperty("Value", out var value) && value.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetProperty("Value").GetString())
                    .Where(name => name is not null && IsRegularChallengeLeague(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return (leagues, current.Length == 1 && string.Equals(candidate, current[0], StringComparison.OrdinalIgnoreCase) ? candidate : null);
            }
            catch (Exception ex)
            {
                _leagueLogger?.LogWarning(ex, "Failed to verify the current league with POE2Scout.");
                return (leagues, null);
            }
        }
        catch (Exception ex)
        {
            _leagueLogger?.LogWarning(ex, "Failed to fetch leagues — using fallback.");
            return (FallbackLeagues, null);
        }
    }
    private static bool IsRegularChallengeLeague(string league)
        => !string.IsNullOrWhiteSpace(league)
            && !league.Equals("Standard", StringComparison.OrdinalIgnoreCase)
            && !league.Equals("Hardcore", StringComparison.OrdinalIgnoreCase)
            && !league.StartsWith("HC ", StringComparison.OrdinalIgnoreCase)
            && !league.StartsWith("Hardcore ", StringComparison.OrdinalIgnoreCase)
            && !league.StartsWith("SSF", StringComparison.OrdinalIgnoreCase)
            && !league.StartsWith("Ruthless", StringComparison.OrdinalIgnoreCase);

}
