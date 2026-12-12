using CodexUsageWidget.Infrastructure.Settings;

namespace CodexUsageWidget.Tests;

public sealed class DetailedViewSectionsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "CodexUsageWidget.Tests",
        Guid.NewGuid().ToString("N"));

    private string PreferencePath => Path.Combine(_directory, "detail-modules.txt");

    [Fact]
    public void LoadEnablesAllSectionsWhenPreferenceIsMissing()
    {
        var store = new DetailedViewSectionsStore(PreferencePath);

        Assert.Equal(DetailedViewSections.All, store.Load());
    }

    [Theory]
    [InlineData("n/a")]
    [InlineData("-1")]
    public void LoadEnablesAllSectionsWhenPreferenceIsInvalid(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PreferencePath, content);

        Assert.Equal(DetailedViewSections.All, new DetailedViewSectionsStore(PreferencePath).Load());
    }

    [Fact]
    public void LoadIgnoresDisabledBitsForModulesUnknownToThisBuild()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(PreferencePath, "9");

        Assert.Equal(
            DetailedViewSections.CreditsAndLimits | DetailedViewSections.TokenActivity,
            new DetailedViewSectionsStore(PreferencePath).Load());
    }

    [Theory]
    [InlineData(DetailedViewSections.None, "7")]
    [InlineData(DetailedViewSections.Overview | DetailedViewSections.TokenActivity, "2")]
    [InlineData(DetailedViewSections.All, "0")]
    public void SaveReplacesTheDisabledMaskAndRestoresTheSelection(
        DetailedViewSections enabledSections,
        string disabledMask)
    {
        var store = new DetailedViewSectionsStore(PreferencePath);
        store.Save(DetailedViewSections.CreditsAndLimits);

        store.Save(enabledSections);

        Assert.Equal(disabledMask, File.ReadAllText(PreferencePath));
        Assert.Equal(enabledSections, new DetailedViewSectionsStore(PreferencePath).Load());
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
