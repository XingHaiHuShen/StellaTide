using StellaTide.Application;
using StellaTide.Application.Plugins;
using StellaTide.Infrastructure;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class LegacyPreferenceMigrationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("StellaTide.Tests.Migration.");
    private string Legacy => Path.Combine(_root.FullName, "CodexUsageWidget");
    private string Target => Path.Combine(_root.FullName, "StellaTide");

    [Fact]
    public void LegacyDirectoryRemainsSeparateFromStellaTide()
    {
        Assert.Equal("CodexUsageWidget", Path.GetFileName(AppPaths.LegacyDataDirectory));
        Assert.Equal("StellaTide", Path.GetFileName(AppPaths.LocalDataDirectory));
        Assert.NotEqual(AppPaths.LegacyPendingResetFile, AppPaths.PendingRateLimitResetAttemptFile);
    }

    [Fact]
    public void ImportsOnlyTheEightPreferencesAndLeavesOriginalsIntact()
    {
        Directory.CreateDirectory(Legacy);
        var preferences = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["display-mode.txt"] = "taskbar",
            ["widget-density.txt"] = "detailed",
            ["displayed-limit.txt"] = "most-constrained",
            ["theme.txt"] = "dark",
            ["language.txt"] = "simplified-chinese",
            ["time-format.txt"] = "24-hour",
            ["accent-palette.txt"] = "emerald",
            ["detail-modules.txt"] = "7"
        };
        foreach (var (name, value) in preferences)
        {
            File.WriteAllText(Path.Combine(Legacy, name), value);
        }

        File.WriteAllText(Path.Combine(Legacy, "pending-rate-limit-reset.json"), "[]");
        File.WriteAllText(Path.Combine(Legacy, "hooks.json"), "{}");
        File.WriteAllText(Path.Combine(Legacy, "startup.txt"), "enabled");
        Directory.CreateDirectory(Path.Combine(Legacy, "logs"));
        Directory.CreateDirectory(Path.Combine(Legacy, "activity-state"));

        LegacyPreferenceMigration.ImportOnce(Legacy, Target);

        foreach (var (name, value) in preferences)
        {
            Assert.Equal(value, File.ReadAllText(Path.Combine(Target, name)));
            Assert.Equal(value, File.ReadAllText(Path.Combine(Legacy, name)));
        }

        Assert.Equal(
            new PluginSelection(7),
            new DetailedViewSectionsStore(Path.Combine(Target, "detail-modules.txt")).Load());
        Assert.False(Path.Exists(Path.Combine(Target, "pending-rate-limit-reset.json")));
        Assert.False(Path.Exists(Path.Combine(Target, "hooks.json")));
        Assert.False(Path.Exists(Path.Combine(Target, "startup.txt")));
        Assert.Empty(Directory.EnumerateDirectories(Target));
        Assert.Empty(Directory.EnumerateFiles(Target, "*.tmp"));
    }

    [Fact]
    public void PreservesExistingSettingsAndDoesNotSynchronizeOnSubsequentLaunches()
    {
        Directory.CreateDirectory(Legacy);
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "theme.txt"), "light");
        File.WriteAllText(Path.Combine(Legacy, "theme.txt"), "dark");
        File.WriteAllText(Path.Combine(Legacy, "language.txt"), "english");
        LegacyPreferenceMigration.ImportOnce(Legacy, Target);

        File.WriteAllText(Path.Combine(Legacy, "language.txt"), "simplified-chinese");
        File.WriteAllText(Path.Combine(Legacy, "widget-density.txt"), "compact");
        LegacyPreferenceMigration.ImportOnce(Legacy, Target);

        Assert.Equal("light", File.ReadAllText(Path.Combine(Target, "theme.txt")));
        Assert.Equal("english", File.ReadAllText(Path.Combine(Target, "language.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "widget-density.txt")));
    }

    [Fact]
    public void FreshInstallDoesNotReadPreferencesCreatedLaterByAnotherApp()
    {
        LegacyPreferenceMigration.ImportOnce(Legacy, Target);
        Assert.False(Directory.Exists(Legacy));

        Directory.CreateDirectory(Legacy);
        File.WriteAllText(Path.Combine(Legacy, "theme.txt"), "dark");
        LegacyPreferenceMigration.ImportOnce(Legacy, Target);

        Assert.False(Path.Exists(Path.Combine(Target, "theme.txt")));
    }

    [Fact]
    public void StartupImportsLanguageOnlyAfterItCanReadTheSavedSourceChoice()
    {
        Directory.CreateDirectory(Legacy);
        File.WriteAllText(Path.Combine(Legacy, "language.txt"), "simplified-chinese");
        var sources = new SourcePreferenceStore(Target);
        Assert.True(sources.TrySave(SourcePreferences.NewInstall));
        var language = Path.Combine(Target, "language.txt");
        using (File.Open(Path.Combine(Target, "data-sources.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal((SourcePreferences.NewInstall, true), sources.LoadForStartup(true, Legacy));
            Assert.False(File.Exists(language));
        }

        Assert.Equal((SourcePreferences.NewInstall, false), sources.LoadForStartup(true, Legacy));
        Assert.Equal(LanguagePreference.SimplifiedChinese, new LanguagePreferenceStore(language).Load());
    }

    [Fact]
    public void UnavailableTargetAndLockedPreferenceDoNotBlockStartupOrLoseRetry()
    {
        Directory.CreateDirectory(Legacy);
        var blockedTarget = Path.Combine(_root.FullName, "blocked");
        File.WriteAllText(blockedTarget, "existing");
        LegacyPreferenceMigration.ImportOnce(Legacy, blockedTarget);
        Assert.Equal("existing", File.ReadAllText(blockedTarget));

        var theme = Path.Combine(Legacy, "theme.txt");
        File.WriteAllText(theme, "light");
        File.WriteAllText(Path.Combine(Legacy, "language.txt"), "system");
        using (File.Open(theme, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            LegacyPreferenceMigration.ImportOnce(Legacy, Target);
            Assert.False(Path.Exists(Path.Combine(Target, "theme.txt")));
            Assert.Equal("system", File.ReadAllText(Path.Combine(Target, "language.txt")));
        }

        File.WriteAllText(Path.Combine(Target, "language.txt"), "english");
        LegacyPreferenceMigration.ImportOnce(Legacy, Target);
        Assert.Equal("light", File.ReadAllText(Path.Combine(Target, "theme.txt")));
        Assert.Equal("english", File.ReadAllText(Path.Combine(Target, "language.txt")));
    }

    [Fact]
    public void SkipsDirectoriesOversizedOrMalformedValuesAndLinkedFiles()
    {
        Directory.CreateDirectory(Legacy);
        Directory.CreateDirectory(Path.Combine(Legacy, "language.txt"));
        File.WriteAllText(Path.Combine(Legacy, "accent-palette.txt"), new string(' ', 400) + "pink");
        File.WriteAllText(Path.Combine(Legacy, "detail-modules.txt"), "-1");
        File.WriteAllText(Path.Combine(Legacy, "time-format.txt"), "unknown");
        File.WriteAllText(Path.Combine(Legacy, "widget-density.txt"), "compact");
        var other = Path.Combine(_root.FullName, "other.txt");
        File.WriteAllText(other, "dark");
        try
        {
            File.CreateSymbolicLink(Path.Combine(Legacy, "theme.txt"), other);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex.HResult & 0xffff) == 1314)
        {
            // Windows may require Developer Mode for unprivileged symbolic links.
        }

        LegacyPreferenceMigration.ImportOnce(Legacy, Target);

        Assert.Equal("compact", File.ReadAllText(Path.Combine(Target, "widget-density.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "language.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "accent-palette.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "time-format.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "detail-modules.txt")));
        Assert.False(Path.Exists(Path.Combine(Target, "theme.txt")));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
