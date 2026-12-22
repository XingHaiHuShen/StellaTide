using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StellaTide.Diagnostics;

// Only dedicated, allowlisted report types can be previewed or saved.
// Each host validates its own fields and stage/result combinations.
internal interface IDiagnosticReport
{
    void Validate();
}

internal static class DiagnosticReportJson
{
    private const int Limit = 4096;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        MaxDepth = 3,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    internal static string Serialize<T>(T report) where T : class, IDiagnosticReport
    {
        report.Validate();
        var json = JsonSerializer.Serialize(report, Options);
        if (Encoding.UTF8.GetByteCount(json) + Environment.NewLine.Length > Limit)
        {
            throw new InvalidDataException();
        }
        return json;
    }

    internal static void Save<T>(string path, T report) where T : class, IDiagnosticReport
    {
        string json = Serialize(report);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var file = new StreamWriter(path, options);
        file.WriteLine(json);
    }

    internal static T Read<T>(string path) where T : class, IDiagnosticReport
    {
        using var file = File.OpenRead(path);
        var length = file.Length;
        if (length is <= 0 or > Limit)
        {
            throw new InvalidDataException();
        }
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        var report = JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException();
        report.Validate();
        // Optional constructor arguments are for the probe only. A saved report
        // must contain every field, even false and null, with canonical values.
        using var json = JsonDocument.Parse(bytes);
        var canonical = JsonSerializer.SerializeToElement(report, Options);
        if (!JsonElement.DeepEquals(json.RootElement, canonical))
        {
            throw new InvalidDataException();
        }
        return report;
    }
}
