using System.IO;
using RuneshapePriceChecker.Startup;
using Xunit;
using System.Diagnostics;

namespace RuneshapePriceChecker.Tests.Startup;

public class TesseractBootstrapperTests
{
    [Theory]
    [InlineData("sentry-first")]
    [InlineData("tesseract-first")]
    public void NativeLibraries_LoadInEitherStartupOrder(string order)
    {
        var root = Path.Combine(Path.GetTempPath(), "rpc-native-test-" + Guid.NewGuid().ToString("N"));
        var executable = Path.Combine(AppContext.BaseDirectory, "CrashSimulator.exe");
        var start = new ProcessStartInfo(executable, order)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        start.Environment["SENTRY_TEST_ROOT"] = root;
        start.Environment["SENTRY_TEST_DSN"] = "http://0123456789abcdef0123456789abcdef@127.0.0.1:1/1";

        try
        {
            Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "tesseract50.dll")));
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("Native library startup timed out.");
            }
            var diagnostics = output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
            Assert.True(process.ExitCode == 0, diagnostics);
            Assert.Contains("Sentry enabled: True", diagnostics, StringComparison.Ordinal);
            Assert.Contains("Tesseract initialized", diagnostics, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IsLanguageDataAvailable_English_ReturnsTrue()
    {
        Assert.True(TesseractBootstrapper.IsLanguageDataAvailable("eng"));
    }

    [Fact]
    public void IsLanguageDataAvailable_UnknownLanguage_ReturnsFalse()
    {
        Assert.False(TesseractBootstrapper.IsLanguageDataAvailable("zzz_unknown_lang"));
    }

    [Fact]
    public void IsLanguageDataAvailable_TruncatedFile_ReturnsFalse()
    {
        var tessDir = Path.Combine(AppContext.BaseDirectory, "ocr", "tesseract");
        _ = Directory.CreateDirectory(tessDir);
        var targetFile = Path.Combine(tessDir, "corrupt_test.traineddata");

        try
        {
            File.WriteAllText(targetFile, "not a real traineddata file");
            Assert.False(TesseractBootstrapper.IsLanguageDataAvailable("corrupt_test"));
        }
        finally
        {
            try { File.Delete(targetFile); } catch { }
        }
    }

    [Fact]
    public async Task RepairLanguageData_English_ReextractsValidFile()
    {
        var tessDir = Path.Combine(AppContext.BaseDirectory, "ocr", "tesseract");
        _ = Directory.CreateDirectory(tessDir);
        var engFile = Path.Combine(tessDir, "eng.traineddata");

        Assert.True(File.Exists(engFile), "eng.traineddata should exist before test");
        var originalLength = new FileInfo(engFile).Length;
        Assert.True(originalLength >= 500_000, "eng.traineddata should be at least 500KB");

        await TesseractBootstrapper.RepairLanguageDataAsync("eng", CancellationToken.None);

        Assert.True(TesseractBootstrapper.IsLanguageDataAvailable("eng"));
        var repairedLength = new FileInfo(engFile).Length;
        Assert.Equal(originalLength, repairedLength);
    }

    [Fact]
    public void IsLanguageDataAvailable_EmptyFile_ReturnsFalse()
    {
        var tessDir = Path.Combine(AppContext.BaseDirectory, "ocr", "tesseract");
        _ = Directory.CreateDirectory(tessDir);
        var targetFile = Path.Combine(tessDir, "empty_test.traineddata");

        try
        {
            File.WriteAllBytes(targetFile, []);
            Assert.False(TesseractBootstrapper.IsLanguageDataAvailable("empty_test"));
        }
        finally
        {
            try { File.Delete(targetFile); } catch { }
        }
    }
}
