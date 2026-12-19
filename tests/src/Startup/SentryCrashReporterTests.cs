using System.IO;
using RuneshapePriceChecker.Startup;
using Xunit;

namespace RuneshapePriceChecker.Tests.Startup;

public sealed class SentryCrashReporterTests
{
    [Fact]
    public void DisabledReporter_DoesNotCreateCache()
    {
        var database = Path.Combine(SentryPaths.RootDirectory, $"database-disabled-{Guid.NewGuid():N}");
        Directory.CreateDirectory(database);
        File.WriteAllText(Path.Combine(database, "stale"), "stale");

        using var reporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
            false, string.Empty, "test", "test", database,
            SentryPaths.HandlerPath,
            string.Empty, string.Empty, string.Empty, string.Empty));

        Assert.False(reporter.IsEnabled);
        Assert.False(Directory.Exists(database));
    }

    [Fact]
    public void InitializationFailure_PreservesExistingCache()
    {
        var database = Path.Combine(SentryPaths.RootDirectory, $"database-failed-{Guid.NewGuid():N}");
        var sentinel = Path.Combine(database, "pending-report");
        Directory.CreateDirectory(database);
        File.WriteAllText(sentinel, "pending");

        try
        {
            using var reporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
                true, "http://0123456789abcdef0123456789abcdef@127.0.0.1:1/1", "test", "test", database,
                "crashpad_handler.exe",
                string.Empty, string.Empty, string.Empty, string.Empty));

            Assert.False(reporter.IsEnabled);
            Assert.True(File.Exists(sentinel));
        }
        finally
        {
            try { Directory.Delete(database, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MissingDsn_PreservesCachedReports()
    {
        var database = Path.Combine(SentryPaths.RootDirectory, $"database-missing-dsn-{Guid.NewGuid():N}");
        var sentinel = Path.Combine(database, "pending-report");
        Directory.CreateDirectory(database);
        File.WriteAllText(sentinel, "pending");
        try
        {
            using var reporter = SentryCrashReporter.Start(new SentryCrashReporterOptions(
                true, string.Empty, "test", "test", database, SentryPaths.HandlerPath,
                string.Empty, string.Empty, string.Empty, string.Empty));
            Assert.False(reporter.IsEnabled);
            Assert.True(File.Exists(sentinel));
        }
        finally { Directory.Delete(database, recursive: true); }
    }

}
