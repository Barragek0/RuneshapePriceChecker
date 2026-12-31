using RuneshapePriceChecker.App;
using Xunit;
using System.IO;

namespace RuneshapePriceChecker.Tests.App;

public class BugReportServiceTests
{
    [Fact]
    public void CollectedLogs_KeepExistingFilesUnchanged()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rpc-private-report-{Guid.NewGuid():N}");
        var logs = Path.Combine(root, "logs");
        var output = Path.Combine(root, "report");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(output);
        try
        {
            const string original = "Existing log with user-provided text.";
            var source = Path.Combine(logs, "sample-log.txt");
            File.WriteAllText(source, original);
            Assert.Equal(1, BugReportService.CopyRecentDiagnosticFiles(logs, output));
            Assert.Equal(original, File.ReadAllText(Path.Combine(output, "sample-log.txt")));
            Assert.Equal(original, File.ReadAllText(source));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SystemInfo_IncludesTheCompleteOriginalSettingsSnapshot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rpc-report-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            const string original = """
                {"OCR":{"TesseractDataPath":"C:\\Users\\Test\\data"},"Update":{"GithubToken":"test-token"},"Custom":{"FutureSetting":true}}
                """;
            var snapshot = Path.Combine(root, "settings.json");
            File.WriteAllText(snapshot, original);
            var service = new BugReportService(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<BugReportService>.Instance, null!);
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            typeof(BugReportService).GetField("_settingsBackupPath", flags)!.SetValue(service, snapshot);
            typeof(BugReportService).GetMethod("WriteSystemInfo", flags)!.Invoke(service, [root]);

            Assert.Contains(original, File.ReadAllText(Path.Combine(root, "system-info.txt")));
            Assert.Equal(original, File.ReadAllText(snapshot));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DiagnosticFiles_IncludeThreeNewestOfEachTypeAndTheirRotatedLogs()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rpc-report-files-{Guid.NewGuid():N}");
        var logs = Path.Combine(root, "logs");
        var output = Path.Combine(root, "report");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(output);
        try
        {
            for (var i = 0; i < 4; i++)
            {
                foreach (var type in new[] { "log", "crash", "caught", "update" })
                {
                    var path = Path.Combine(logs, $"{i}-{type}.txt");
                    File.WriteAllText(path, $"{type}-{i}");
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(i - 10));
                    if (type == "log") File.WriteAllText(path + ".previous", $"previous-{i}");
                }

                var session = Path.Combine(logs, $"session-{i}");
                Directory.CreateDirectory(session);
                var managed = Path.Combine(session, "managed-crash.txt");
                File.WriteAllText(managed, $"managed-{i}");
                File.SetLastWriteTimeUtc(managed, DateTime.UtcNow.AddMinutes(i - 10));
            }

            var legacy = Path.Combine(logs, "managed-crash.txt");
            File.WriteAllText(legacy, "legacy managed crash");
            File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddMinutes(-5));
            var oldReport = Path.Combine(logs, "bug-reports", "session-not-a-real-session");
            Directory.CreateDirectory(oldReport);
            File.WriteAllText(Path.Combine(oldReport, "managed-crash.txt"), "excluded");

            Assert.Equal(18, BugReportService.CopyRecentDiagnosticFiles(logs, output));
            foreach (var type in new[] { "log", "crash", "caught", "update" })
            {
                Assert.False(File.Exists(Path.Combine(output, $"0-{type}.txt")));
                for (var i = 1; i < 4; i++) Assert.True(File.Exists(Path.Combine(output, $"{i}-{type}.txt")));
            }
            Assert.False(File.Exists(Path.Combine(output, "0-log.txt.previous")));
            Assert.Equal("previous-1", File.ReadAllText(Path.Combine(output, "1-log.txt.previous")));
            Assert.Equal("legacy managed crash", File.ReadAllText(Path.Combine(output, "managed-crash.txt")));
            Assert.Equal("managed-2", File.ReadAllText(Path.Combine(output, "session-2-managed-crash.txt")));
            Assert.Equal("managed-3", File.ReadAllText(Path.Combine(output, "session-3-managed-crash.txt")));
            Assert.False(File.Exists(Path.Combine(output, "session-1-managed-crash.txt")));
            Assert.False(File.Exists(Path.Combine(output, "session-not-a-real-session-managed-crash.txt")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("", "A description")]
    [InlineData("  ", "A description")]
    [InlineData("Title", "  ")]
    [InlineData("123456789", "12345")]
    [InlineData("1234567890", "1234")]
    [InlineData(" 123456789 ", "12345")]
    [InlineData("1234567890", " 1234 ")]
    public void IssueUrlRequiresTitleAndDescription(string title, string description)
    {
        Assert.Throws<ArgumentException>(() => BugReportService.BuildGitHubIssueUrl(title, description));
    }

    [Fact]
    public void IssueUrlAcceptsMinimumTrimmedLengths()
    {
        var url = BugReportService.BuildGitHubIssueUrl(" 1234567890 ", " 12345 ");
        Assert.Contains("title=1234567890", url);
        Assert.Contains("12345", url);
    }

    [Fact]
    public void IssueUrlEncodesUserTextAndKeepsAttachmentInstructions()
    {
        var url = BugReportService.BuildGitHubIssueUrl(" Price & item? ", "First line\nDetails & symbols #1");
        var uri = new Uri(url);
        var query = uri.Query[1..].Split('&').Select(part => part.Split('=', 2))
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]));
        Assert.Equal("Price & item?", query["title"]);
        Assert.Contains("First line\nDetails & symbols #1", query["body"]);
        Assert.Contains("Attach the ZIP", query["body"]);
        Assert.DoesNotContain("Brief description of the issue", url);
    }
}
