using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using RuneshapePriceChecker.Startup;
using Xunit;

namespace RuneshapePriceChecker.Tests.Startup;

public class UpdateScriptLoggingTests
{
    [Fact]
    public void Script_RecordsExtractionFailureWithPathsAndStackTrace()
    {
        var root = CreateRoot();
        try
        {
            var log = RunScript(root, Path.Combine(root, "missing.zip"));
            Assert.Contains("Preparing update", log);
            Assert.Contains("PowerShell started", log);
            Assert.Contains("App process still running after wait: True", log);
            Assert.Contains("Update failed at extract archive", log);
            Assert.Contains("HResult=", log);
            Assert.Contains(root, log, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("missing.zip", log);
            Assert.Contains("PowerShell stack trace:", log);
            Assert.Contains("Exception and .NET stack trace:", log);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Script_RecordsCopyFailureAndKeepsUpdateMarker()
    {
        var root = CreateRoot();
        try
        {
            var zip = Path.Combine(root, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("locked.txt").Open())) writer.Write("updated");
            var locked = Path.Combine(root, "install", "locked.txt");
            File.WriteAllText(locked, "original");
            var marker = Path.Combine(root, "install", UpdateChecker.UpdateMarkerName);
            File.WriteAllText(marker, "pending");
            using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var log = RunScript(root, zip);
                Assert.True(log.Contains("Archive extracted.", StringComparison.Ordinal), $"Archive extraction failed. Updater log:\n{log}");
                Assert.Contains("Copying file 1 of 1", log);
                Assert.Contains("Update failed at copy files", log);
                Assert.Contains("locked.txt", log);
                Assert.Contains("PowerShell stack trace:", log);
            }
            Assert.True(File.Exists(marker));
            Assert.Equal("original", File.ReadAllText(locked));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Script_CopiesFilesAndRecordsRestartRequest(bool conflictingModule)
    {
        var root = CreateRoot();
        try
        {
            var zip = Path.Combine(root, "update.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(Path.Combine(Environment.SystemDirectory, "where.exe"), "RuneshapePriceChecker.exe");
                using var writer = new StreamWriter(archive.CreateEntry("nested/data.txt").Open());
                writer.Write("updated");
            }
            var marker = Path.Combine(root, "install", UpdateChecker.UpdateMarkerName);
            File.WriteAllText(marker, "pending");
            string? modulePath = null;
            if (conflictingModule)
            {
                modulePath = Path.Combine(root, "modules");
                var module = Path.Combine(modulePath, "Microsoft.PowerShell.Archive");
                Directory.CreateDirectory(module);
                File.WriteAllText(Path.Combine(module, "Microsoft.PowerShell.Archive.psm1"),
                    "function Expand-Archive { throw 'Conflicting archive module was loaded' }; Export-ModuleMember -Function Expand-Archive");
            }
            var log = RunScript(root, zip, modulePath);
            Assert.True(log.Contains("Archive extracted.", StringComparison.Ordinal), $"Archive extraction failed. Updater log:\n{log}");
            Assert.Contains("Archive module:", log);
            Assert.Contains("Files to copy: 2", log);
            Assert.Contains("Copied file 2 of 2", log);
            Assert.Contains("Restart requested", log);
            Assert.DoesNotContain("Update failed", log);
            Assert.Contains(root, log, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("updated", File.ReadAllText(Path.Combine(root, "install", "nested", "data.txt")));
            Assert.False(File.Exists(marker));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"Private User's update test {Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "install", "logs"));
        return root;
    }

    private static string RunScript(string root, string zip, string? modulePath = null)
    {
        var install = Path.Combine(root, "install");
        var log = Path.Combine(install, "logs", "test-update.txt");
        var script = Path.Combine(root, "update.ps1");
        File.WriteAllText(log, "Preparing update\n");
        File.WriteAllText(script, UpdateChecker.CreateUpdateScript(zip, Path.Combine(root, "stage"), install, script, log, Environment.ProcessId));
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        if (modulePath is not null)
            start.Environment["PSModulePath"] = modulePath + Path.PathSeparator + Environment.GetEnvironmentVariable("PSModulePath");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(30000), "The update script did not exit.");
        Assert.Equal(0, process.ExitCode);
        var result = File.ReadAllText(log);
        var restarted = Regex.Match(result, @"Restart requested\. Process id=(\d+)\.");
        if (restarted.Success)
        {
            try { using var child = Process.GetProcessById(int.Parse(restarted.Groups[1].Value)); child.WaitForExit(10000); }
            catch (ArgumentException) { /* The short-lived test executable already exited. */ }
        }
        return result;
    }
}
