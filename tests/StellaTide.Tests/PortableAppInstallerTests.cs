using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class PortableAppInstallerTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "StellaTide.Tests",
        Guid.NewGuid().ToString("N"));

    private string TemporaryRoot => Path.Combine(_directory, "Temp");

    private string LocalDataRoot => Path.Combine(_directory, "LocalData");

    [Theory]
    [InlineData("StellaTide.exe")]
    [InlineData("dotnet.exe")]
    public void UnbundledHostsRemainInPlaceEvenUnderATemporaryRoot(string host)
    {
        var source = Path.Combine(Directory.CreateDirectory(TemporaryRoot).FullName, host);
        File.WriteAllBytes(source, [1, 2, 3]);
        if (host == "StellaTide.exe")
            File.WriteAllBytes(Path.ChangeExtension(source, ".dll"), [4, 5, 6]);

        var installed = PortableAppInstaller.TryInstallFromTemporaryLocation(
            source, TemporaryRoot, LocalDataRoot, "1.4.0", out var path);

        Assert.False(installed);
        Assert.Equal(source, path);
        Assert.False(Directory.Exists(LocalDataRoot));
    }

    [Theory]
    [InlineData("1.4.0", "1.4.0")]
    [InlineData("1.4.0", "1.5.0")]
    [InlineData("unknown", "1.5.0")]
    public void ManagedBundleKeepsItsOriginalLocationInsideACustomTemporaryRoot(
        string folderVersion, string runningVersion)
    {
        var root = Path.Combine(LocalDataRoot, "app");
        var source = CreateExecutable(Path.Combine(root, folderVersion), [1, 2, 3]);

        var installed = PortableAppInstaller.TryInstallFromTemporaryLocation(
            source, [TemporaryRoot, _directory], LocalDataRoot, runningVersion, selfContainedBundle: true, out var path);

        Assert.False(installed);
        Assert.Equal(source, path);
        Assert.Equal(Path.GetDirectoryName(source), Assert.Single(Directory.EnumerateDirectories(root)));
        Assert.Equal(source, Assert.Single(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)));
    }

    [Theory]
    [InlineData("app/1.4.0/zip.tmp/StellaTide.exe")]
    [InlineData("app/1.4.0/Copy.exe")]
    [InlineData("app/1.4/StellaTide.exe")]
    [InlineData("app/01.4.0/StellaTide.exe")]
    [InlineData("app/1.4.0.1/StellaTide.exe")]
    [InlineData("app/zip.tmp/StellaTide.exe")]
    [InlineData("other/app/1.4.0/StellaTide.exe")]
    public void TemporaryCopiesOutsideTheManagedLayoutStillMove(string relativePath)
    {
        var source = Path.GetFullPath(relativePath, LocalDataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, [1, 2, 3]);

        var installed = PortableAppInstaller.TryInstallFromTemporaryLocation(
            source, [_directory], LocalDataRoot, "1.5.0", selfContainedBundle: true, out var path);

        Assert.True(installed);
        Assert.Equal(Path.Combine(LocalDataRoot, "app", "1.5.0", "StellaTide.exe"), path);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(path));
    }

    [Fact]
    public void TemporaryExecutableIsCopiedToVersionedPerUserLocation()
    {
        var source = CreateExecutable(Path.Combine(TemporaryRoot, "archive.zip.tmp"), [1, 2, 3]);

        var installed = InstallBundle(source, "1.4.0", out var installedPath);

        Assert.True(installed);
        Assert.Equal(
            Path.Combine(LocalDataRoot, "app", "1.4.0", "StellaTide.exe"),
            installedPath);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(installedPath));
        var license = File.ReadAllText(Path.Combine(LocalDataRoot, "app", "1.4.0", "LICENSE"));
        Assert.Contains("MIT License", license, StringComparison.Ordinal);
        Assert.Contains("Copyright (c) 2026 Ognjen Marinković", license, StringComparison.Ordinal);
        Assert.Contains("Permission is hereby granted", license, StringComparison.Ordinal);
        Assert.Contains("THE SOFTWARE IS PROVIDED", license, StringComparison.Ordinal);
    }

    [Fact]
    public void ExecutableOutsideTemporaryRootIsLeftInPlace()
    {
        var source = CreateExecutable(Path.Combine(_directory, "Portable"), [1]);

        var installed = InstallBundle(source, "1.4.0", out var installedPath);

        Assert.False(installed);
        Assert.Equal(source, installedPath);
        Assert.False(Directory.Exists(LocalDataRoot));
    }

    [Fact]
    public void ReopeningTheOriginalZipPreservesANewerInPlaceUpdateAndItsLicense()
    {
        const string originalVersion = "0.9.0";
        var source = CreateExecutable(TemporaryRoot, [1, 2, 3]);
        InstallBundle(source, originalVersion, out var originalPath);

        var newerBuild = Path.Combine(AppContext.BaseDirectory, "StellaTide.exe");
        File.Copy(newerBuild, originalPath, overwrite: true);
        var license = Path.Combine(Path.GetDirectoryName(originalPath)!, "LICENSE");
        File.WriteAllText(license, "updated license");

        var installed = InstallBundle(source, originalVersion, out var installedPath);

        Assert.True(installed);
        Assert.Equal(originalPath, installedPath);
        Assert.Equal(File.ReadAllBytes(newerBuild), File.ReadAllBytes(installedPath));
        Assert.Equal("updated license", File.ReadAllText(license));
    }

    [Fact]
    public void SameOrUnknownZipVersionStillRepairsTheInstallation()
    {
        var source = CreateExecutable(TemporaryRoot, [1, 2, 3]);
        var current = typeof(PortableAppInstaller).Assembly.GetName().Version!.ToString(3);
        foreach (var version in new[] { current, "unknown" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(LocalDataRoot, "app", version));
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "StellaTide.exe"),
                Path.Combine(folder.FullName, "StellaTide.exe"));
            var installed = InstallBundle(source, version, out var installedPath);

            Assert.True(installed);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(installedPath));
            Assert.True(File.Exists(Path.Combine(folder.FullName, "LICENSE")));
        }
    }

    [Fact]
    public void UnrelatedProductVersionDoesNotSkipLicenseRepair()
    {
        const string originalVersion = "0.9.0";
        var source = CreateExecutable(TemporaryRoot, File.ReadAllBytes(typeof(PortableAppInstallerTests).Assembly.Location));
        var folder = Directory.CreateDirectory(Path.Combine(LocalDataRoot, "app", originalVersion));
        File.Copy(source, Path.Combine(folder.FullName, "StellaTide.exe"));

        var installed = InstallBundle(source, originalVersion, out _);

        Assert.True(installed);
        Assert.True(File.Exists(Path.Combine(folder.FullName, "LICENSE")));
    }

    [Fact]
    public void RepeatedLaunchRepairsTheLicenseAndReusesIdenticalInstalledExecutable()
    {
        var source = CreateExecutable(Path.Combine(TemporaryRoot, "archive.zip.tmp"), [4, 5, 6]);
        InstallBundle(source, "1.4.0", out var firstPath);
        var originalWriteTime = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(firstPath, originalWriteTime);
        var licensePath = Path.Combine(LocalDataRoot, "app", "1.4.0", "LICENSE");
        var expectedLicense = File.ReadAllBytes(licensePath);
        File.WriteAllBytes(licensePath, new byte[expectedLicense.Length]);

        var installed = InstallBundle(source, "1.4.0", out var secondPath);

        Assert.True(installed);
        Assert.Equal(firstPath, secondPath);
        Assert.Equal(originalWriteTime, File.GetLastWriteTimeUtc(secondPath));
        Assert.Equal(expectedLicense, File.ReadAllBytes(licensePath));
    }

    // The test assembly itself is a multi-file build. Simulate only the bundle classification.
    private bool InstallBundle(string source, string version, out string path) =>
        PortableAppInstaller.TryInstallFromTemporaryLocation(
            source, [TemporaryRoot], LocalDataRoot, version, selfContainedBundle: true, out path);

    private static string CreateExecutable(string directory, byte[] content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "StellaTide.exe");
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
