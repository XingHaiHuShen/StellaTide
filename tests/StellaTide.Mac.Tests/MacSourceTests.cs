using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Mac.Infrastructure;
using StellaTide.Mac.Views;
using StellaTide.MacCheck;
using StellaTide.MacCheck.Tests;

namespace StellaTide.Mac.Tests;

public sealed class MacSourceTests
{
    [Fact]
    public void BothPinsPersistTogetherWithoutReplacingLegacyIconMode()
    {
        var (initial, icon) = new MacGeneralPreferences(Mode: MenuMode.Icon).MigrateIcon(true, () => Assert.Fail());
        var both = new SourcePreferences(true, true)
            .Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.FiveHour);
        Assert.Equal(initial, initial.WithPin(both));
        foreach (var mode in new[] { MenuMode.FiveHours, MenuMode.Weekly, MenuMode.Lowest })
        {
            var pinned = both.PinCodex(QuotaPanel.Window(mode));
            var (saved, invalid) = MacSourceStore.Resolve(pinned.Serialize(), false, _ => false);
            Assert.False(invalid);
            Assert.Equal(QuotaSource.Codex, saved.Pinned);
            Assert.Equal(mode, initial.WithPin(saved).Mode);
            Assert.Equal(both with { CodexWindow = pinned.CodexWindow }, saved.Pin(QuotaSource.Antigravity));
        }
        Assert.True(icon);
    }

    [Fact]
    public void MigrationRequiresAnExistingPreferenceOrAcceptedUpdate()
    {
        Assert.Equal((SourcePreferences.NewInstall, false), MacSourceStore.Resolve(null, false, _ => false));
        Assert.Equal((SourcePreferences.Legacy, false), MacSourceStore.Resolve(null, true, _ => false));
        foreach (string key in new[] { "MonitorCodexSessions", "DisabledPlugins", "DisableUpdateCheckOnLaunch",
                     "GitHubUpdateChannel", "MenuDisplayMode", "InterfaceLanguage", "PanelTheme", "TimeFormat" })
            Assert.Equal((SourcePreferences.Legacy, false), MacSourceStore.Resolve(null, false, k => k == key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AManualUpgradeRemembersAnActiveGrantAsInstallationEvidence(bool granted)
    {
        SourcePreferences? saved = null;
        var initial = MacSourceStore.Resolve(null, false, _ => false, preferences =>
        {
            saved = preferences;
            return true;
        }, () => granted);
        Assert.Equal((granted ? SourcePreferences.Legacy : SourcePreferences.NewInstall, false), initial);
        Assert.Equal(initial.Preferences, saved);
    }

    [Fact]
    public void KnownInstallationsAndDamagedSettingsNeverInspectResetGrants()
    {
        static bool Unexpected() => throw new InvalidOperationException("Unexpected legacy grant probe.");
        foreach (var settings in new[] { SourcePreferences.NewInstall, new SourcePreferences(false, false),
                     new SourcePreferences(false, true, QuotaSource.Antigravity), SourcePreferences.Legacy })
            Assert.Equal((settings, false), MacSourceStore.Resolve(settings.Serialize(), false, _ => false,
                hasLegacyGrant: Unexpected));
        Assert.Equal((SourcePreferences.NewInstall, true), MacSourceStore.Resolve("{", false, _ => false,
            hasLegacyGrant: Unexpected));
        Assert.Equal((SourcePreferences.NewInstall, true), MacSourceStore.Resolve(null, false,
            key => key == "CodexResetReauthorizationRequired", hasLegacyGrant: Unexpected));
        Assert.Equal((SourcePreferences.Legacy, false), MacSourceStore.Resolve(null, true, _ => false,
            hasLegacyGrant: Unexpected));
        Assert.Equal((SourcePreferences.Legacy, false), MacSourceStore.Resolve(null, false,
            key => key == "PanelTheme", hasLegacyGrant: Unexpected));
        Assert.Equal((SourcePreferences.NewInstall, true), MacSourceStore.Resolve(null, false,
            key => key == "PanelTheme", hasLegacyGrant: Unexpected, isLegacyNumber: _ => false));
        Assert.Equal((SourcePreferences.NewInstall, false), MacSourceStore.Resolve(null, false,
            key => key == "MenuIconOnly", hasLegacyGrant: Unexpected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnfinishedSetupSurvivesAppearanceChangesAndAnAcceptedUpdate(bool upgraded)
    {
        string? saved = null;
        var initial = MacSourceStore.Resolve(null, false, _ => false, preferences =>
        {
            saved = preferences.Serialize();
            return true;
        });
        Assert.Equal((SourcePreferences.NewInstall, false), initial);
        Assert.NotNull(saved);
        var reopened = MacSourceStore.Resolve(saved, upgraded, key => key is "PanelTheme" or "GitHubUpdateChannel",
            _ => throw new InvalidOperationException("An existing source choice must not be overwritten."));
        Assert.Equal((SourcePreferences.NewInstall, false), reopened);
        Assert.Equal((SourcePreferences.NewInstall, true), MacSourceStore.Resolve(null, false, _ => false, _ => false));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"CodexEnabled\":true}")]
    [InlineData(null)]
    public void BrokenSettingsOrAnOrphanedVetoCannotReviveLegacyCodex(string? damaged)
    {
        Assert.Equal((SourcePreferences.NewInstall, true),
            MacSourceStore.Resolve(damaged, true, key => key is "MonitorCodexSessions" or "CodexResetReauthorizationRequired"));
    }

    [Fact]
    public void LegacyIconModeSurvivesChangingThePinnedWindowAndRestarting()
    {
        bool? saved = null;
        var legacy = new MacGeneralPreferences(Mode: MenuMode.Icon);
        var (general, icon) = legacy.MigrateIcon(saved, () => saved = true);
        Assert.True(icon);
        Assert.True(saved);
        Assert.Equal(MenuMode.FiveHours, general.Mode);
        var changed = general.With(GeneralOption.Quota, (int)MenuMode.Weekly);
        Assert.Equal((changed, true), changed.MigrateIcon(saved, () => Assert.Fail()));
        Assert.Equal((general, false), legacy.MigrateIcon(false, () => Assert.Fail()));
    }

    [Fact]
    public void AnExplicitChoiceTakesPrecedenceOverLegacyAndUpdateDefaults()
    {
        var pinned = new SourcePreferences(true, true).Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.Weekly);
        var onlyAgy = pinned.Enable(QuotaSource.Codex, false);
        var allOff = onlyAgy.Enable(QuotaSource.Antigravity, false);
        foreach (var saved in new[] { SourcePreferences.NewInstall, pinned, onlyAgy, allOff })
            Assert.Equal((saved, false), MacSourceStore.Resolve(saved.Serialize(), true, _ => true));
        Assert.True(allOff.SetupComplete);
        Assert.False(allOff.HasAny);
        Assert.Equal(onlyAgy, allOff.Enable(QuotaSource.Antigravity, true));
    }

    [Fact]
    public async Task ReenabledCodexUsesTheSessionPathForTheFirstQuotaAndTrustProbes()
    {
        var home = Directory.CreateTempSubdirectory("stellatide-source-");
        try
        {
            const string selected = "/synthetic folder/selected/codex";
            var quotaPaths = new List<string?>();
            var trust = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new MacUsageProvider(path =>
            {
                quotaPaths.Add(path);
                return new(CliSource.Override, path ?? "/synthetic/default/codex", true, false);
            }, (_, arg) => FakeCli.Launch(arg == "--version" ? "version" : "both"));
            string folder = Path.Combine(MacBundleVerifierCheck.PhysicalPath(home.FullName), "Resets");
            var run = new MacCodexRun(() => { }, _ => Assert.Fail(), provider, folder, path =>
            {
                trust.TrySetResult(path);
                throw new IOException("Synthetic trust probe stopped before opening a listener.");
            });
            var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail(), run.Activity);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            run.Monitor.SnapshotUpdated += _ => loaded.TrySetResult();
            try
            {
                run.Start(plugins, monitorSessions: true, selectedPath: selected);
                await Task.WhenAll(trust.Task, loaded.Task).WaitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(selected, await trust.Task);
                Assert.Equal(selected, Assert.Single(quotaPaths));
                Assert.Equal(selected, provider.LastLocation?.Executable);
            }
            finally { await run.StopAsync(plugins, clean: false, revoke: true); }
        }
        finally { home.Delete(recursive: true); }
    }

    [Fact]
    public async Task RestartingCodexOwnsAFreshAccountAndReleasesTheResetLease()
    {
        var home = Directory.CreateTempSubdirectory("stellatide-source-");
        try
        {
            string folder = Path.Combine(MacBundleVerifierCheck.PhysicalPath(home.FullName), "Resets");
            object? prior = null;
            for (int i = 0; i < 2; i++)
            {
                var provider = new MacUsageProvider(_ => new(CliSource.Path, "/synthetic/codex", true, false),
                    (_, arg) => FakeCli.Launch(arg == "--version" ? "version" : "both"));
                var run = new MacCodexRun(() => { }, _ => Assert.Fail("Session preference changed"), provider, folder);
                var plugins = new MacPanelPlugins(7, _ => Assert.Fail("Selection changed"), _ => Assert.Fail(), run.Activity);
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                run.Monitor.SnapshotUpdated += _ => loaded.TrySetResult();
                try
                {
                    Assert.Null(run.Reading.Snapshot);
                    Assert.Null(run.Resets.Current);
                    run.Start(plugins, monitorSessions: false);
                    await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.NotNull(run.Resets.Current);
                    Assert.False(run.Activity.Enabled);
                    Assert.NotNull(run.Reading.AccountScope);
                    Assert.NotSame(prior, run.Reading.AccountScope);
                    prior = run.Reading.AccountScope;
                }
                finally { await run.StopAsync(plugins, clean: false, revoke: true); }
                Assert.Null(run.Resets.Current);
                Assert.Null(provider.LastReport);
                using var lease = Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(folder));
                Assert.Equal("[]", lease.ReadAccounts(revoked: false));
            }
        }
        finally { home.Delete(recursive: true); }
    }
}
