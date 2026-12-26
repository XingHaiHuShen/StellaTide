using System.Buffers.Binary;
using System.Diagnostics;
using System.Xml;
using System.Xml.Linq;

namespace StellaTide.Mac.Infrastructure.AppKit;

internal static class MacBundleVerifier
{
    internal const string Executable = "Contents/MacOS/StellaTide";
    private const string Manifest = "Contents/Info.plist";
    private static readonly string[] Directories = ["", "Contents", "Contents/MacOS", "Contents/Resources", "Contents/_CodeSignature"];
    internal static IReadOnlyList<string> Files { get; } = Array.AsReadOnly(new[]
    {
        Manifest, Executable, "Contents/Resources/StellaTide.icns", "Contents/_CodeSignature/CodeResources"
    });

    // Classify the macOS apphost path without probing it. A translocated
    // process cannot nominate an installation elsewhere on the machine.
    internal static InstallIssue CheckLocation(string? executable)
    {
        if (string.IsNullOrEmpty(executable) || !executable.StartsWith('/') || executable.Contains('\0'))
            return InstallIssue.Location;
        if (IsTranslocated(executable)) return InstallIssue.Translocated;
        return executable.EndsWith("/StellaTide.app/" + Executable, StringComparison.Ordinal) &&
            !executable[1..].Split('/').Any(part => part is "" or "." or "..")
            ? InstallIssue.None : InstallIssue.Location;
    }

    private static bool IsTranslocated(string path) =>
        path.Contains("/AppTranslocation/", StringComparison.OrdinalIgnoreCase);

    internal static string CurrentApp()
    {
        // A single-file .NET app may extract its runtime elsewhere. Use the running apphost.
        var path = Environment.ProcessPath;
        if (path is null || CheckLocation(path) != InstallIssue.None)
            throw new IOException("Not running from the installed app.");
        var app = path[..^(Executable.Length + 1)];
        CheckRoot(app);
        CheckNode(path, directory: false, executable: true);
        return app;
    }

    internal static void Verify(string app, Version expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckRoot(app);
        // Check parents before looking inside them. Never follow links or accept unlisted
        // files, even on the installed side: retiring the old app must not erase user data.
        foreach (var directory in Directories)
        {
            var path = Path.Combine(app, directory);
            if (directory.Length != 0) CheckNode(path, directory: true);
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                var relative = Path.GetRelativePath(app, entry);
                if (!Directories.Contains(relative, StringComparer.Ordinal) && !Files.Contains(relative, StringComparer.Ordinal))
                    throw new InvalidDataException("Unexpected item inside the application.");
            }
        }
        foreach (var file in Files)
            CheckNode(Path.Combine(app, file), directory: false, executable: file == Executable);

        CheckManifest(Path.Combine(app, Manifest), expected);
        Span<byte> header = stackalloc byte[16];
        using (var binary = File.OpenRead(Path.Combine(app, Executable)))
        {
            if (binary.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) != header.Length)
                throw new InvalidDataException("Truncated application executable.");
        }
        // The preview ships a thin arm64 Mach-O executable, never a script or a dylib.
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0xfeedfacf ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0x0100000c ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 2)
            throw new InvalidDataException("Expected an Apple silicon executable.");

        VerifySignature(app, cancellationToken);
    }

    internal static void Quarantine(string app)
    {
        CheckRoot(app);
        DownloadDestination.Quarantine(app);
    }

    internal static void RequireQuarantine(string app)
    {
        CheckRoot(app);
        DownloadDestination.RequireQuarantine(app);
    }

    private static void CheckRoot(string app)
    {
        if (!Path.IsPathFullyQualified(app) || Path.GetFullPath(app) != app ||
            !app.EndsWith(".app", StringComparison.Ordinal) || IsTranslocated(app))
            throw new IOException("Unsupported application location.");
        CheckNode(app, directory: true);
    }

    private static void CheckNode(string path, bool directory, bool executable = false)
    {
        var entry = DarwinFile.LStat(path);
        var forbidden = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite |
            UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;
        var required = UnixFileMode.UserRead;
        if (directory || executable) required |= UnixFileMode.UserExecute;
        else forbidden |= UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        var permissions = (UnixFileMode)entry.Mode;
        if (entry.Uid != DarwinFile.CurrentUid || (entry.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) ||
            (!directory && entry.Links != 1) || (permissions & forbidden) != 0 ||
            (permissions & required) != required)
            throw new InvalidDataException("Unexpected application file type, owner or permissions.");
    }

    private static void CheckManifest(string path, Version expected)
    {
        // The packer emits an XML plist. Ignore its standard external DTD and reject duplicate keys.
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 64 * 1024
        });
        XElement? root;
        try
        {
            root = XDocument.Load(reader).Root;
        }
        catch (XmlException)
        {
            throw new InvalidDataException("Malformed application manifest.");
        }
        if (root?.Name != "plist" || root.Elements().ToArray() is not [var dict] || dict.Name != "dict")
            throw new InvalidDataException("Invalid application manifest.");
        var fields = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var pair in dict.Elements().Chunk(2))
        {
            if (pair.Length != 2 || pair[0].Name != "key" || !fields.TryAdd(pair[0].Value, pair[1]))
                throw new InvalidDataException("Invalid application manifest entry.");
        }

        bool Matches(string name, string value) => fields.TryGetValue(name, out var field) &&
            field.Name == "string" && !field.HasElements && field.Value == value;
        if (!Matches("CFBundleIdentifier", "com.xinghaihushen.stellatide.mac.preview") ||
            !Matches("CFBundleExecutable", "StellaTide") || !Matches("CFBundleName", "StellaTide") ||
            !Matches("CFBundlePackageType", "APPL") || !Matches("LSMinimumSystemVersion", "15.0") ||
            !fields.TryGetValue("LSUIElement", out var agent) || agent.Name != "true" ||
            !Matches("CFBundleVersion", expected.ToString()) || !Matches("CFBundleShortVersionString", expected.ToString()))
            throw new InvalidDataException("Unexpected application identity or version.");
    }

    private static void VerifySignature(string app, CancellationToken token)
    {
        // The ad hoc seal checks local integrity. The downloader separately verifies the
        // release digest, and the OS still decides whether the quarantined app can launch.
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("/usr/bin/codesign")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--verify", "--deep", "--strict", app }
        };
        using var process = Process.Start(info) ?? throw new IOException("Unable to verify the app signature.");
        try
        {
            Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, token), process.WaitForExitAsync(token))
                .WaitAsync(TimeSpan.FromSeconds(30), token).GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new InvalidDataException("Invalid application signature.");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
