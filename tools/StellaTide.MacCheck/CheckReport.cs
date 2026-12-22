using StellaTide.Diagnostics;

namespace StellaTide.MacCheck;

// This is the entire export allowlist. Paths, error strings, raw RPC messages,
// account fingerprints and actual quota values never enter the report.
internal sealed record CheckReport(
    string Format, Version ToolVersion, Version MacOS, CliSource Source, bool OnPath, bool Multiple,
    bool CustomHome, bool ProxyEnvironment, Version? CliVersion = null,
    CheckStage Stage = CheckStage.Locate, CheckResult Result = CheckResult.Missing,
    int? InitializeMs = null, int? QuotaMs = null,
    bool FiveHours = false, bool Weekly = false, bool Other = false, bool ResetTime = false) : IDiagnosticReport
{
    internal const string CurrentFormat = "StellaTide.MacCheck/arm64/1";

    internal static CheckReport For(CliLocation location, Version toolVersion) => new(
        CurrentFormat, toolVersion, Environment.OSVersion.Version,
        location.Source, location.OnPath, location.Multiple, HasVariable("CODEX_HOME"),
        HasVariable("HTTPS_PROXY") || HasVariable("https_proxy") || HasVariable("ALL_PROXY") ||
        HasVariable("all_proxy") || HasVariable("HTTP_PROXY") || HasVariable("http_proxy"),
        Result: location.Source == CliSource.Override ? CheckResult.InvalidOverride : CheckResult.Missing);

    private static bool HasVariable(string name) => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    void IDiagnosticReport.Validate()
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
            InitializeMs is < 0 or > CodexCheck.MaxElapsedMs || QuotaMs is < 0 or > CodexCheck.MaxElapsedMs ||
            hasQuota != (Result == CheckResult.Ready) || (ResetTime && !hasQuota))
        {
            throw new InvalidDataException();
        }
    }

    internal string ToJson() => DiagnosticReportJson.Serialize(this);

    internal string Save(string directory)
    {
        string name = $"StellaTide-MacCheck-{Path.GetRandomFileName()[..8]}.json";
        DiagnosticReportJson.Save(Path.Combine(directory, name), this);
        return name;
    }

    internal static CheckReport Read(string path) => DiagnosticReportJson.Read<CheckReport>(path);
}
