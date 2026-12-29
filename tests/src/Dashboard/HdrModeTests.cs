using System.IO;
using Microsoft.Extensions.Configuration;
using RuneshapePriceChecker.App.Dashboard;
using RuneshapePriceChecker.OCR;
using Xunit;

namespace RuneshapePriceChecker.Tests.Dashboard;

public class HdrModeTests
{
    private static string NewSettings(string json)
    {
        string path = Path.Combine(Path.GetTempPath(), $"runeshape-hdr-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static void AssertValues(string path, bool enabled, int tolerance, int luminance)
    {
        var root = new ConfigurationBuilder().AddJsonFile(path).Build();
        var options = root.GetSection("OCR").Get<OcrOptions>();
        Assert.NotNull(options);
        Assert.Equal(enabled, options.HdrMode);
        Assert.Equal(tolerance, options.TextColorTolerance);
        Assert.Equal(luminance, options.TextColorMaxLuminance);
    }

    [Fact]
    public void OcrDefaults_MatchTheValuesRestoredWhenHdrIsDisabled()
    {
        var defaults = new OcrOptions();
        Assert.False(defaults.HdrMode);
        Assert.Equal(47, defaults.TextColorTolerance);
        Assert.Equal(145, defaults.TextColorMaxLuminance);
    }

    [Fact]
    public void DetectedHdr_UpdatesOcrValuesAndFollowsLaterGameChanges()
    {
        string path = NewSettings("{\"OCR\":{\"HdrMode\":false,\"TextColorTolerance\":47,\"TextColorMaxLuminance\":145},\"Other\":{\"keep\":true}}");
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.True(vm.ApplyDetectedHdr(true));
            Assert.True(vm.HdrMode);
            AssertValues(path, true, 50, 200);
            Assert.Contains("keep", File.ReadAllText(path));
            Assert.True(vm.ApplyDetectedHdr(false));
            Assert.False(vm.HdrMode);
            AssertValues(path, false, 47, 145);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ManualOverride_SurvivesUnrelatedConfigChangesAndRestart()
    {
        string path = NewSettings("{\"OCR\":{}}");
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.True(vm.ApplyDetectedHdr(true));
            Assert.True(vm.SetManualHdr(false));
            AssertValues(path, false, 47, 145);
            Assert.False(vm.ApplyDetectedHdr(true));
            vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.False(vm.ApplyDetectedHdr(true));
            Assert.False(vm.HdrMode);
            AssertValues(path, false, 47, 145);
            Assert.False(vm.ApplyDetectedHdr(false));
            Assert.True(vm.ApplyDetectedHdr(true));
            AssertValues(path, true, 50, 200);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ManualToggle_SavesIndependentlyOfOtherInvalidSettings()
    {
        string path = NewSettings("{\"OCR\":{},\"Pricing\":{\"League\":\"Standard\"}}");
        try
        {
            var vm = new DashboardViewModel(path) { CurrentLeague = "", RedThreshold = 10m, OrangeThreshold = 1m };
            Assert.True(vm.SetManualHdr(true));
            AssertValues(path, true, 50, 200);
            Assert.True(vm.SetManualHdr(false));
            AssertValues(path, false, 47, 145);
            Assert.Contains("Standard", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MissingOrUnreadableGameConfig_DoesNotEraseManualOverride()
    {
        string path = NewSettings("{\"OCR\":{\"HdrMode\":true,\"TextColorTolerance\":50,\"TextColorMaxLuminance\":200}}");
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            string before = File.ReadAllText(path);
            Assert.False(vm.ApplyDetectedHdr(null));
            Assert.Equal(before, File.ReadAllText(path));
            Assert.True(vm.HdrMode);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DetectionUpdatesViewModelWhenSettingsFileChangedExternally()
    {
        string path = NewSettings("{\"OCR\":{\"HdrMode\":false,\"LastDetectedGameHdr\":false}}");
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            File.WriteAllText(path, "{\"OCR\":{\"HdrMode\":true,\"LastDetectedGameHdr\":false}}");
            Assert.True(vm.ApplyDetectedHdr(true));
            Assert.True(vm.HdrMode);
            AssertValues(path, true, 50, 200);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FirstDetection_NormalizesValuesEvenWhenToggleAlreadyMatches()
    {
        string path = NewSettings("{\"OCR\":{\"HdrMode\":false,\"TextColorTolerance\":50,\"TextColorMaxLuminance\":200}}");
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.False(vm.ApplyDetectedHdr(false));
            AssertValues(path, false, 47, 145);
        }
        finally { File.Delete(path); }
    }
}
