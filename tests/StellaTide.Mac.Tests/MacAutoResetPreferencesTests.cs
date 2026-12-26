using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacAutoResetPreferencesTests : IDisposable
{
    private static readonly string First = new('A', 64);
    private static readonly string Other = new('B', 64);
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("stellatide-reset-preferences-");
    private string Folder => Path.Combine(MacBundleVerifierCheck.PhysicalPath(_home.FullName), "Resets");
    private MacResetFiles Open() => Assert.IsType<MacResetFiles>(MacResetFiles.TryOpen(Folder));

    [Fact]
    public void OnlyExplicitAccountFingerprintsSurviveAndTheLedgerIsIndependent()
    {
        using (var files = Open())
        {
            var preferences = new MacAutoResetPreferences(files);
            Assert.False(preferences.IsEnabled(First));
            Assert.False(preferences.TrySetEnabled("raw-account", true));
            Assert.False(preferences.TrySetEnabled(new string('a', 64), true));
            Assert.Empty(Directory.EnumerateFiles(Folder));
            files.WriteAttempts("[]");
            Assert.True(preferences.TrySetEnabled(First, true));
            Assert.True(preferences.TrySetEnabled(Other, true));
            Assert.True(preferences.TrySetEnabled(First, false));
            Assert.Equal("[]", files.ReadAttempts());
            Assert.Equal($"[\"{Other}\"]", files.ReadAccounts(revoked: false));
            Assert.Null(files.ReadAccounts(revoked: true));
        }
        using var reopened = Open();
        var restored = new MacAutoResetPreferences(reopened);
        Assert.False(restored.IsEnabled(First));
        Assert.True(restored.IsEnabled(Other));
        reopened.Dispose();
        Assert.Null(restored.IsEnabled(Other));
        Assert.False(restored.TrySetEnabled(Other, true));
    }

    [Theory]
    [InlineData(true, "null")]
    [InlineData(true, "[null]")]
    [InlineData(false, "not json")]
    [InlineData(false, "[\"raw-account\"]")]
    public void CorruptFilesCannotAuthorizeOrBeSilentlyOverwritten(bool revoked, string invalid)
    {
        using var files = Open();
        var preferences = new MacAutoResetPreferences(files);
        Assert.True(preferences.TrySetEnabled(First, true));
        files.WriteAccounts(revoked, invalid);
        Assert.Null(preferences.IsEnabled(First));
        Assert.False(preferences.TrySetEnabled(Other, true));
        Assert.False(preferences.TrySetEnabled(First, false));
        Assert.Equal(invalid, files.ReadAccounts(revoked));
    }

    [Fact]
    public void FailedRemovalLeavesAVetoForOnlyThatAccountUntilTheGrantCanBeCleared()
    {
        using (var files = Open())
        {
            var preferences = new MacAutoResetPreferences(files);
            Assert.True(preferences.TrySetEnabled(First, true));
            Assert.True(preferences.TrySetEnabled(Other, true));
            // Simulate an inaccessible preference file without changing real directory permissions.
            var grants = Assert.Single(Directory.GetFiles(Folder));
            var backup = grants + ".saved";
            File.Move(grants, backup);
            Directory.CreateDirectory(grants);
            Assert.Null(preferences.IsEnabled(First));
            Assert.False(preferences.TrySetEnabled(First, false));
            Directory.Delete(grants);
            File.Move(backup, grants);
            if (!OperatingSystem.IsWindows())
            {
                foreach (var path in Directory.GetFiles(Folder))
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
        }
        using var reopened = Open();
        var restored = new MacAutoResetPreferences(reopened);
        Assert.False(restored.IsEnabled(First));
        Assert.True(restored.IsEnabled(Other));
        Assert.False(restored.TrySetEnabled(First, true));
        Assert.True(restored.TrySetEnabled(First, false));
        Assert.False(restored.IsEnabled(First));
        Assert.True(restored.TrySetEnabled(First, true));
        Assert.True(restored.IsEnabled(First));
        Assert.True(restored.IsEnabled(Other));
    }

    public void Dispose() => _home.Delete(recursive: true);
}
