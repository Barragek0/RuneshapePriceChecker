using System.Drawing;
using RuneshapePriceChecker.Configuration;
using RuneshapePriceChecker.OCR;
using Xunit;

namespace RuneshapePriceChecker.Tests.OCR;

public sealed class PanelLayoutSelectorTests
{
    private readonly PanelLayoutSelector _selector = new(new StaticOptionsMonitor<OcrOptions>(new()));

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
