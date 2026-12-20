using RuneshapePriceChecker.OCR;
using Xunit;

namespace RuneshapePriceChecker.Tests.OCR;

public class NativeMethodsTests
{
    [Theory]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(700)]
    [InlineData(1024)]
    public void GetWindowTitle_HandlesLongUnicodeTitles(int titleLength)
    {
        StaTestHelper.RunOnStaThread(() =>
        {
            var title = new string('\u00e9', titleLength);
            using var window = new System.Windows.Forms.Form { Text = title };
            var actual = NativeMethods.GetWindowTitle(window.Handle);

            Assert.Equal(title[..Math.Min(titleLength, 1023)], actual);
        });
    }

    [Fact]
    public void GetWindowTitle_ZeroHandle_ReturnsEmpty() =>
        Assert.Equal(string.Empty, NativeMethods.GetWindowTitle(IntPtr.Zero));
}