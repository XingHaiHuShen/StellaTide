using System.Security;
using StellaTide.Infrastructure.Antigravity;
using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class WindowsAntigravityLocatorTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("stellatide-agy-win-");

    [Fact]
    public void MissingSelectedToolAndRenamedImpostorHaveDifferentErrors()
    {
        var path = Path.Combine(_temp.FullName, "agy.exe");
        Assert.Throws<FileNotFoundException>(() => WindowsAntigravityLocator.Locate(path, default).Dispose());
        File.WriteAllText(path, "not an executable");
        Assert.Throws<SecurityException>(() => WindowsAntigravityLocator.Locate(path, default).Dispose());
        // A failed verification must release the read lease.
        using var exclusive = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.False(exclusive.IsInvalid);
    }

    [Fact]
    public void IdentityBelongsToTheOpenFileEvenWhenContentsMatch()
    {
        var original = Path.Combine(_temp.FullName, "agy.exe");
        var copy = Path.Combine(_temp.FullName, "copy.exe");
        File.WriteAllText(original, "synthetic");
        File.Copy(original, copy);
        using var first = File.OpenHandle(original);
        using var second = File.OpenHandle(original);
        using var other = File.OpenHandle(copy);
        Assert.Equal(WindowsFileIdentity.Read(first), WindowsFileIdentity.Read(second));
        Assert.NotEqual(WindowsFileIdentity.Read(first), WindowsFileIdentity.Read(other));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
