using RuneshapePriceChecker.Configuration;
using Xunit;

namespace RuneshapePriceChecker.Tests.Configuration;

public class Poe2ConfigFileHdrTests
{
    [Theory]
    [InlineData("[DISPLAY]\nhdr=true", true)]
    [InlineData("[DISPLAY]\n HDR = TrUe \n", true)]
    [InlineData("[DISPLAY]\nhdr=false", false)]
    [InlineData("[DISPLAY]\nfullscreen=true", false)]
    [InlineData("[DISPLAY]\nhdr=unknown", false)]
    [InlineData("[DISPLAY]\notherhdr=true", false)]
    public void ParseHdr_RecognizesTheExactSetting(string text, bool expected)
        => Assert.Equal(expected, Poe2ConfigFile.ParseHdr(text));

    [Fact]
    public void ParseHdr_UnreadableFile_IsUnknown()
        => Assert.Null(Poe2ConfigFile.ParseHdr(null));
}
