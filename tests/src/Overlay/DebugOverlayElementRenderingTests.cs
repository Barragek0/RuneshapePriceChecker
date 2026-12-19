using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Extensions.Configuration;
using RuneshapePriceChecker.OCR;
using RuneshapePriceChecker.Overlay;
using Xunit;

namespace RuneshapePriceChecker.Tests.Overlay;

public sealed class DebugOverlayElementRenderingTests
{
    [Fact]
    public void SavedSettingsBindToIndividualOverlayElements()
    {
        var values = new Dictionary<string, string?>
        {
            ["DebugOverlayElements:CaptureFrame"] = "false",
            ["DebugOverlayElements:OcrText"] = "false"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var options = configuration.Get<OcrOptions>()!;

        Assert.False(options.DebugOverlayElements.CaptureFrame);
        Assert.False(options.DebugOverlayElements.OcrText);
        Assert.True(options.DebugOverlayElements.TranslatedText);
        Assert.True(options.DebugOverlayElements.BannerOutline);
    }

    [Theory]
    [InlineData(nameof(DebugOverlayElements.CaptureFrame))]
    [InlineData(nameof(DebugOverlayElements.CropBounds))]
    [InlineData(nameof(DebugOverlayElements.DetectedRows))]
    [InlineData(nameof(DebugOverlayElements.RejectedRows))]
    [InlineData(nameof(DebugOverlayElements.TextBoundary))]
    [InlineData(nameof(DebugOverlayElements.CaptureStatus))]
    [InlineData(nameof(DebugOverlayElements.OcrText))]
    [InlineData(nameof(DebugOverlayElements.TranslatedText))]
    public void DisablingElementChangesItsRenderedOutput(string element)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var type = typeof(DebugOverlayService).GetNestedType("BoundsOverlayForm", BindingFlags.NonPublic)!;
                using var form = (Form)Activator.CreateInstance(type, nonPublic: true)!;
                form.Size = new Size(750, 200);
                SetField(form, "_frame", new Rectangle(0, 0, 200, 160));
                SetField(form, "_showDebugOverlay", true);
                SetField(form, "_cropBounds", new Rectangle(10, 10, 80, 50));
                SetField(form, "_retryRegions", new[] { new Rectangle(15, 50, 120, 20) });
                SetField(form, "_rejectedRegions", new[] { new Rectangle(15, 90, 100, 20) });
                SetField(form, "_debugLines", new[] { "Detected text" });
                SetField(form, "_debugTranslatedLines", new[] { "Translated text" });
                SetField(form, "_debugRowY", new[] { 50 });
                SetField(form, "_statusLine", "Desktop capture");
                var elements = new DebugOverlayElements();
                SetField(form, "_elements", elements);
                var before = Render(form);
                typeof(DebugOverlayElements).GetProperty(element)!.SetValue(elements, false);
                var after = Render(form);
                Assert.False(before.SequenceEqual(after), $"Disabling {element} did not change the rendered overlay.");
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException("Overlay rendering test failed.", error);
    }

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static byte[] Render(Form form)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        using var graphics = Graphics.FromImage(bitmap);
        using var args = new PaintEventArgs(graphics, new Rectangle(Point.Empty, bitmap.Size));
        form.GetType().GetMethod("OnPaint", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, [args]);
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }
}
