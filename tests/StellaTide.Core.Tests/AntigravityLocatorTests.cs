using System.Security;
using System.Security.Cryptography;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Tests;

public sealed class AntigravityLocatorTests
{
    private static string Root => OperatingSystem.IsWindows() ? @"C:\tools" : "/tools";
    private static string Name => OperatingSystem.IsWindows() ? "agy.exe" : "agy";

    [Fact]
    public void ExplicitSelectionIsExclusiveEvenIfMissingOrUntrusted()
    {
        var path = Path.Combine(Root, "Sample App.app", "Contents", "Resources", Name);
        static IEnumerable<string> UnexpectedSearch() => throw new InvalidOperationException();
        using var selected = AntigravityLocator.Locate(path, Name, UnexpectedSearch,
            (candidate, _) => new(candidate), default);
        Assert.Equal(path, selected.Path);
        var missing = Assert.Throws<FileNotFoundException>(() => AntigravityLocator.Locate(
            path, Name, UnexpectedSearch, (_, _) => throw new FileNotFoundException(path), default).Dispose());
        Assert.DoesNotContain(path, missing.Message, StringComparison.Ordinal);
        Assert.Throws<SecurityException>(() => AntigravityLocator.Locate(
            path, Name, UnexpectedSearch, (_, _) => null, default).Dispose());
        Assert.Throws<SecurityException>(() => AntigravityLocator.Locate(
            path, Name, UnexpectedSearch, (_, _) => throw new SecurityException(), default).Dispose());
    }

    [Fact]
    public void DiscoveryTriesDefaultFirstAndSkipsUnsafeMissingAndDuplicateEntries()
    {
        string first = Path.Combine(Root, "default"), redirected = Path.Combine(Root, "link"),
            missing = Path.Combine(Root, "missing"), good = Path.Combine(Root, "valid");
        List<string> visited = [];
        using var tool = AntigravityLocator.Locate(null, Name,
            () => [first, "", ".", "relative", first, Path.Combine(Root, ".."), redirected, missing, good, Root],
            (path, _) =>
            {
                var directory = Path.GetDirectoryName(path)!;
                visited.Add(directory);
                if (directory == first) throw new SecurityException();
                if (directory == redirected) return null;
                if (directory == missing) throw new FileNotFoundException();
                return new(path);
            }, default);
        Assert.Equal(Path.Combine(good, Name), tool.Path);
        Assert.Equal([first, redirected, missing, good], visited);
    }

    [Fact]
    public void MissingSearchResultsDoNotHideAnUntrustedFile()
    {
        Assert.Throws<SecurityException>(() => AntigravityLocator.Locate(null, Name,
            () => [Root, Path.Combine(Root, "empty")], (path, _) =>
                Path.GetDirectoryName(path) == Root ? throw new UnauthorizedAccessException() :
                    throw new DirectoryNotFoundException(), default).Dispose());
        Assert.Throws<FileNotFoundException>(() => AntigravityLocator.Locate(null, Name,
            () => [Root], (_, _) => throw new DirectoryNotFoundException(), default).Dispose());
    }

    [Fact]
    public void InvalidPathsNeverReachTheFileSystem()
    {
        string[] invalid = ["", Name, Path.Combine(Root, "fake"), Path.Combine(Root, ".", Name),
            Path.Combine(Root, "hidden\n", Name), Path.Combine(Root, "..", Name),
            "//server/share/" + Name, @"\\server\share\agy.exe", @"\\?\C:\agy.exe", @"C:\dir:stream\agy.exe"];
        foreach (var candidate in invalid)
            Assert.Throws<SecurityException>(() => AntigravityLocator.Locate(candidate, Name, () => [],
                (_, _) => throw new InvalidOperationException(), default).Dispose());
    }

    [Fact]
    public void DirectoryInspectionStopsAtFirstUnsafeParent()
    {
        List<string> visited = [];
        Assert.False(AntigravityLocator.CheckDirectories(Path.Combine(Root, "inner", Name), directory =>
        {
            visited.Add(directory);
            return directory != Root;
        }));
        Assert.Equal([Path.GetPathRoot(Root)!, Root], visited);
    }

    [Fact]
    public void CancellationPrecedesEnvironmentAndFileAccess()
    {
        Assert.Throws<OperationCanceledException>(() => AntigravityLocator.Locate(null, Name,
            () => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(),
            new CancellationToken(canceled: true)).Dispose());
    }

    [Fact]
    public void DigestCoversEveryByteOfTheOpenFileAndDetectsSameSizeChanges()
    {
        var path = Path.GetTempFileName();
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
            FileOptions.DeleteOnClose);
        var bytes = new byte[128 * 1024 + 1];
        RandomAccess.Write(file, bytes, 0);
        var expected = Convert.ToHexStringLower(SHA512.HashData(bytes));
        AntigravityLocator.VerifyDigest(file, bytes.Length, expected, default);
        Assert.Throws<SecurityException>(() => AntigravityLocator.VerifyDigest(file, bytes.Length + 1, expected, default));
        RandomAccess.Write(file, "!"u8, bytes.Length - 1);
        Assert.Throws<SecurityException>(() => AntigravityLocator.VerifyDigest(file, bytes.Length, expected, default));
        Assert.Throws<OperationCanceledException>(() => AntigravityLocator.VerifyDigest(
            file, bytes.Length, expected, new CancellationToken(canceled: true)));
    }
}
