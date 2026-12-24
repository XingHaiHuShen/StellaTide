using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using StellaTide.Infrastructure.Codex.Hooks;

namespace StellaTide.Mac.Infrastructure;

// Read-only until the user accepts a preview. config.toml is never a write target.
internal sealed class MacHookFiles(string home)
{
    private const int MaxBytes = 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal string HooksPath { get; } = Path.Combine(home, "hooks.json");
    private readonly string _configPath = Path.Combine(home, "config.toml");

    internal readonly record struct Version(string? Hooks, string? Config);
    internal sealed record Snapshot(JsonObject Hooks, bool Disabled, Version Fingerprint);

    internal Snapshot Read()
    {
        MacActivityDirectory.CheckPath(home);
        var hooks = ReadFile(HooksPath);
        var config = ReadFile(_configPath);
        var root = hooks is null ? new JsonObject() :
            JsonNode.Parse(Decode(hooks), documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
                as JsonObject ?? throw new JsonException();
        if (root.TryGetPropertyValue("hooks", out var value))
        {
            if (value is not JsonObject events) throw new JsonException();
            foreach (var (_, item) in events)
            {
                if (item is not JsonArray groups) throw new JsonException();
                foreach (var group in groups)
                {
                    if (group is not JsonObject obj || obj["hooks"] is not JsonArray handlers ||
                        obj["matcher"] is { } matcher && matcher.GetValueKind() != JsonValueKind.String ||
                        !handlers.All(IsHandler)) throw new JsonException();
                }
            }
        }
        var disabled = config is not null && CodexHookConfiguration.Disabled(Decode(config).Split('\n'));
        return new(root, disabled, new(Hash(hooks), Hash(config)));
    }

    private static bool IsHandler(JsonNode? node)
    {
        if (node is not JsonObject handler || handler["type"] is not JsonValue type ||
            !type.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name)) return false;
        if (handler["timeout"] is { } timeout &&
            (timeout is not JsonValue seconds || !seconds.TryGetValue<ulong>(out _))) return false;
        return name != "command" || handler["command"] is JsonValue command &&
            command.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text);
    }

    internal void EnsureUnchanged(Version reviewed)
    {
        MacActivityDirectory.CheckPath(home);
        if (Hash(ReadFile(HooksPath)) != reviewed.Hooks || Hash(ReadFile(_configPath)) != reviewed.Config)
            throw new InvalidOperationException("Codex configuration changed after the preview.");
    }

    internal void Write(Snapshot files)
    {
        var bytes = Utf8.GetBytes(files.Hooks.ToJsonString(Indented) + "\n");
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        MacActivityDirectory.CheckPath(home);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(home);
        else Directory.CreateDirectory(home, Private | UnixFileMode.UserExecute);
        var temp = Path.Combine(home, $".hooks.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
        var output = new FileStream(temp, options);
        try
        {
            using (output)
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            EnsureUnchanged(files.Fingerprint);
            File.Move(temp, HooksPath, overwrite: files.Fingerprint.Hooks is not null);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static byte[]? ReadFile(string path)
    {
        if (Attributes(path) is not { } flags) return null;
        if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException();
        using var file = MacActivityFiles.OpenConfiguration(path);
        var size = file.Length;
        if (size > MaxBytes) throw new InvalidDataException();
        var bytes = new byte[size];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    private static string? Hash(byte[]? bytes) => bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes));

    private static string Decode(byte[] bytes) => Utf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)
        ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes);
}
