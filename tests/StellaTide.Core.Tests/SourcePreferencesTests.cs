using System.Text.Json.Nodes;
using StellaTide.Application;
using StellaTide.Domain;

namespace StellaTide.Tests;

public sealed class SourcePreferencesTests
{
    [Fact]
    public void FirstRunLegacyAndAllOffRemainDistinctAfterSaving()
    {
        var firstRun = SourcePreferences.NewInstall;
        Assert.False(firstRun.SetupComplete);
        Assert.False(firstRun.HasAny);
        var upgrade = SourcePreferences.Legacy;
        Assert.True(upgrade.SetupComplete);
        Assert.True(upgrade.CodexEnabled);
        Assert.False(upgrade.AntigravityEnabled);
        Assert.Equal(QuotaSource.Codex, upgrade.Pinned);

        var off = upgrade.Enable(QuotaSource.Codex, false);
        Assert.True(off.SetupComplete);
        Assert.False(off.HasAny);
        foreach (var choice in new[] { firstRun, upgrade, off })
        {
            Assert.True(SourcePreferences.TryParse(choice.Serialize(), out var loaded));
            Assert.Equal(choice, loaded);
        }
    }

    [Fact]
    public void ChangingEnabledSourcesKeepsTheActivePinAndRemembersEachAntigravityChoice()
    {
        var path = OperatingSystem.IsWindows() ? @"C:\test tools\示例\agy.exe" : "/test tools/示例/agy";
        var only = SourcePreferences.NewInstall.Enable(QuotaSource.Antigravity, true) with { AgyPath = path };
        Assert.True(only.SetupComplete);
        Assert.Equal(QuotaSource.Antigravity, only.Pinned);
        Assert.Equal(AntigravityGroup.Gemini, only.Group);
        Assert.Equal(DisplayedLimitPreference.FiveHour, only.Window);
        Assert.Equal(only, only.Pin(QuotaSource.Codex));

        var both = only.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.MostConstrained)
            .Enable(QuotaSource.Codex, true);
        Assert.True(both.BothEnabled);
        Assert.Equal(QuotaSource.Antigravity, both.Pinned);
        Assert.Equal(AntigravityGroup.ThirdParty, both.Group);
        Assert.Equal(DisplayedLimitPreference.MostConstrained, both.Window);
        var codex = both.Enable(QuotaSource.Antigravity, false);
        Assert.Equal(QuotaSource.Codex, codex.Pinned);
        Assert.Equal(codex, codex.Pin(AntigravityGroup.Gemini, DisplayedLimitPreference.Weekly));

        Assert.True(SourcePreferences.TryParse(codex.Serialize(), out var loaded));
        var restored = loaded.Enable(QuotaSource.Antigravity, true);
        Assert.Equal(both with { Pinned = QuotaSource.Codex }, restored);
        Assert.Equal(both, restored.Pin(QuotaSource.Antigravity));
        Assert.Equal(both with { CodexEnabled = false }, restored.Enable(QuotaSource.Codex, false));
    }

    [Fact]
    public void AnInvalidSelectionCannotMoveThePin()
    {
        var both = new SourcePreferences(true, true);
        Assert.False(both.IsEnabled((QuotaSource)99));
        Assert.Equal(both, both.Pin((QuotaSource)99));
        Assert.Equal(both, both.Pin((AntigravityGroup)99, DisplayedLimitPreference.Weekly));
        Assert.Equal(both, both.Pin(AntigravityGroup.ThirdParty, (DisplayedLimitPreference)99));
        Assert.Equal(both, both.PinCodex((DisplayedLimitPreference)99));
        Assert.Equal(SourcePreferences.NewInstall, SourcePreferences.NewInstall.PinCodex(DisplayedLimitPreference.Weekly));
    }

    [Fact]
    public void PartialDuplicateAndOversizedSettingsNeverStartEitherSource()
    {
        var saved = new SourcePreferences(true, true).Serialize();
        var fields = JsonNode.Parse(saved)!.AsObject();
        foreach (var pair in fields)
        {
            var partial = fields.DeepClone().AsObject();
            partial.Remove(pair.Key);
            Reject(partial.ToJsonString());
        }
        Reject("""{"CodexEnabled":false,""" + saved[1..]);
        Reject("""{"\uD800":1,""" + saved[1..]);
        Reject(saved + new string(' ', 65_536));
        Reject(saved[..^1]);
        Reject("null");
        Reject("");
    }

    [Theory]
    [InlineData("Pinned", "99")]
    [InlineData("Group", "-1")]
    [InlineData("Window", "99")]
    [InlineData("CodexWindow", "-1")]
    [InlineData("FutureFormat", "2")]
    [InlineData("codexEnabled", "false")]
    [InlineData("SetupComplete", "false")]
    [InlineData("CodexEnabled", "false")]
    [InlineData("AntigravityEnabled", "1")]
    [InlineData("AgyPath", "\"./agy\"")]
    [InlineData("AgyPath", "\"/bad\\u0000path\"")]
    public void InvalidSettingsCannotFallBackToLegacyMonitoring(string field, string value)
    {
        var settings = JsonNode.Parse(new SourcePreferences(true, true).Serialize())!.AsObject();
        settings[field] = JsonNode.Parse(value);
        Reject(settings.ToJsonString());
    }

    private static void Reject(string json)
    {
        Assert.False(SourcePreferences.TryParse(json, out var result));
        Assert.Equal(SourcePreferences.NewInstall, result);
    }
}
