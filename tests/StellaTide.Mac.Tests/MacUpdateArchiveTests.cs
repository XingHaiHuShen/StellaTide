using System.IO.Compression;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

public sealed class MacUpdateArchiveTests : IDisposable
{
    private const string Kit = "StellaTide-Mac/";
    private const string App = Kit + "StellaTide.app/";
    private const string Binary = "Contents/MacOS/StellaTide";
    private const string Icon = "Contents/Resources/StellaTide.icns";
    private static readonly string[] Required =
        [Binary, Icon, "Contents/Info.plist", "Contents/_CodeSignature/CodeResources"];
    private static readonly string[] Directories = [Kit, App, App + "Contents/", App + "Contents/MacOS/",
        App + "Contents/Resources/", App + "Contents/_CodeSignature/"];
    private static readonly string[] Documents =
        ["README.md", "README.zh-CN.md", "LICENSE", "DOTNET-LICENSE.txt", "THIRD-PARTY-NOTICES.txt"];
    private static readonly Version Version = new(2, 0, 0);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("StellaTide.MacArchive.");
    private string Zip => Path.Combine(_folder.FullName, MacGitHubUpdates.Package(Version));
    private string Destination => Path.Combine(_folder.FullName, "StellaTide.app");

    public void Dispose() => _folder.Delete(recursive: true);

    private static void Add(ZipArchive archive, string name, int mode = 0x81a4, int length = 8)
    {
        var entry = archive.CreateEntry(name);
        entry.ExternalAttributes = mode << 16;
        using var output = entry.Open();
        output.Write(new byte[length]);
    }

    private UpdateRelease Package(Action<ZipArchive>? customize = null, string? omit = null)
    {
        using (var archive = ZipFile.Open(Zip, ZipArchiveMode.Create))
        {
            foreach (var path in Required)
                if (path != omit) Add(archive, App + path, path == Binary ? 0x81ed : 0x81a4);
            customize?.Invoke(archive);
        }
        var bytes = File.ReadAllBytes(Zip);
        return new(Version, "", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            new Uri("https://example.invalid/mac.zip"));
    }

    private void Reject(UpdateRelease release)
    {
        Assert.Throws<InvalidDataException>(() => MacUpdateArchive.VerifyDownload(Zip, release, default));
        Assert.Throws<InvalidDataException>(() => MacUpdateArchive.Extract(Zip, release, Destination, default));
        Assert.False(Path.Exists(Destination));
    }

    [Theory]
    [InlineData(0, "StellaTide-Mac-Preview/", false)]
    [InlineData(0, "StellaTide-Mac/", false)]
    [InlineData(2, "StellaTide-Mac-Preview/", false)]
    [InlineData(2, "StellaTide-Mac/", true)]
    public void StablePackagesRequireBothTheStableVersionAndExactRoot(int major, string root, bool accepted)
    {
        var version = major == 0 ? new Version(0, 6, 2) : Version;
        var path = Path.Combine(_folder.FullName, MacGitHubUpdates.Package(version));
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var file in Required)
                Add(archive, root + "StellaTide.app/" + file, file == Binary ? 0x81ed : 0x81a4);
        }
        var bytes = File.ReadAllBytes(path);
        var release = new UpdateRelease(version, "", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)),
            new Uri("https://example.invalid/mac.zip"));
        if (accepted)
        {
            MacUpdateArchive.VerifyDownload(path, release, default);
            MacUpdateArchive.Extract(path, release, Destination, default);
            Assert.True(File.Exists(Path.Combine(Destination, Binary)));
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => MacUpdateArchive.VerifyDownload(path, release, default));
            Assert.Throws<InvalidDataException>(() => MacUpdateArchive.Extract(path, release, Destination, default));
            Assert.False(Path.Exists(Destination));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyFourFilesAreInstalledEvenWithOuterDocuments(bool duplicateDownload)
    {
        var release = Package(archive =>
        {
            foreach (var directory in Directories) Add(archive, directory, 0x41ed, 0);
            foreach (var name in Documents) Add(archive, Kit + name);
        });
        string path = duplicateDownload ? $"{Zip[..^4]}-{Path.GetRandomFileName()[..8]}.zip" : Zip;
        if (duplicateDownload) File.Move(Zip, path);
        MacUpdateArchive.VerifyDownload(path, release, default);
        Assert.False(Path.Exists(Destination));
        MacUpdateArchive.Extract(path, release, Destination, default);
        Assert.Equal(2, _folder.GetFileSystemInfos().Length);
        Assert.Equal(4, Directory.GetFiles(Destination, "*", SearchOption.AllDirectories).Length);
        foreach (var file in Required)
        {
            var extracted = Path.Combine(Destination, file);
            Assert.Equal(new byte[8], File.ReadAllBytes(extracted));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(file == Binary ? 0x1ed : 0x1a4, (int)File.GetUnixFileMode(extracted));
        }
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData(App + "Contents/../outside")]
    [InlineData(App + "Contents/MacOS/other")]
    [InlineData(App + "Contents/MacOS/stellatide")]
    [InlineData(App + "Contents\\MacOS\\StellaTide")]
    [InlineData(App + Binary)]
    [InlineData("/StellaTide.app/Contents/Info.plist")]
    public void RefusesUnknownOrDuplicatePaths(string extra) => Reject(Package(a => Add(a, extra)));

    [Theory]
    [InlineData(0xa1ff, 8)] // symlink
    [InlineData(0x41ed, 0)] // directory in place of a file
    [InlineData(0x11a4, 8)] // FIFO
    [InlineData(0x81a4, 0)]
    [InlineData(0x81a4, 2 * 1024 * 1024 + 1)]
    public void RejectsInvalidTypesAndOversizedResources(int mode, int size) =>
        Reject(Package(a => Add(a, App + Icon, mode, size), omit: Icon));

    [Fact]
    public void RequiresEverySignedComponent() => Reject(Package(omit: "Contents/_CodeSignature/CodeResources"));

    [Fact]
    public void RejectsLinksEvenInDirectoriesNotCopiedToTheApp() =>
        Reject(Package(a => Add(a, App + "Contents/", 0xa1ff)));

    [Fact]
    public void RechecksTheDownloadAtInstallTime()
    {
        var release = Package();
        Reject(release with { Size = release.Size + 1 });
        Reject(release with { Size = 256L * 1024 * 1024 + 1 });
        Reject(release with { Sha256 = "invalid" });
        Reject(release with { Version = new Version(2, 0, 1) });
        MacUpdateArchive.VerifyDownload(Zip, release, default);
        var replaced = File.ReadAllBytes(Zip);
        replaced[10] ^= 1;
        File.WriteAllBytes(Zip, replaced);
        Reject(release);
    }

    [Fact]
    public void DoesNotWriteAfterCancellationOrIntoAnExistingBundle()
    {
        var release = Package();
        Assert.Throws<OperationCanceledException>(() =>
            MacUpdateArchive.Extract(Zip, release, Destination, new CancellationToken(true)));
        Assert.False(Path.Exists(Destination));
        Directory.CreateDirectory(Destination);
        Assert.Throws<IOException>(() => MacUpdateArchive.Extract(Zip, release, Destination, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Destination));
    }

    private sealed class UnixSymlinkFactAttribute : FactAttribute
    {
        public UnixSymlinkFactAttribute()
        {
            if (OperatingSystem.IsWindows()) Skip = "Creating symbolic links may require privileges on Windows.";
        }
    }

    [UnixSymlinkFact]
    public void RejectsAnInputLinkToTheOriginalPackage()
    {
        var release = Package();
        File.Move(Zip, Zip + ".original");
        File.CreateSymbolicLink(Zip, Zip + ".original");
        Reject(release);
    }
}
