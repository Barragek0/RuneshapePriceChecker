using System.IO;
using Microsoft.Extensions.Logging;
using RuneshapePriceChecker.App;
using Xunit;

namespace RuneshapePriceChecker.Tests.App;

[Collection("SharedLogs")]
public class FileLogProviderTests : IDisposable
{
    public FileLogProviderTests()
    {
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void CreateLogger_ReturnsNonNullLogger()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("TestCategory");
        Assert.NotNull(logger);
    }

    [Fact]
    public void CreateLogger_DifferentCategories_ReturnDifferentLoggers()
    {
        using var provider = new FileLogProvider();
        var logger1 = provider.CreateLogger("CatA");
        var logger2 = provider.CreateLogger("CatB");
        Assert.NotNull(logger1);
        Assert.NotNull(logger2);
        Assert.NotSame(logger1, logger2);
    }

    [Fact]
    public void Logger_IsEnabled_ReturnsTrue()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Test");
        Assert.True(logger.IsEnabled(LogLevel.Information));
        Assert.True(logger.IsEnabled(LogLevel.Error));
        Assert.True(logger.IsEnabled(LogLevel.Debug));
    }

    [Fact]
    public void Logger_Log_DoesNotThrow()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Test");

        var ex = logger.BeginScope("scope");
        Assert.Null(ex); // FileLogger returns null scope

        // Log should not throw
        logger.Log(LogLevel.Information, new EventId(1), "state", null,
            (s, e) => "test message");
    }

    [Fact]
    public void Logger_LogWithException_DoesNotThrow()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Test");

        logger.Log(LogLevel.Error, new EventId(1), "state",
            new InvalidOperationException("test error"),
            (s, e) => "error occurred");
    }

    [Fact]
    public void Logger_BeginScope_ReturnsNull()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Test");
        Assert.Null(logger.BeginScope("any state"));
    }

    [Fact]
    public void Provider_Dispose_DoesNotThrow()
    {
        var provider = new FileLogProvider();
        provider.Dispose();
        // Double dispose should be safe
        provider.Dispose();
    }

    [Fact]
    public void Logger_RotatesAtBoundedSize()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Rotation");
        var message = new string('x', 1024 * 1024);

        for (var i = 0; i < 5; i++)
            logger.LogInformation("{Message}", message);

        Assert.True(File.Exists(provider.PreviousLogPath));
        Assert.True(new FileInfo(provider.CurrentLogPath).Length <= 4 * 1024 * 1024);
        Assert.True(new FileInfo(provider.PreviousLogPath).Length <= 4 * 1024 * 1024);
    }

    [Fact]
    public void Logger_RotationFailureDoesNotTruncateCurrentLog()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("RotationFailure");
        File.WriteAllText(provider.CurrentLogPath, new string('a', 4 * 1024 * 1024));
        File.WriteAllText(provider.PreviousLogPath, "previous");
        using var locked = new FileStream(provider.PreviousLogPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        logger.LogInformation("new entry");

        var current = File.ReadAllText(provider.CurrentLogPath);
        Assert.StartsWith(new string('a', 32), current);
        Assert.Contains("new entry", current);
    }

    [Fact]
    public void Logger_WritesExceptionMessagesAndStackTrace()
    {
        using var provider = new FileLogProvider();
        var logger = provider.CreateLogger("Privacy");
        try { throw new IOException(@"Failed at C:\Users\Private Person\settings.json with token=private-token-123"); }
        catch (IOException error) { logger.LogError(error, "Could not read settings file"); }
        var text = File.ReadAllText(provider.CurrentLogPath);
        Assert.Contains(@"C:\Users\Private Person\settings.json", text);
        Assert.Contains("IOException", text);
        Assert.Contains("Could not read settings file", text);
        Assert.Contains(nameof(Logger_WritesExceptionMessagesAndStackTrace), text);
    }

    [Fact]
    public void BugReport_IncludesPreviousSegmentOfLatestLog()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rpc-log-report-{Guid.NewGuid():N}");
        var logs = Path.Combine(root, "logs");
        var output = Path.Combine(root, "report");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(output);
        try
        {
            var log = Path.Combine(logs, "session-log.txt");
            File.WriteAllText(log, "current");
            File.WriteAllText(log + ".previous", "previous");

            Assert.Equal(2, BugReportService.CopyRecentDiagnosticFiles(logs, output));
            Assert.Equal("current", File.ReadAllText(Path.Combine(output, "session-log.txt")));
            Assert.Equal("previous", File.ReadAllText(Path.Combine(output, "session-log.txt.previous")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
