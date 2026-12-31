using System.IO;
using System.Text.Json;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Startup;
using Xunit;

namespace RuneshapePriceChecker.Tests.Startup;

public sealed class CrashReportingContextServiceTests
{
    [Fact]
    public async Task ContextIsRefreshedDuringLongRunningSessions()
    {
        using var reporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
            true, string.Empty, "test", "test", string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, string.Empty));
        var ocr = new OcrOptions();
        var pricing = new PricingCacheOptions { League = "Test League" };
        using var service = new CrashReportingContextService(reporter,
            new StaticOptionsMonitor<AppOptions>(new AppOptions()),
            new StaticOptionsMonitor<OcrOptions>(ocr),
            new StaticOptionsMonitor<PricingCacheOptions>(pricing));

        await service.StartAsync(CancellationToken.None);
        ocr.ScanIntervalMs = 321;
        service.RefreshForCrash();
        using var initial = JsonDocument.Parse(File.ReadAllText(SentryPaths.ContextPath));
        Assert.Equal(321, initial.RootElement.GetProperty("ocrScanIntervalMilliseconds").GetInt32());
        Assert.Equal("Test League", initial.RootElement.GetProperty("league").GetString());
        var initialTime = initial.RootElement.GetProperty("generatedAtUtc").GetDateTimeOffset();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(40);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(1000);
            using var current = JsonDocument.Parse(File.ReadAllText(SentryPaths.ContextPath));
            if (current.RootElement.GetProperty("generatedAtUtc").GetDateTimeOffset() > initialTime)
                return;
        }

        Assert.Fail("The crash context was not refreshed during the session.");
    }
}
