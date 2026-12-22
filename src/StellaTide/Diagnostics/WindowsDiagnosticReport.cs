using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace StellaTide.Diagnostics;

internal enum WindowsCliSource { Missing, InvalidOverride, Override, Managed, Npm, Path, Unavailable }
internal enum WindowsProxySource { None, Environment, System, Unavailable }
internal enum WindowsInstallKind { Portable, Managed, Temporary, Unavailable }
internal enum DisplayPreferenceFiles { NoFiles, Readable, Unavailable }
internal enum HookConfiguration { Missing, Configured, UpdateRequired, Disabled, Unavailable }
internal enum HookTrust { NotChecked, Trusted, Pending, Modified, Unavailable }

// Export only closed categories, version numbers, durations and presence flags.
// In particular, a successful hooks/list query gives no evidence of event delivery.
internal sealed record WindowsDiagnosticReport(
    WindowsCliSource CliSource, bool CustomHome, bool CustomCli, WindowsProxySource Proxy,
    WindowsInstallKind Installation, bool DataDirectoryPresent, HookConfiguration Hooks,
    bool MultipleCli = false, DisplayPreferenceFiles DisplayPreferences = DisplayPreferenceFiles.NoFiles,
    Version? CliVersion = null, CheckResult? Initialize = null, int? InitializeMs = null,
    CheckResult? Quota = null, int? QuotaMs = null,
    bool FiveHours = false, bool Weekly = false, bool Other = false, bool ResetTime = false,
    CheckResult? HookQuery = null, int? HooksMs = null, HookTrust HookTrust = HookTrust.NotChecked) : IDiagnosticReport
{
    [JsonPropertyOrder(-4)]
    public string Format { get; } = "StellaTide.Check/1";
    [JsonPropertyOrder(-3)]
    public string Platform { get; } = "windows-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    [JsonPropertyOrder(-2)]
    public string Os { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? "Windows 11" : "Windows 10";
    [JsonPropertyOrder(-1)]
    public Version AppVersion { get; } = new(typeof(Program).Assembly.GetName().Version!.ToString(3));
    public string HookDelivery { get; } = "NotTested";

    [JsonIgnore]
    public bool CanConnect => CliSource is WindowsCliSource.Override or WindowsCliSource.Managed or
        WindowsCliSource.Npm or WindowsCliSource.Path;

    public string? ErrorCode => this switch
    {
        { CanConnect: false } => $"Locate.{CliSource}",
        { Initialize: CheckResult.LaunchFailed } => "Start.LaunchFailed",
        { Initialize: not (null or CheckResult.Ready) } => $"Initialize.{Initialize}",
        { Quota: not (null or CheckResult.Ready) } => $"Quota.{Quota}",
        { Hooks: HookConfiguration.Unavailable or HookConfiguration.UpdateRequired } => $"Hooks.{Hooks}",
        { HookQuery: not (null or CheckResult.Ready) } => $"Hooks.{HookQuery}",
        { HookTrust: HookTrust.Pending or HookTrust.Modified or HookTrust.Unavailable } => $"Hooks.{HookTrust}",
        { DisplayPreferences: DisplayPreferenceFiles.Unavailable } => "Preferences.Unavailable",
        _ => null
    };

    void IDiagnosticReport.Validate()
    {
        static bool ValidStage(CheckResult? result, int? elapsed) =>
            result is null ? elapsed is null :
            Enum.IsDefined(result.Value) && result is not (CheckResult.Missing or CheckResult.InvalidOverride) &&
            elapsed is >= 0 and <= CodexCheck.MaxElapsedMs;

        var hasQuota = FiveHours || Weekly || Other;
        if (!Enum.IsDefined(CliSource) || !Enum.IsDefined(Proxy) || !Enum.IsDefined(Installation) ||
            !Enum.IsDefined(Hooks) || !Enum.IsDefined(HookTrust) || !Enum.IsDefined(DisplayPreferences) ||
            (CliVersion is not null && (CliVersion.Build < 0 || CliVersion.Revision >= 0 || Initialize is null)) ||
            (!CanConnect && (MultipleCli || Initialize is not null)) ||
            !ValidStage(Initialize, InitializeMs) || Initialize == CheckResult.NoGeneralQuota ||
            !ValidStage(Quota, QuotaMs) || Quota == CheckResult.LaunchFailed ||
            (Initialize == CheckResult.Ready) != Quota.HasValue ||
            hasQuota != (Quota == CheckResult.Ready) || (ResetTime && !hasQuota) ||
            !ValidStage(HookQuery, HooksMs) || HookQuery is CheckResult.LaunchFailed or CheckResult.NoGeneralQuota ||
            (Hooks == HookConfiguration.Configured && Quota.HasValue) != HookQuery.HasValue ||
            (HookQuery is null) != (HookTrust == HookTrust.NotChecked) ||
            (HookQuery is not (null or CheckResult.Ready) && HookTrust != HookTrust.Unavailable))
        {
            throw new InvalidDataException();
        }
    }

    internal string ToJson() => DiagnosticReportJson.Serialize(this) + Environment.NewLine;

    internal void Save(string fullFilePath) => DiagnosticReportJson.Save(fullFilePath, this);
}
