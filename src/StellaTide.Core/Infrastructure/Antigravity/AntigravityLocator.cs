using System.Buffers;
using System.Security;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace StellaTide.Infrastructure.Antigravity;

internal static class AntigravityLocator
{
    private static readonly SearchValues<char> InvalidWindowsCharacters = SearchValues.Create(":/*?\"<>|");

    internal static IEnumerable<string> Directories(string defaultDirectory)
    {
        yield return defaultDirectory;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var item in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return item;
    }

    // An explicit selection is exclusive. Never silently use another installation
    // (and potentially a different account) if that selection stops working.
    internal static AntigravityExecutable Locate(string? explicitPath, string name, Func<IEnumerable<string>> directories,
        Func<string, CancellationToken, AntigravityExecutable?> open, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var untrusted = false;
        IEnumerable<string> candidates = explicitPath is not null ? [explicitPath] :
            directories().Select(directory => Path.Combine(directory, name)).Distinct(comparer);
        foreach (var path in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!IsLocalPath(path) || !comparer.Equals(Path.GetFileName(path), name))
            {
                if (explicitPath is not null) throw new SecurityException();
                continue;
            }
            try
            {
                // null skips an unsafe search directory without looking inside it.
                if (open(path, token) is { } tool) return tool;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            {
                untrusted = true;
                continue;
            }
            if (explicitPath is not null) throw new SecurityException();
        }
        token.ThrowIfCancellationRequested();
        if (untrusted) throw new SecurityException();
        throw new FileNotFoundException();
    }

    private static bool IsLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl)) return false;
        if (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).ContainsAny(InvalidWindowsCharacters))) return false;
        var parts = path[Path.GetPathRoot(path)!.Length..].Split(Path.DirectorySeparatorChar);
        return !parts.Any(part => part is "" or "." or ".." ||
            OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.')));
    }

    // Inspect ancestors from the root down. Checking only the leaf can follow
    // a junction or symlink into a different directory before it is rejected.
    internal static bool CheckDirectories(string path, Func<string, bool> allowed)
    {
        var root = Path.GetPathRoot(path)!;
        if (!allowed(root)) return false;
        for (var i = root.Length; i < path.Length; i++)
            if (path[i] == Path.DirectorySeparatorChar && !allowed(path[..i])) return false;
        return true;
    }

    internal static void VerifyDigest(SafeFileHandle file, long length, string sha512, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (RandomAccess.GetLength(file) != length) throw new SecurityException();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        var buffer = new byte[64 * 1024];
        for (long offset = 0; offset < length;)
        {
            token.ThrowIfCancellationRequested();
            int count = RandomAccess.Read(file, buffer, offset);
            if (count == 0 || count > length - offset) throw new SecurityException();
            hash.AppendData(buffer, 0, count);
            offset += count;
        }
        token.ThrowIfCancellationRequested();
        if (RandomAccess.GetLength(file) != length || Convert.ToHexStringLower(hash.GetHashAndReset()) != sha512)
            throw new SecurityException();
    }
}
