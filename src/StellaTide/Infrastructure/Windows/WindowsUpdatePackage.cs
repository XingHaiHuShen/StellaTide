using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using StellaTide.Application.Updates;
using StellaTide.Infrastructure.Updates;

namespace StellaTide.Infrastructure.Windows;

internal static class WindowsUpdatePackage
{
    internal static byte[] Extract(string archivePath, UpdateRelease release, Version current,
        string incoming, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (release.Version.Build < 0 || release.Version.Revision >= 0 || release.Version <= current ||
            release.Size is <= 0 or > UpdatePackageDownloader.MaximumPackageBytes ||
            release.Sha256.Length != SHA256.HashSizeInBytes * 2 || !release.Sha256.All(char.IsAsciiHexDigit))
        {
            throw new InvalidDataException("Expected a newer stable Windows release.");
        }

        WindowsUpdateFiles.RequireFile(archivePath);
        using var input = File.OpenRead(archivePath);
        if (input.Length != release.Size ||
            !SHA256.HashData(input).AsSpan().SequenceEqual(Convert.FromHexString(release.Sha256)))
        {
            throw new InvalidDataException("Update package did not match its release.");
        }
        input.Position = 0;
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var names = WindowsUpdateFiles.Names;
        if (archive.Entries.Count != names.Length)
        {
            throw new InvalidDataException("Unexpected update package layout.");
        }

        // Resolve only the exact flat release names, never construct paths from archive input.
        var hashes = new byte[WindowsUpdateFiles.HashBytes];
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Missing update package file.");
            var limit = name == WindowsUpdateFiles.Executable ? 512 * 1024 * 1024 : 2 * 1024 * 1024;
            if (entry.Length <= 0 || entry.Length > limit ||
                ((FileAttributes)entry.ExternalAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xF000) is not (0 or 0x8000))
            {
                throw new InvalidDataException("Invalid update package entry.");
            }
            WindowsUpdateFiles.RequireDirectory(incoming);
            var digest = ExtractFile(entry, Path.Combine(incoming, name), cancellationToken);
            digest.CopyTo(hashes, i * SHA256.HashSizeInBytes);
        }
        ValidateExecutable(Path.Combine(incoming, WindowsUpdateFiles.Executable), release.Version);
        return hashes;
    }

    private static byte[] ExtractFile(ZipArchiveEntry entry, string path, CancellationToken cancellationToken)
    {
        using var input = entry.Open();
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0)
            {
                break;
            }
            if (output.Position + count > entry.Length)
            {
                throw new InvalidDataException("Oversized update package entry.");
            }
            hash.AppendData(buffer, 0, count);
            output.Write(buffer, 0, count);
        }
        if (output.Position != entry.Length)
        {
            throw new InvalidDataException("Incomplete update package entry.");
        }
        return hash.GetHashAndReset();
    }

    private static void ValidateExecutable(string path, Version version)
    {
        using var file = File.OpenRead(path);
        try
        {
            using var reader = new PEReader(file);
            var headers = reader.PEHeaders;
            var info = FileVersionInfo.GetVersionInfo(path);
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Subsystem != Subsystem.WindowsGui ||
                headers.CorHeader is not null || info.ProductName != "StellaTide" ||
                new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != version || info.FilePrivatePart != 0)
            {
                throw new InvalidDataException("Unexpected Windows executable or version.");
            }
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException("Invalid Windows executable.", ex);
        }
    }
}
