using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace StellaTide.Infrastructure.Windows;

public static class PortableAppInstaller
{
    private const string ExecutableName = "StellaTide.exe";

    public static bool TryInstallFromTemporaryLocation(
        string currentExecutablePath,
        string temporaryRoot,
        string localDataDirectory,
        string version,
        out string installedExecutablePath) =>
        TryInstallFromTemporaryLocation(
            currentExecutablePath,
            [temporaryRoot],
            localDataDirectory,
            version,
            out installedExecutablePath);

    public static bool TryInstallFromTemporaryLocation(
        string currentExecutablePath,
        IReadOnlyCollection<string> temporaryRoots,
        string localDataDirectory,
        string version,
        out string installedExecutablePath) =>
        TryInstallFromTemporaryLocation(currentExecutablePath, temporaryRoots, localDataDirectory, version,
            WindowsAppHost.IsSelfContainedBundle(), out installedExecutablePath);

    internal static bool TryInstallFromTemporaryLocation(
        string currentExecutablePath,
        IReadOnlyCollection<string> temporaryRoots,
        string localDataDirectory,
        string version,
        bool selfContainedBundle,
        out string installedExecutablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExecutablePath);
        ArgumentNullException.ThrowIfNull(temporaryRoots);
        ArgumentException.ThrowIfNullOrWhiteSpace(localDataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (temporaryRoots.Count == 0)
        {
            throw new ArgumentException("At least one temporary root is required.", nameof(temporaryRoots));
        }

        if (!IsSafePathSegment(version))
        {
            throw new ArgumentException("The application version is not a safe path segment.", nameof(version));
        }

        var sourcePath = Path.GetFullPath(currentExecutablePath);
        installedExecutablePath = sourcePath;
        if (!selfContainedBundle || !temporaryRoots.Any(root => IsDescendantOf(sourcePath, root)))
        {
            return false;
        }

        var installDirectory = Path.Combine(
            Path.GetFullPath(localDataDirectory),
            "app",
            version);
        var targetPath = Path.Combine(installDirectory, ExecutableName);
        // A custom TEMP can include the managed install directory.
        if (string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // In-place updates keep the original folder so existing shortcuts still work.
        // Reopening that ZIP must preserve the newer application and its license.
        if (HasNewerInstallation(targetPath, version))
        {
            installedExecutablePath = targetPath;
            return true;
        }

        Directory.CreateDirectory(installDirectory);
        // Windows may extract only the executable when launched directly from a ZIP.
        using var license = typeof(PortableAppInstaller).Assembly.GetManifestResourceStream("StellaTide.LICENSE")
            ?? throw new IOException("The embedded StellaTide license is missing.");
        using var executable = File.OpenRead(sourcePath);
        InstallIfChanged(license, Path.Combine(installDirectory, "LICENSE"));
        InstallIfChanged(executable, targetPath);

        installedExecutablePath = targetPath;
        return true;
    }

    private static bool HasNewerInstallation(string path, string version)
    {
        if (!Version.TryParse(version, out var source) || source.Build < 0 ||
            !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        var installed = FileVersionInfo.GetVersionInfo(path);
        return installed.ProductName == "StellaTide" &&
            new Version(installed.FileMajorPart, installed.FileMinorPart, installed.FileBuildPart) > source;
    }

    private static bool IsDescendantOf(string path, string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var directoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var relativePath = Path.GetRelativePath(directoryPath, path);
        return !Path.IsPathRooted(relativePath) &&
               !string.Equals(relativePath, "..", StringComparison.Ordinal) &&
               !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool IsSafePathSegment(string value) =>
        value is not "." and not ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !value.Contains(Path.DirectorySeparatorChar) &&
        !value.Contains(Path.AltDirectorySeparatorChar);

    private static void InstallIfChanged(Stream source, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            using var target = File.OpenRead(targetPath);
            if (source.Length == target.Length &&
                SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(target)))
            {
                return;
            }

            source.Position = 0;
        }

        var temporaryPath = Path.Combine(
            Path.GetDirectoryName(targetPath)!,
            $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                source.CopyTo(output);
            }

            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
