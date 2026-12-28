using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;
using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Infrastructure;

internal static class MacUpdateArchive
{
    private const string App = "StellaTide.app/";
    private const UnixFileMode Regular = UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode Executable = Regular | UnixFileMode.UserExecute |
        UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    internal static void VerifyDownload(string zipPath, UpdateRelease release, CancellationToken cancellationToken)
    {
        using var archive = ReadArchive(zipPath, release, cancellationToken);
        CheckEntries(archive, release.Version);
    }

    internal static void Extract(string zipPath, UpdateRelease release, string destinationApp,
        CancellationToken cancellationToken)
    {
        using var archive = ReadArchive(zipPath, release, cancellationToken);
        var root = CheckEntries(archive, release.Version);
        // The caller owns a fresh private staging directory on the installation volume.
        // Only fixed bundle paths are materialized. No entry supplies a destination name or permissions.
        if (!Path.IsPathFullyQualified(destinationApp) || Path.GetFullPath(destinationApp) != destinationApp ||
            Path.GetFileName(destinationApp) != "StellaTide.app" || Path.Exists(destinationApp) ||
            (File.GetAttributes(Path.GetDirectoryName(destinationApp)!) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Expected a new application in a private staging directory.");

        foreach (var name in MacBundleVerifier.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(destinationApp, name);
            var parent = Path.GetDirectoryName(path)!;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(parent);
            else Directory.CreateDirectory(parent, Executable);
            WriteFile(archive.GetEntry(root + App + name)!, path, name == MacBundleVerifier.Executable, cancellationToken);
        }
    }

    private static ZipArchive ReadArchive(string path, UpdateRelease release, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var expected = MacGitHubUpdates.Package(release.Version);
        var name = Path.GetFileName(path);
        // The downloader adds an eight-character suffix if the original filename was occupied.
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path ||
            (name != expected && !(name.Length == expected.Length + 9 &&
                name.StartsWith(expected[..^4] + "-", StringComparison.Ordinal) &&
                name.EndsWith(".zip", StringComparison.Ordinal) && name[^12..^4].All(char.IsAsciiLetterOrDigit))) ||
            release.Size is < 22 or > UpdatePackageDownloader.MaximumPackageBytes ||
            release.Sha256.Length != SHA256.HashSizeInBytes * 2 || !release.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Unexpected Mac download.");

        // Reads on Unix need not exclude concurrent writes. Only parse the exact bytes we hashed.
        byte[] data;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Expected a regular download.");
            using var file = OpenDownload(path);
            if (file.Length != release.Size) throw new InvalidDataException("Unexpected Mac ZIP size.");
            data = new byte[(int)release.Size];
            for (var offset = 0; offset < data.Length;)
            {
                token.ThrowIfCancellationRequested();
                var count = file.Read(data.AsSpan(offset, Math.Min(65536, data.Length - offset)));
                if (count == 0) throw new InvalidDataException("Incomplete Mac ZIP.");
                offset += count;
            }
            if (file.ReadByte() != -1 || !SHA256.HashData(data).AsSpan().SequenceEqual(Convert.FromHexString(release.Sha256)))
                throw new InvalidDataException("The Mac ZIP differs from its release.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Could not verify the Mac download.");
        }

        token.ThrowIfCancellationRequested();
        // ditto produces a plain ZIP with no archive comment. Bound the central directory
        // count before ZipArchive materializes it: six directories, five documents and four files.
        var trailer = data.AsSpan(^22);
        if (!trailer.StartsWith("PK\x05\x06"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(trailer[10..]) > 15 ||
            BinaryPrimitives.ReadUInt16LittleEndian(trailer[20..]) != 0)
            throw new InvalidDataException("Unexpected Mac ZIP directory.");
        return new ZipArchive(new MemoryStream(data, writable: false), ZipArchiveMode.Read);
    }

    private static FileStream OpenDownload(string path)
    {
        if (!OperatingSystem.IsMacOS()) return File.OpenRead(path);
        // Darwin O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC. A replaced FIFO must not hang installation.
        int fd = DarwinFile.Open(path, 0x100 | 0x4 | 0x01000000);
        if (fd < 0) throw new IOException("Unable to open the Mac ZIP.");
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            DarwinFile.RequireSingleFile(handle);
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string CheckEntries(ZipArchive archive, Version version)
    {
        var root = MacGitHubUpdates.Folder(version) + "/";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith(root, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected Mac ZIP root.");
            var name = entry.FullName[root.Length..];
            var limit = name switch
            {
                "" or App or App + "Contents/" or App + "Contents/MacOS/" or App + "Contents/Resources/"
                    or App + "Contents/_CodeSignature/" => 0,
                "README.md" or "README.zh-CN.md" or "LICENSE" or
                    "DOTNET-LICENSE.txt" or "THIRD-PARTY-NOTICES.txt" => 2 * 1024 * 1024,
                App + MacBundleVerifier.Executable => 512 * 1024 * 1024,
                _ when name.StartsWith(App, StringComparison.Ordinal) &&
                    MacBundleVerifier.Files.Contains(name[App.Length..]) => 2 * 1024 * 1024,
                _ => throw new InvalidDataException("Unexpected Mac ZIP entry.")
            };
            var type = (entry.ExternalAttributes >> 16) & 0xf000;
            if (!seen.Add(name) || entry.IsEncrypted ||
                ((FileAttributes)entry.ExternalAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                (limit == 0 ? type != 0x4000 || entry.Length != 0 :
                    type != 0x8000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 ||
                    entry.Length <= 0 || entry.Length > limit))
                throw new InvalidDataException("Invalid Mac ZIP entry.");
        }
        if (!MacBundleVerifier.Files.All(name => seen.Contains(App + name)))
            throw new InvalidDataException("Incomplete Mac app.");
        return root;
    }

    private static void WriteFile(ZipArchiveEntry entry, string path, bool executable, CancellationToken token)
    {
        using var input = entry.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[65536];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            if (output.Position + count > entry.Length) throw new InvalidDataException("Oversized Mac app file.");
            output.Write(buffer, 0, count);
        }
        if (output.Position != entry.Length) throw new InvalidDataException("Incomplete Mac app file.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(output.SafeFileHandle, executable ? Executable : Regular);
    }
}
