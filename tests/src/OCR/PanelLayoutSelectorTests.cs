using System.Drawing;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.OCR;
using Xunit;

namespace RuneshapePriceChecker.Tests.OCR;

public sealed class PanelLayoutSelectorTests
{
    private readonly PanelLayoutSelector _selector = new(new StaticOptionsMonitor<OcrOptions>(new()));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingCaptureDoesNotBlockOtherLayout(bool controller)
    {
        using var panel = Anchor(190, 100);
        using var dark = Anchor(30, 0);
        for (int i = 0; i < 3; i++)
            _selector.Update(controller ? null : panel, controller ? panel : null);

        Assert.True(_selector.Update(controller ? null : panel, controller ? panel : null));
        Assert.Equal(controller, _selector.ControllerActive);
        Assert.False(_selector.Update(controller ? dark : null, controller ? null : dark));
        Assert.False(_selector.Update(null, null));
    }

    [Fact]
    public void ResizePreservesControllerWhenKeyboardNoLongerFits()
    {
        var settings = new WindowOptions
        {
            InitialSetupComplete = true,
            CustomOffsetX = 600, CustomOffsetY = 10, CustomWidth = 500, CustomHeight = 600,
            ControllerFrame = new() { OffsetX = 20, OffsetY = 30, Width = 400, Height = 500 }
        };
        var service = new Poe2WindowResolutionService(new StaticOptionsMonitor<WindowOptions>(settings),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Poe2WindowResolutionService>.Instance);
        using (service)
        {
            var client = new WindowCaptureContext(IntPtr.Zero, 10, 20, 1200, 800);
            service.RefreshRegions(client);
            Assert.NotNull(service.PrimaryRegion);
            service.RefreshRegions(client with { ClientWidth = 800 });
            Assert.Null(service.PrimaryRegion);
            Assert.Equal(new OcrCaptureRegion(30, 50, 400, 500), service.ControllerRegion);
            Assert.Equal(service.ControllerRegion, service.CurrentCaptureRegion);
            Assert.True(service.ControllerActive);
            service.RefreshRegions(client with { ClientWidth = 300 });
            Assert.Null(service.CurrentCaptureRegion);
            service.RefreshRegions(client);
            Assert.NotNull(service.PrimaryRegion);
            Assert.NotNull(service.ControllerRegion);
        }
    }

    private static Bitmap Anchor(int brightness, int blackPixels)
    {
        var bitmap = new Bitmap(100, 100);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(brightness, brightness, brightness));
        graphics.FillRectangle(Brushes.Black, 0, 0, 10, blackPixels / 10);
        return bitmap;
    }

    [Fact]
    public void FollowsBothDirectionsAndClosesWithoutLosingLastLayout()
    {
        using var dark = Anchor(35, 100);
        using var keyboard = Anchor(203, 110);
        using var pad = Anchor(149, 70);
        Assert.False(_selector.Update(keyboard, dark));
        Assert.False(_selector.Update(keyboard, dark));
        Assert.True(_selector.Update(keyboard, dark));
        Assert.False(_selector.ControllerActive);
        for (int i = 0; i < 3; i++) Assert.True(_selector.Update(dark, pad));
        Assert.True(_selector.ControllerActive);
        for (int i = 0; i < 3; i++) _selector.Update(dark, dark);
        Assert.False(_selector.Update(dark, dark));
        Assert.True(_selector.ControllerActive);
        for (int i = 0; i < 3; i++) _selector.Update(keyboard, dark);
        Assert.False(_selector.ControllerActive);
    }

    [Fact]
    public void AlternatingPartialDetectionsCannotOpenEitherFrame()
    {
        using var dark = Anchor(35, 100);
        using var panel = Anchor(200, 100);
        using var blank = Anchor(200, 0);
        for (int i = 0; i < 6; i++)
        {
            Assert.False(_selector.Update(panel, dark));
            Assert.False(_selector.Update(blank, panel));
        }
    }

    [Fact]
    public void SimultaneousOpenStartsOnTheBrighterFrame()
    {
        using var dim = Anchor(140, 80);
        using var bright = Anchor(190, 100);
        for (int i = 0; i < 3; i++) _selector.Update(dim, bright);
        Assert.True(_selector.ControllerActive);
    }

    [Fact]
    public void OverlapRequiresSustainedAdvantageToMove()
    {
        using var dim = Anchor(148, 100);
        using var close = Anchor(154, 100);
        using var bright = Anchor(200, 100);
        using var dark = Anchor(30, 0);
        for (int i = 0; i < 3; i++) _selector.Update(dark, dim);
        for (int i = 0; i < 6; i++) _selector.Update(close, dim);
        Assert.True(_selector.ControllerActive);
        _selector.Update(bright, dim);
        _selector.Update(bright, dim);
        Assert.True(_selector.ControllerActive);
        _selector.Update(bright, dim);
        Assert.False(_selector.ControllerActive);
    }

    [Fact]
    public void ControllerFrameIsOptionalAndRelativeToGameClient()
    {
        var client = new WindowCaptureContext(IntPtr.Zero, -3440, 20, 3440, 1440);
        var frame = new ControllerFrameOptions { OffsetX = 438, OffsetY = 209, Width = 770, Height = 981 };
        Assert.Null(Poe2WindowResolutionService.ResolveControllerFrame(null, client));
        Assert.Equal(new OcrCaptureRegion(-3002, 229, 770, 981),
            Poe2WindowResolutionService.ResolveControllerFrame(frame, client));
        frame.Width = int.MaxValue;
        Assert.Null(Poe2WindowResolutionService.ResolveControllerFrame(frame, client));
        frame.Width = 0;
        Assert.Null(Poe2WindowResolutionService.ResolveControllerFrame(frame, client));
    }
}
