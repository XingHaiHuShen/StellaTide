using StellaTide.Diagnostics;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

internal sealed record DiagnosticRow(string Label, string Value, bool NeedsAttention = false);

internal sealed record DiagnosticsViewModel(string Title, string Help, DiagnosticRow[] Rows)
{
    private static string Text(string name) => Strings.Get("Diagnostics_" + name);

    internal static DiagnosticsViewModel Create(WindowsDiagnosticReport report)
    {
        var cli = report.CliSource switch
        {
            WindowsCliSource.Managed => Text("ManagedCli"),
            WindowsCliSource.Npm => "npm",
            WindowsCliSource.Path => "PATH",
            _ => Text(report.CliSource.ToString())
        };
        var proxy = report.Proxy switch
        {
            WindowsProxySource.System => Text("SystemProxy"),
            WindowsProxySource.Environment => Text("EnvironmentProxy"),
            _ => Text(report.Proxy.ToString())
        };
        if (report.CliVersion is not null) cli += $" · {report.CliVersion}";
        if (report.MultipleCli) cli += " · " + Text("MultipleCli");
        var failed = report.Initialize is not (null or CheckResult.Ready);
        var quota = report.Quota == CheckResult.Ready ? Windows(report)
            : Result(report.Quota, !report.CanConnect || failed);
        var hooks = report.Hooks switch
        {
            HookConfiguration.Missing => Text("NotInstalled"),
            HookConfiguration.Configured when report.HookQuery is not (null or CheckResult.Ready) =>
                Result(report.HookQuery, false),
            HookConfiguration.Configured when report.HookTrust != HookTrust.NotChecked =>
                Text(report.HookTrust.ToString()),
            _ => Text(report.Hooks.ToString())
        };
        var trouble = report.Hooks is HookConfiguration.UpdateRequired or HookConfiguration.Unavailable ||
            report.HookTrust is HookTrust.Modified or HookTrust.Pending or HookTrust.Unavailable;
        DiagnosticRow[] rows =
        [
            new(Text("Environment"), $"{report.Os} · {report.Platform["windows-".Length..]}"),
            new(Text("Install"), $"{report.AppVersion} · {Text(report.Installation.ToString())}"),
            new(Text("Preferences"), Text(report.DisplayPreferences.ToString()),
                report.DisplayPreferences == DisplayPreferenceFiles.Unavailable),
            new("Codex CLI", cli, !report.CanConnect),
            new(Text("Proxy"), proxy),
            new(Text("Connection"), Result(report.Initialize, !report.CanConnect), failed),
            new(Text("Quota"), quota, report.Quota is not (null or CheckResult.Ready)),
            new(Text("Hooks"), hooks, trouble)
        ];

        var title = Text(report.ErrorCode is not null ? "Problem" :
            report.Quota == CheckResult.Ready ? "CanRead" : "CheckedLocal");
        var help = report switch
        {
            { CliSource: WindowsCliSource.InvalidOverride } => Text("OverrideHelp"),
            { CanConnect: false } => Text("CliHelp"),
            _ when failed => Advice(report.Initialize),
            { Quota: not (null or CheckResult.Ready) } => Advice(report.Quota),
            { HookTrust: HookTrust.Pending or HookTrust.Modified } => Text("TrustHelp"),
            _ when trouble => Text("HooksHelp"),
            { DisplayPreferences: DisplayPreferenceFiles.Unavailable } => Text("PreferencesHelp"),
            _ => string.Empty
        };
        if (report is { FiveHours: false, Weekly: true, Other: false } && help.Length == 0)
            help = Text("OnlyWeekly");
        if (report.HookTrust == HookTrust.Trusted)
            help = (help + " " + Text("Delivery")).TrimStart();
        return new(title, help, rows);
    }

    private static string Windows(WindowsDiagnosticReport report)
    {
        var windows = new List<string>(3);
        if (report.FiveHours) windows.Add(Text("FiveHours"));
        if (report.Weekly) windows.Add(Text("Weekly"));
        if (report.Other) windows.Add(Text("Other"));
        return string.Join(" · ", windows);
    }

    private static string Result(CheckResult? result, bool skipped) => result switch
    {
        null => Text(skipped ? "Skipped" : "Unchecked"),
        CheckResult.LaunchFailed => Text("LaunchFailedCli"),
        _ => Text(result.Value.ToString())
    };

    private static string Advice(CheckResult? result) => Text(result switch
    {
        CheckResult.LaunchFailed => "CliHelp",
        CheckResult.SignIn => "SignInHelp",
        CheckResult.Network or CheckResult.TimedOut => "NetworkHelp",
        CheckResult.Throttled => "ThrottledHelp",
        CheckResult.NoGeneralQuota => "QuotaHelp",
        _ => "CodexHelp"
    });
}
