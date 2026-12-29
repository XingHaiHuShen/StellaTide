using StellaTide.Application.Plugins;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class DetailedViewSectionsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    private string PreferencePath => Path.Combine(_directory, "detail-modules.txt");

    [Fact]
    public void LoadUsesDefaultsWhenPreferenceIsMissing()
    {
        var store = new DetailedViewSectionsStore(PreferencePath);

        Assert.Equal(default(PluginSelection), store.Load());
        Assert.False(store.Load().IsEnabled(PluginOption.UsageAnalysis.Id));
    }

    [Theory]
    [InlineData("n/a")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    public void LoadUsesDefaultsWhenPreferenceIsInvalid(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PreferencePath, content);

        Assert.Equal(default(PluginSelection), new DetailedViewSectionsStore(PreferencePath).Load());
    }

    [Fact]
    public void EditingAKnownPluginPreservesUnknownDisabledBits()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PreferencePath, "17");
        var store = new DetailedViewSectionsStore(PreferencePath);
        var selection = store.Load();

        Assert.False(selection.IsEnabled(1));
        Assert.True(selection.IsEnabled(2));
        Assert.True(selection.IsEnabled(4));

        Assert.True(store.TrySave(selection.WithEnabled(1, true).WithEnabled(2, false)));

        Assert.Equal("18", File.ReadAllText(PreferencePath));
        Assert.False(store.Load().IsEnabled(16));
    }

    [Fact]
    public void AllDisabledMaskDoesNotStartAnalysisUntilExplicitlySelected()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PreferencePath, "7");
        var selection = new DetailedViewSectionsStore(PreferencePath).Load();

        Assert.False(selection.IsEnabled(1));
        Assert.False(selection.IsEnabled(2));
        Assert.False(selection.IsEnabled(4));
        Assert.False(selection.IsEnabled(8));
        var store = new DetailedViewSectionsStore(PreferencePath);
        Assert.True(store.TrySave(selection.WithEnabled(8, true)));
        Assert.True(store.Load().IsEnabled(8));
        Assert.False(store.Load().IsEnabled(4));
        Assert.Equal("15", File.ReadAllText(PreferencePath));
    }

    [Fact]
    public void LockedPreferenceRetriesOnlyTheMostRecentSelection()
    {
        var store = new DetailedViewSectionsStore(PreferencePath);
        var enabled = new PluginSelection(16 | 8);
        Assert.True(store.TrySave(enabled));
        var session = new WindowsModuleSelection(store);
        var disabled = enabled.WithEnabled(PluginOption.UsageAnalysis.Id, false);
        var latest = disabled.WithEnabled(PluginOption.TokenActivity.Id, false);

        using (File.Open(PreferencePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(store.TrySave(disabled));
            session.Select(disabled);
            Assert.True(session.SaveFailed);
            Assert.Equal(disabled, session.Current);
            session.Select(latest);
            Assert.False(session.RetrySave());
            Assert.Equal(latest, session.Current);
            Assert.Equal(enabled, store.Load());
            Assert.Single(Directory.EnumerateFiles(_directory));
        }

        Assert.True(session.RetrySave());
        Assert.False(session.SaveFailed);
        Assert.Equal(latest, new WindowsModuleSelection(new(PreferencePath)).Current);
    }

    [Fact]
    public void ExitWithoutAnyPendingSaveLeavesMissingPreferencesAlone()
    {
        var session = new WindowsModuleSelection(new(PreferencePath));
        Assert.True(session.RetrySave());
        Assert.False(File.Exists(PreferencePath));
    }

    [Theory]
    [InlineData(7, "7")]
    [InlineData(2, "2")]
    [InlineData(0, "0")]
    [InlineData(int.MaxValue, "2147483647")]
    public void SaveReplacesTheDisabledMaskAndRestoresTheSelection(
        int disabledMask,
        string expectedContent)
    {
        var store = new DetailedViewSectionsStore(PreferencePath);
        Assert.True(store.TrySave(new PluginSelection(5)));

        var selection = new PluginSelection(disabledMask);
        Assert.True(store.TrySave(selection));

        Assert.Equal(expectedContent, File.ReadAllText(PreferencePath));
        Assert.Equal(selection, new DetailedViewSectionsStore(PreferencePath).Load());
        Assert.Single(Directory.EnumerateFiles(_directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            File.Delete(PreferencePath);
            Directory.Delete(_directory);
        }
    }
}
