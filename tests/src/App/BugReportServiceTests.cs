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
    public void SettingsSnapshot_ContainsOnlyKnownSafeDiagnosticValues()
    {
        const string json = """
            {"App":{"LogLevel":"Debug","CloseWithPoE2":true,"ForceUpdateAvailable":true,"TestMode":true,"UnknownName":"Private Person"},
             "Pricing":{"PricingSource":"poe2scout","League":"Conquerors of the Atlas","FirstLeagueCheckPending":false,"RedThreshold":0.5},
             "OCR":{"Language":"eng","CaptureMode":"desktop","TesseractDataPath":"C:\\Users\\Alice\\data","ScanIntervalMs":100,"PanelLeftFraction":0.3,
                    "DebugOverlayElements":{"CaptureFrame":true,"TextBoundary":false,"Unknown":"Private Person"}},
             "Update":{"AutoUpdate":true,"GithubToken":"secret123"},
             "Window":{"ControllerFrame":{"OffsetX":12,"Width":400,"Unknown":"Private Person"}},
             "Changelog":{"Version":"1.1.1","Shown":false}}
            """;
        var result = BugReportService.SafeSettingsSnapshot(json);
        Assert.Contains("\"PricingSource\": \"poe2scout\"", result);
        Assert.Contains("\"ScanIntervalMs\": 100", result);
        Assert.Contains("\"ForceUpdateAvailable\": true", result);
        Assert.Contains("\"TestMode\": true", result);
        Assert.Contains("\"FirstLeagueCheckPending\": false", result);
        Assert.Contains("\"PanelLeftFraction\": 0.3", result);
        Assert.Contains("\"CaptureFrame\": true", result);
        Assert.Contains("\"TextBoundary\": false", result);
        Assert.Contains("\"OffsetX\": 12", result);
        Assert.Contains("\"Width\": 400", result);
        Assert.Contains("\"Version\": \"1.1.1\"", result);
        Assert.Contains("\"Shown\": false", result);
        Assert.DoesNotContain("Private Person", result);
        Assert.Contains("\"League\": \"Conquerors of the Atlas\"", result);
        Assert.DoesNotContain("Alice", result);
        Assert.DoesNotContain("secret123", result);
        Assert.Equal("(settings unavailable)", BugReportService.SafeSettingsSnapshot("invalid"));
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
