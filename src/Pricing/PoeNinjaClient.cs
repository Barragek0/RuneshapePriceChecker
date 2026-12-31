using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace RuneshapePriceChecker.Pricing;

public sealed class PoeNinjaClient(HttpClient httpClient, IOptionsMonitor<PricingCacheOptions> options, ILogger<PoeNinjaClient> logger) : IPricingSource
{
    private readonly IOptionsMonitor<PricingCacheOptions> _options = options;
    private static readonly Regex NonAlphaNumeric = new("[^A-Za-z0-9]+", RegexOptions.Compiled);
    private const string DivineOrbKey = "DIVINE ORB";
    private const string ExaltedOrbKey = "EXALTED ORB";
    private const string PoeNinjaBaseUrl = "https://poe.ninja";
    private const string ExchangeOverviewPath = "/poe2/api/economy/exchange/current/overview";
    private const string StashItemOverviewPath = "/poe2/api/economy/stash/current/item/overview";
    private static readonly string[] DefaultIncludedTypes =
    [
        "Currency",
        "Expedition",
        "UncutGems",
        "Runes",
        "Verisium",
        "UniqueWeapons",
        "UniqueArmours",
        "UniqueAccessories"
    ];

    public async Task<PricingSnapshot> FetchPricesAsync(string league, CancellationToken cancellationToken)
    {
        logger.LogDebug("PoeNinja: fetching prices (source={Source}, league={League}).", _options.CurrentValue.PricingSource, league);
        var exactPrices = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var uniqueCategoryRanges = new Dictionary<string, (decimal MinChaos, decimal MaxChaos)>(StringComparer.OrdinalIgnoreCase);
        decimal currencyMinChaos = 0m;
        decimal currencyMaxChaos = 0m;

        var encodedLeague = Uri.EscapeDataString(league);

        var baseUri = new Uri(PoeNinjaBaseUrl, UriKind.Absolute);

        foreach (var type in DefaultIncludedTypes)
        {
            var endpoint = GetEndpointForType(type);
            var encodedType = Uri.EscapeDataString(type);
            var requestPath = $"/{endpoint}?league={encodedLeague}&type={encodedType}";
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);

                try
                {
                    var requestUri = new Uri(baseUri, requestPath);

                    using var response = await httpClient.GetAsync(requestUri, cancellationToken).ConfigureAwait(false);
                    _ = response.EnsureSuccessStatusCode();

                    await using var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var document = await JsonDocument.ParseAsync(contentStream, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var primaryToChaosMultiplier = ResolvePrimaryToChaosMultiplier(document.RootElement);

                    var parsedCount = 0;
                    if (!document.RootElement.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
                    {
                        logger.LogWarning("Poe.ninja returned no 'lines' array for type {Type}.", type);
                        if (attempt == 2) return FailedSnapshot();
                        continue;
                    }

                    foreach (var line in lines.EnumerateArray())
                    {
                        if (!TryExtractPrice(line, primaryToChaosMultiplier, out var chaosPrice))
                        {
                            continue;
                        }

                        var keys = ExtractCandidateKeys(line);
                        var addedAny = false;
                        foreach (var key in keys)
                        {
                            var normalized = InMemoryPricingCache.Normalize(key);
                            if (string.IsNullOrWhiteSpace(normalized))
                            {
                                continue;
                            }

                            exactPrices[normalized] = chaosPrice;
                            addedAny = true;
                        }

                        if (type.StartsWith("Unique", StringComparison.OrdinalIgnoreCase) &&
                            TryGetString(line, "category", out var category))
                        {
                            var categoryKey = InMemoryPricingCache.Normalize($"Unique {category}");
                            if (!string.IsNullOrWhiteSpace(categoryKey))
                            {
                                if (uniqueCategoryRanges.TryGetValue(categoryKey, out var existingRange))
                                {
                                    uniqueCategoryRanges[categoryKey] =
                                        (Math.Min(existingRange.MinChaos, chaosPrice), Math.Max(existingRange.MaxChaos, chaosPrice));
                                }
                                else
                                {
                                    uniqueCategoryRanges[categoryKey] = (chaosPrice, chaosPrice);
                                }
                            }
                        }

                        if (addedAny)
                        {
                            parsedCount++;
                        }

                        if (type.Equals("Currency", StringComparison.OrdinalIgnoreCase) && chaosPrice > 0m)
                        {
                            if (currencyMinChaos == 0m || chaosPrice < currencyMinChaos)
                                currencyMinChaos = chaosPrice;
                            if (chaosPrice > currencyMaxChaos)
                                currencyMaxChaos = chaosPrice;
                        }
                    }

                    logger.LogInformation("Poe.ninja: fetched {Count} prices for type {Type}.", parsedCount, type);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning("PoeNinja: HTTP {Status} fetching {Type} (league={League}), attempt {Attempt}/3", (int?)ex.StatusCode, type, league, attempt + 1);
                    if (attempt == 2) return FailedSnapshot();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "PoeNinja: failed to parse {Type}, attempt {Attempt}/3", type, attempt + 1);
                    if (attempt == 2) return FailedSnapshot();
                }
            }
        }

        var divineOrbChaosValue = exactPrices.TryGetValue(DivineOrbKey, out var divineValue) && divineValue > 0m
            ? divineValue
            : 150m;

        var exaltedOrbChaosValue = exactPrices.TryGetValue(ExaltedOrbKey, out var exaltedValue) && exaltedValue > 0m
            ? exaltedValue
            : 0m;

        return new PricingSnapshot(exactPrices, uniqueCategoryRanges, divineOrbChaosValue, exaltedOrbChaosValue, currencyMinChaos, currencyMaxChaos);

        PricingSnapshot FailedSnapshot()
        {
            return new(exactPrices, uniqueCategoryRanges, 0m, 0m, currencyMinChaos, currencyMaxChaos, HasFetchFailures: true);
        }
    }


    private static string GetEndpointForType(string type)
    {
        if (type.StartsWith("Unique", StringComparison.OrdinalIgnoreCase))
            return StashItemOverviewPath.TrimStart('/');
        return ExchangeOverviewPath.TrimStart('/');
    }

    private static bool TryExtractPrice(JsonElement line, decimal primaryToChaosMultiplier, out decimal chaosPrice)
    {
        chaosPrice = 0m;

        if (line.TryGetProperty("chaosValue", out var chaosValueElement) &&
            TryReadDecimal(chaosValueElement, out chaosPrice) &&
            chaosPrice > 0)
        {
            return true;
        }

        if (line.TryGetProperty("chaosEquivalent", out var chaosEquivalentElement) &&
            TryReadDecimal(chaosEquivalentElement, out chaosPrice) &&
            chaosPrice > 0)
        {
            return true;
        }

        if (line.TryGetProperty("primaryValue", out var primaryValueElement) &&
            TryReadDecimal(primaryValueElement, out var primaryValue) &&
            primaryValue > 0)
        {
            chaosPrice = primaryValue * Math.Max(0.0001m, primaryToChaosMultiplier);
            return chaosPrice > 0;
        }

        return false;
    }

    private static decimal ResolvePrimaryToChaosMultiplier(JsonElement root)
    {
        if (!root.TryGetProperty("core", out var core) || core.ValueKind != JsonValueKind.Object)
        {
            return 1m;
        }

        if (core.TryGetProperty("primary", out var primaryElement) &&
            primaryElement.ValueKind == JsonValueKind.String &&
            string.Equals(primaryElement.GetString(), "chaos", StringComparison.OrdinalIgnoreCase))
        {
            return 1m;
        }

        if (core.TryGetProperty("rates", out var rates) &&
            rates.ValueKind == JsonValueKind.Object &&
            rates.TryGetProperty("chaos", out var chaosRateElement) &&
            TryReadDecimal(chaosRateElement, out var chaosRate) &&
            chaosRate > 0)
        {
            return chaosRate;
        }

        return 1m;
    }

    private static IEnumerable<string> ExtractCandidateKeys(JsonElement line)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (TryGetString(line, "name", out var name))
        {
            yield return name;
            _ = seen.Add(name);
        }

        if (TryGetString(line, "currencyTypeName", out var currencyTypeName) && seen.Add(currencyTypeName))
        {
            yield return currencyTypeName;
        }

        if (TryGetString(line, "baseType", out var baseType) && seen.Add(baseType))
        {
            yield return baseType;
        }

        if (TryGetString(line, "id", out var id))
        {
            if (seen.Add(id))
            {
                yield return id;
            }

            var expanded = ExpandSlug(id);
            if (!string.IsNullOrWhiteSpace(expanded) && seen.Add(expanded))
            {
                yield return expanded;
            }

            foreach (var alias in ItemNameParser.ExpandIdAliases(id))
            {
                if (!string.IsNullOrWhiteSpace(alias) && seen.Add(alias))
                {
                    yield return alias;
                }
            }
        }
    }

    private static bool TryGetString(JsonElement line, string propertyName, out string value)
    {
        value = string.Empty;
        if (!line.TryGetProperty(propertyName, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var text = element.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    private static string ExpandSlug(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return string.Empty;
        }

        var cleaned = NonAlphaNumeric.Replace(id, " ").Trim();
        return cleaned;
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var text = element.GetString();
            if (!string.IsNullOrWhiteSpace(text) &&
                decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
        }

        value = 0m;
        return false;
    }

    Task<IReadOnlyList<string>> IPricingSource.FetchLeaguesAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<IReadOnlyList<string>>([]);
    }


}
