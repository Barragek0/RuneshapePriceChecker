using RuneshapePriceChecker.App;
using Xunit;

namespace RuneshapePriceChecker.Tests.App;

public class BugReportServiceTests
{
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
