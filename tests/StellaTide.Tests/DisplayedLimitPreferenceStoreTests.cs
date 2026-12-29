using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class DisplayedLimitPreferenceStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void LoadUsesFiveHourWhenPreferenceDoesNotExist()
    {
        var store = new DisplayedLimitPreferenceStore(
            Path.Combine(_directory, "displayed-limit.txt"));

        Assert.Equal(DisplayedLimitPreference.FiveHour, store.Load());
    }

    [Theory]
    [InlineData("five-hour", DisplayedLimitPreference.FiveHour)]
    [InlineData("weekly", DisplayedLimitPreference.Weekly)]
    [InlineData("most-constrained", DisplayedLimitPreference.MostConstrained)]
    [InlineData(" WEEKLY ", DisplayedLimitPreference.Weekly)]
    [InlineData("unknown", DisplayedLimitPreference.FiveHour)]
    public void ReadsLegacyPreferenceWithoutRewritingIt(string saved, DisplayedLimitPreference expected)
    {
        var path = Path.Combine(_directory, "displayed-limit.txt");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, saved);

        Assert.Equal(expected, new DisplayedLimitPreferenceStore(path).Load());
        Assert.Equal(saved, File.ReadAllText(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
