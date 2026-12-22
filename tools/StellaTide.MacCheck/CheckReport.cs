using System.Text.Json;
using System.Text.Json.Serialization;

namespace StellaTide.MacCheck;

internal enum CheckStage { Locate, Start, Initialize, Quota }
internal enum CheckResult
{
    Ready, Missing, InvalidOverride, LaunchFailed, TimedOut, Disconnected,
    SignIn, Network, Throttled, Unsupported, Rejected, InvalidReply, NoGeneralQuota
}

// This is the entire export allowlist. Paths, error strings, raw RPC messages,
// account fingerprints and actual quota values never enter the report.
internal sealed record CheckReport(
    string Format, Version ToolVersion, Version MacOS, CliSource Source, bool OnPath, bool Multiple,
    bool CustomHome, bool ProxyEnvironment, Version? CliVersion = null,
    CheckStage Stage = CheckStage.Locate, CheckResult Result = CheckResult.Missing,
    int? InitializeMs = null, int? QuotaMs = null,
    bool FiveHours = false, bool Weekly = false, bool Other = false, bool ResetTime = false)
{
    internal const string CurrentFormat = "StellaTide.MacCheck/arm64/1";
    internal static readonly Version VersionNumber =
        new(typeof(CheckReport).Assembly.GetName().Version!.ToString(3));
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

    internal static CheckReport For(CliLocation location) => new(
        CurrentFormat, VersionNumber, Environment.OSVersion.Version,
        location.Source, location.OnPath, location.Multiple, HasVariable("CODEX_HOME"),
        HasVariable("HTTPS_PROXY") || HasVariable("https_proxy") || HasVariable("ALL_PROXY") ||
        HasVariable("all_proxy") || HasVariable("HTTP_PROXY") || HasVariable("http_proxy"),
        Result: location.Source == CliSource.Override ? CheckResult.InvalidOverride : CheckResult.Missing);

    private static bool HasVariable(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    private void Validate()
    {
        bool hasQuota = FiveHours || Weekly || Other;
        bool valid = Stage switch
        {
            CheckStage.Locate => (Result, Source) is
                (CheckResult.Missing, CliSource.Missing) or (CheckResult.InvalidOverride, CliSource.Override),
            CheckStage.Start => Result == CheckResult.LaunchFailed,
            CheckStage.Initialize => Result is CheckResult.TimedOut or CheckResult.Disconnected or
                CheckResult.InvalidReply or CheckResult.Rejected or CheckResult.Unsupported or
                CheckResult.SignIn or CheckResult.Network or CheckResult.Throttled,
            CheckStage.Quota => Result is not (CheckResult.Missing or CheckResult.InvalidOverride or CheckResult.LaunchFailed),
            _ => false
        };
        if (!valid || Format != CurrentFormat || !Enum.IsDefined(Source) || !Enum.IsDefined(Result) ||
            (Stage == CheckStage.Locate && (OnPath || Multiple)) ||
            (Source == CliSource.Missing && Stage != CheckStage.Locate) ||
            (Stage == CheckStage.Locate && CliVersion is not null) ||
            (Stage is CheckStage.Initialize or CheckStage.Quota) != InitializeMs.HasValue ||
            (Stage == CheckStage.Quota) != QuotaMs.HasValue ||
            InitializeMs is < 0 or > 600_000 || QuotaMs is < 0 or > 600_000 ||
            hasQuota != (Result == CheckResult.Ready) || (ResetTime && !hasQuota))
        {
            throw new InvalidDataException();
        }
    }

    internal string ToJson()
    {
        Validate();
        return JsonSerializer.Serialize(this, Options);
    }

    internal string Save(string directory)
    {
        string json = ToJson();
        string name = $"StellaTide-MacCheck-{Path.GetRandomFileName()[..8]}.json";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var file = new StreamWriter(Path.Combine(directory, name), options);
        file.WriteLine(json);
        return name;
    }

    internal static CheckReport Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > Limit)
        {
            throw new InvalidDataException();
        }
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var report = JsonSerializer.Deserialize<CheckReport>(bytes, Options) ?? throw new InvalidDataException();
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
