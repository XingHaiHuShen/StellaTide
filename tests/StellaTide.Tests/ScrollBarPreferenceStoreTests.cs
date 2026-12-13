using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class ScrollBarPreferenceStoreTests
{
    [Fact]
    public void ScrollBarsDefaultToAutomaticAndPersistBothChoices()
    {
        var path = Path.Combine(Path.GetTempPath(), $"StellaTide.ScrollBars.{Guid.NewGuid():N}.txt");
        try
        {
            var store = new ScrollBarPreferenceStore(path);
            Assert.False(store.LoadHidden());
            store.SaveHidden(true);
            Assert.True(new ScrollBarPreferenceStore(path).LoadHidden());
            store.SaveHidden(false);
            Assert.False(new ScrollBarPreferenceStore(path).LoadHidden());
            File.WriteAllText(path, "invalid");
            Assert.False(store.LoadHidden());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
