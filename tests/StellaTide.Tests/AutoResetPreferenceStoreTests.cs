using StellaTide.Infrastructure.Settings;

namespace StellaTide.Tests;

public sealed class AutoResetPreferenceStoreTests : IDisposable
{
    private static readonly string First = new('A', 64);
    private static readonly string Second = new('B', 64);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "StellaTide.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void OnlyOptedInFingerprintsSurviveRestartAndMalformedContentIsIgnored()
    {
        var path = Path.Combine(_directory, "accounts.txt");
        var store = new AutoResetPreferenceStore(path);
        Assert.False(store.IsEnabled(First));
        Assert.False(store.TrySetEnabled("raw-account-id", true));
        Assert.False(File.Exists(path));

        Assert.True(store.TrySetEnabled(First, true));
        var reopened = new AutoResetPreferenceStore(path);
        Assert.True(reopened.IsEnabled(First));
        Assert.False(reopened.IsEnabled(Second));
        Assert.True(reopened.TrySetEnabled(Second, true));
        Assert.True(reopened.TrySetEnabled(First, false));
        Assert.Equal(Second, Assert.Single(File.ReadAllLines(path)));

        File.AppendAllText(path, "incomplete");
        Assert.False(store.IsEnabled(Second));
    }

    [Fact]
    public void FailedPersistenceIsReported()
    {
        Directory.CreateDirectory(_directory);
        var blocked = Path.Combine(_directory, "blocked");
        File.WriteAllText(blocked, "already a file");
        var store = new AutoResetPreferenceStore(Path.Combine(blocked, "accounts.txt"));
        Assert.False(store.TrySetEnabled(First, true));
        Assert.False(store.TryClearGrants());
        Assert.False(store.IsEnabled(First));
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public void ClearingGrantsReplacesTheEntireListOrReportsFailureWithoutPartialRevocation(FileShare share)
    {
        var path = Path.Combine(_directory, "accounts.txt");
        var store = new AutoResetPreferenceStore(path);
        Assert.True(store.TrySetEnabled(First, true));
        Assert.True(store.TrySetEnabled(Second, true));
        var original = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, share))
        {
            Assert.False(store.TryClearGrants());
        }
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_directory));

        Assert.True(store.TryClearGrants());
        Assert.True(store.TryClearGrants());
        var reopened = new AutoResetPreferenceStore(path);
        Assert.False(reopened.IsEnabled(First));
        Assert.False(reopened.IsEnabled(Second));
        Assert.Empty(File.ReadAllLines(path));
    }

    [Theory]
    [InlineData(FileShare.Read)]
    [InlineData(FileShare.None)]
    public void StartupLockCannotRestoreTheOldGrantWhenTheFileIsReleased(FileShare share)
    {
        var path = Path.Combine(_directory, "accounts.txt");
        var store = new AutoResetPreferenceStore(path);
        Assert.True(store.TrySetEnabled(First, true));
        Assert.True(store.TrySetEnabled(Second, true));
        using (File.Open(path, FileMode.Open, FileAccess.Read, share))
        {
            Assert.Equal(share == FileShare.Read ? true : (bool?)null, store.IsEnabled(First));
            Assert.False(store.TrySetEnabled(First, false));
        }

        var reopened = new AutoResetPreferenceStore(path);
        Assert.False(reopened.IsEnabled(First));
        Assert.True(reopened.IsEnabled(Second));
        Assert.True(reopened.TrySetEnabled(First, false));
        Assert.Equal(Second, Assert.Single(File.ReadAllLines(path)));
        Assert.Single(Directory.GetFiles(_directory));
        Assert.True(reopened.TrySetEnabled(First, true));
        Assert.True(new AutoResetPreferenceStore(path).IsEnabled(First));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
