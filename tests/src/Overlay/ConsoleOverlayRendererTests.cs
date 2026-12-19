using RuneshapePriceChecker.Contracts;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Overlay;
using Xunit;

namespace RuneshapePriceChecker.Tests.Overlay;

public class ConsoleOverlayRendererTests
{
    [Fact]
    public void ConsoleOverlayRenderer_ImplementsIOverlayRenderer()
    {
        var type = typeof(PricingOverlayRenderer);
        Assert.True(typeof(IOverlayRenderer).IsAssignableFrom(type));
    }

    [Fact]
    public void ContentHash_ChangesWhenTradeVolumeChangesAtSamePrice()
    {
        var snapshot = new LeagueWindowSnapshot(["Chaos Orb"], DateTimeOffset.UtcNow, [10]);
        var normal = new Dictionary<string, PriceQuote?> { ["Chaos Orb"] = new("1ex", 1m, false) };
        var lowVolume = new Dictionary<string, PriceQuote?>
        {
            ["Chaos Orb"] = new("1ex", 1m, false) { VolumeLevel = VolumeLevel.VeryLow }
        };

        Assert.NotEqual(PricingOverlayRenderer.BuildContentHash(snapshot, normal),
            PricingOverlayRenderer.BuildContentHash(snapshot, lowVolume));
    }

    [Fact]
    public void ContentHash_ChangesForPriceRangeAndRepresentativeValueChanges()
    {
        var snapshot = new LeagueWindowSnapshot(["Chaos Orb"], DateTimeOffset.UtcNow, [10]);
        var baseline = new Dictionary<string, PriceQuote?> { ["Chaos Orb"] = new("1ex", 1m, false) };
        var changedLabel = new Dictionary<string, PriceQuote?> { ["Chaos Orb"] = new("2ex", 1m, false) };
        var changedValue = new Dictionary<string, PriceQuote?> { ["Chaos Orb"] = new("1ex", 2m, false) };
        var changedRange = new Dictionary<string, PriceQuote?> { ["Chaos Orb"] = new("1ex", 1m, true) };

        var original = PricingOverlayRenderer.BuildContentHash(snapshot, baseline);
        Assert.NotEqual(original, PricingOverlayRenderer.BuildContentHash(snapshot, changedLabel));
        Assert.NotEqual(original, PricingOverlayRenderer.BuildContentHash(snapshot, changedValue));
        Assert.NotEqual(original, PricingOverlayRenderer.BuildContentHash(snapshot, changedRange));
        Assert.Equal(original, PricingOverlayRenderer.BuildContentHash(snapshot, baseline));
    }

    public static TheoryData<int, float> ResolutionHeightData =>
        new()
        {
            // 1080p baseline
            { 1080, 1.00f },
            // 4k UHD
            { 2160, 2.00f },
            // 1440p QHD
            { 1440, 1.33f },
            // 1200p
            { 1200, 1.11f },
            // 900p
            { 900, 0.83f },
            // 768p
            { 768, 0.71f },
            // Very small window — clamped to 0.5
            { 200, 0.50f },
        };

    [Theory]
    [MemberData(nameof(ResolutionHeightData))]
    public void ComputeOverlayScale_ScalesByWindowHeight(int clientHeight, float expectedScale)
    {
        var resolver = new FakeResolutionProvider(clientHeight);

        var scale = PricingOverlayRenderer.ComputeOverlayScale(resolver, null);

        Assert.Equal(expectedScale, scale, precision: 2);
    }

    [Fact]
    public void ComputeOverlayScale_Returns1_WhenNoWindowContext()
    {
        var resolver = new FakeResolutionProvider(null);

        var scale = PricingOverlayRenderer.ComputeOverlayScale(resolver, null);

        Assert.Equal(1f, scale);
    }

    [Theory]
    [InlineData(2.0f, 2.0f)]
    [InlineData(0.5f, 0.5f)]
    [InlineData(0.1f, 0.25f)] // Clamped to min
    [InlineData(5.0f, 4.0f)]  // Clamped to max
    [InlineData(1.0f, 1.0f)]
    public void ComputeOverlayScale_RespectsManualOverride(float overrideValue, float expectedScale)
    {
        var resolver = new FakeResolutionProvider(1080);

        var scale = PricingOverlayRenderer.ComputeOverlayScale(resolver, overrideValue);

        Assert.Equal(expectedScale, scale, precision: 2);
    }

    private sealed class FakeResolutionProvider(int? clientHeight) : IPoe2WindowResolutionProvider
    {
        private readonly int? _clientHeight = clientHeight;

        public OcrCaptureRegion? CurrentCaptureRegion => null;
        public OcrResolutionProfile? CurrentResolutionProfile => null;
        public string? CurrentResolutionKey => null;
        public WindowCaptureContext? CurrentWindowCaptureContext =>
            _clientHeight.HasValue
                ? new WindowCaptureContext(IntPtr.Zero, 0, 0, 1920, _clientHeight.Value)
                : null;
        public bool IsPoe2WindowForeground => false;
    }

}
