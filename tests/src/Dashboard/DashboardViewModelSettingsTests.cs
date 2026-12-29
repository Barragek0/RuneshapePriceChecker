using System.IO;
using RuneshapePriceChecker.App.Dashboard;
using Xunit;

namespace RuneshapePriceChecker.Tests.Dashboard;

public class DashboardViewModelSettingsTests
{
    private static string TempPath()
    {
        return Path.Combine(Path.GetTempPath(), $"rstest-settings-{Guid.NewGuid():N}.json");
    }

    [Fact]
    public void LogLevel_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.LogLevel = "Debug",
                  (before, after) => Assert.Equal(before.LogLevel, after.LogLevel));
    }

    [Fact]
    public void PricingSource_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.PricingSource = "poeninja",
                  (before, after) => Assert.Equal(before.PricingSource, after.PricingSource));
    }

    [Fact]
    public void League_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.CurrentLeague = "Test League 42",
                  (before, after) => Assert.Equal(before.CurrentLeague, after.CurrentLeague));
    }

    [Theory]
    [InlineData("Standard")]
    [InlineData("HC Old League")]
    [InlineData("HC New League")]
    [InlineData("Old League")]
    public void NewLeague_SwitchesOnceAndPreservesSubsequentChoice(string previous)
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Pricing = new { League = previous, Other = "keep" } }));
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            var changed = vm.ApplyNewLeague("New League", previous);
            Assert.Equal((previous, "New League"), changed);
            Assert.Equal("New League", vm.CurrentLeague);
            Assert.Contains("keep", File.ReadAllText(path));

            vm.CurrentLeague = previous;
            Assert.Null(vm.SaveSettings());
            var reopened = new DashboardViewModel(path);
            reopened.LoadSettings();
            Assert.Null(reopened.ApplyNewLeague("New League", previous));
            Assert.Equal(previous, reopened.CurrentLeague);
            Assert.Equal((previous, "Later League"), reopened.ApplyNewLeague("Later League", previous));
            Assert.Null(reopened.ApplyNewLeague("New League", "Later League"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SuccessiveFutureLeaguesEachSwitchOnceAfterPlayersChangeTheirSelection()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Standard\"}}");
            foreach (string next in new[] { "First Future League", "Second Future League", "Third Future League" })
            {
                var vm = new DashboardViewModel(path);
                vm.LoadSettings();
                Assert.Equal(("Standard", next), vm.ApplyNewLeague(next, "Standard"));
                vm.CurrentLeague = "Standard";
                Assert.Null(vm.SaveSettings());
                var reopened = new DashboardViewModel(path);
                reopened.LoadSettings();
                Assert.Null(reopened.ApplyNewLeague(next, "Standard"));
                Assert.Equal("Standard", reopened.CurrentLeague);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ExistingCurrentLeague_IsRecordedWithoutNotification()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"New League\"}}");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.Null(vm.ApplyNewLeague("New League", "New League"));
            Assert.Equal("New League", vm.CurrentLeague);
            Assert.Contains("SeenChallengeLeagues", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FreshInstall_SelectsCurrentLeagueWithoutNotification()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Runes of Aldur\",\"FirstLeagueCheckPending\":true}}");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.Null(vm.ApplyNewLeague("New League", "Runes of Aldur"));
            Assert.Equal("New League", vm.CurrentLeague);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FreshInstall_OfflineFirstCheckRemainsPendingUntilSuccessfulCheck()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Runes of Aldur\",\"FirstLeagueCheckPending\":true}}");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.Null(vm.ApplyNewLeague(null, "Runes of Aldur"));
            Assert.Contains("FirstLeagueCheckPending", File.ReadAllText(path));
            vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.Null(vm.ApplyNewLeague("New League", "Runes of Aldur"));
            Assert.Equal("New League", vm.CurrentLeague);
            Assert.DoesNotContain("FirstLeagueCheckPending", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FreshInstall_ManualChoiceBeforeFirstCheckGetsChangeNotification()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Runes of Aldur\",\"FirstLeagueCheckPending\":true}}");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            vm.CurrentLeague = "Standard";
            Assert.Null(vm.SaveSettings());
            Assert.Equal(("Standard", "New League"), vm.ApplyNewLeague("New League", "Standard"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LeagueChangedWhileFetching_IsNotOverwritten()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Standard\"}}");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            File.WriteAllText(path, "{\"Pricing\":{\"League\":\"Hardcore\"}}");
            Assert.Null(vm.ApplyNewLeague("New League", "Standard"));
            Assert.Contains("Hardcore", File.ReadAllText(path));
            Assert.DoesNotContain("SeenChallengeLeagues", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DisplayCurrency_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.DisplayCurrency = "exalt",
                  (before, after) => Assert.Equal(before.DisplayCurrency, after.DisplayCurrency));
    }

    [Fact]
    public void Thresholds_RoundTrip_PreservesAllThree()
    {
        RoundTrip(vm =>
        {
            vm.RedThreshold = 0.8m;
            vm.OrangeThreshold = 1.5m;
            vm.GreenThreshold = 10m;
        }, (before, after) =>
        {
            Assert.Equal(before.RedThreshold, after.RedThreshold);
            Assert.Equal(before.OrangeThreshold, after.OrangeThreshold);
            Assert.Equal(before.GreenThreshold, after.GreenThreshold);
        });
    }

    [Fact]
    public void OcrLanguage_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.OcrLanguage = "fra",
                  (before, after) => Assert.Equal(before.OcrLanguage, after.OcrLanguage));
    }

    [Fact]
    public void DebugOverlay_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.DebugOverlay = true,
                  (before, after) => Assert.True(after.DebugOverlay));
    }

    [Fact]
    public void DebugOverlayElements_RoundTrip_PreservesIndividualChoices()
    {
        RoundTrip(vm =>
        {
            foreach (var key in vm.DebugOverlayElements.Keys.ToArray())
                vm.DebugOverlayElements[key] = key is "CropBounds" or "OcrText";
        }, (before, after) =>
        {
            Assert.Equal(before.DebugOverlayElements.OrderBy(x => x.Key), after.DebugOverlayElements.OrderBy(x => x.Key));
        });
    }

    [Fact]
    public void DebugOverlayElements_OlderSettings_DefaultToVisible()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"OCR\":{\"DebugOverlay\":true}}\n");
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            Assert.True(vm.DebugOverlay);
            Assert.All(vm.DebugOverlayElements.Values, Assert.True);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void HideDebugOverlayWhenInterfaceNotDetected_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.HideDebugOverlayWhenInterfaceNotDetected = true,
                  (before, after) => Assert.True(after.HideDebugOverlayWhenInterfaceNotDetected));
    }

    [Fact]
    public void SaveDebugImages_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.SaveDebugImages = true,
                  (before, after) => Assert.True(after.SaveDebugImages));
    }

    [Fact]
    public void AutomaticCrashReports_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.SendAutomaticCrashReports = false,
                  (before, after) => Assert.False(after.SendAutomaticCrashReports));
    }

    [Fact]
    public void PricingOverlay_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.PricingOverlay = false,
                  (before, after) => Assert.False(after.PricingOverlay));
    }

    [Fact]
    public void Banner_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.Banner = false,
                  (before, after) => Assert.False(after.Banner));
    }

    [Fact]
    public void AutoUpdate_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.AutoUpdate = false,
                  (before, after) => Assert.False(after.AutoUpdate));
    }

    [Fact]
    public void RememberDebugPanel_RoundTrip_PreservesValue()
    {
        RoundTrip(vm => vm.RememberDebugPanel = true,
                  (before, after) => Assert.True(after.RememberDebugPanel));
    }

    [Fact]
    public void AllSettings_DefaultValues_AreCorrect()
    {
        var path = TempPath();
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();

            Assert.Equal("Information", vm.LogLevel);
            Assert.Equal("poe2scout", vm.PricingSource);
            Assert.Equal("Runes of Aldur", vm.CurrentLeague);
            Assert.Equal("exalt", vm.DisplayCurrency);
            Assert.Equal(0.5m, vm.RedThreshold);
            Assert.Equal(1.0m, vm.OrangeThreshold);
            Assert.Equal(5.0m, vm.GreenThreshold);
            Assert.Equal("eng", vm.OcrLanguage);
            Assert.False(vm.DebugOverlay);
            Assert.False(vm.HideDebugOverlayWhenInterfaceNotDetected);
            Assert.False(vm.SaveDebugImages);
            Assert.True(vm.PricingOverlay);
            Assert.True(vm.Banner);
            Assert.True(vm.AutoUpdate);
            Assert.False(vm.RememberDebugPanel);
            Assert.True(vm.SendAutomaticCrashReports);
        }
        finally { TryDelete(path); }
    }

    private static void RoundTrip(Action<DashboardViewModel> mutate, Action<DashboardViewModel, DashboardViewModel> assert)
    {
        var path = TempPath();
        try
        {
            var vm = new DashboardViewModel(path);
            vm.LoadSettings();
            mutate(vm);
            _ = vm.SaveSettings();

            var vm2 = new DashboardViewModel(path);
            vm2.LoadSettings();
            assert(vm, vm2);
        }
        finally { TryDelete(path); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
