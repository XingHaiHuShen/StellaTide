using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using StellaTide.Diagnostics;

namespace StellaTide.MacCheck;

internal static class Program
{
    internal static readonly Version VersionNumber = new(typeof(Program).Assembly.GetName().Version!.ToString(3));

    private static string Text(string zh, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? zh : en;

    internal static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--inspect", var file])
        {
            try
            {
                var saved = CheckReport.Read(file);
                Show(saved);
                Console.WriteLine(saved.ToJson());
                return 0;
            }
            catch (Exception)
            {
                Console.WriteLine(Text("无法验证报告。请使用工具直接导出的 JSON 文件。", "Invalid report. Use the original JSON export."));
                return 2;
            }
        }
        if (args.Length != 0 || !OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            Console.WriteLine(Text("自检仅适用于 Apple 芯片 Mac。查看报告请用 --inspect <文件>。",
                "Run on an Apple silicon Mac. To view a report, use --inspect <file>."));
            return 2;
        }

        try
        {
            return await RunAsync(CliLocator.Find(), AppContext.BaseDirectory, CodexProbe.StartInfo).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Console.WriteLine(Text("CHECK_ERROR · 自检意外中止。请只反馈此编号。",
                "CHECK_ERROR · The check stopped unexpectedly. Share this code only."));
            return 2;
        }
        finally
        {
            if (!Console.IsInputRedirected)
            {
                Console.WriteLine(Text("按回车键退出。", "Press Return to exit."));
                Console.ReadLine();
            }
        }
    }

    internal static async Task<int> RunAsync(CliLocation location, string directory,
        Func<string, string, ProcessStartInfo> start)
    {
        Console.WriteLine($"StellaTide Mac Check · {VersionNumber}");
        var report = CheckReport.For(location, VersionNumber);
        if (location.Executable is { } executable)
        {
            Console.WriteLine(Text("请核对本机 Codex 路径，勿转发终端截图。", "Verify this local Codex path. Keep terminal screenshots private."));
            Console.WriteLine(executable);
            if (location.Multiple)
            {
                Console.WriteLine(Text("检测到多个安装，请确认上面的路径。", "Multiple installations found. Check the selected path."));
            }
            if (!Confirm(Text("检查版本并通过 Codex 在线查询一次额度？不读会话，不用卡，不上传报告。",
                "Check the CLI version and query quota once via Codex? No chats, reset use or report upload.")))
            {
                return 0;
            }
            Console.WriteLine(Text("正在检查 Codex 版本和额度…", "Checking the Codex version and quota…"));
            report = report with
            {
                CliVersion = await CodexCheck.ReadVersionAsync(start(executable, "--version")).ConfigureAwait(false)
            };
            report = await CodexProbe.QueryAsync(report, start(executable, "app-server")).ConfigureAwait(false);
        }
        Show(report);
        Console.WriteLine(Text("以下是可导出的全部内容。", "Full export preview"));
        Console.WriteLine(report.ToJson());
        if (Confirm(Text("将以上报告保存在工具旁边？请自行决定是否发给开发者。", "Save next to the tool? You decide whether to share it.")))
        {
            try
            {
                Console.WriteLine(Text("已保存 ", "Saved ") + report.Save(directory));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine(Text("SAVE_ERROR · 请将解压后的文件夹移至可写位置再试，或只反馈上方结果编号。",
                    "SAVE_ERROR · Move the extracted folder to a writable location or share only the result code."));
                return 2;
            }
        }
        return report.Result == CheckResult.Ready ? 0 : 1;
    }

    private static bool Confirm(string question)
    {
        Console.WriteLine(question + " [y/N]");
        return string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
    }

    internal static void Show(CheckReport report)
    {
        string advice = report.Result switch
        {
            CheckResult.Ready => Text("已读到通用额度。", "General quota received."),
            CheckResult.Missing => Text("未找到可执行的 Codex。请在终端检查 codex --version。",
                "No executable Codex found. Check codex --version in Terminal."),
            CheckResult.InvalidOverride => Text("请核对 STELLATIDE_CODEX_PATH 指向的可执行文件。",
                "Check the executable selected by STELLATIDE_CODEX_PATH."),
            CheckResult.LaunchFailed => Text("无法启动 Codex。请检查执行权限及 npm 安装所需的 Node。",
                "Cannot start Codex. Check execute permissions and Node for npm installs."),
            CheckResult.TimedOut => Text("等待超时。请检查 CLI 和网络，稍后重试。", "Timed out. Check the CLI and network, then retry."),
            CheckResult.Disconnected => Text("Codex 提前退出。请在终端检查 codex --version。用 npm 安装时也请检查 node --version。",
                "Codex closed early. Check codex --version in Terminal. For npm installs, also check node --version."),
            CheckResult.SignIn => Text("请在 Codex 中核对登录状态及账号类型。", "Check sign-in and account type in Codex."),
            CheckResult.Network => Text("请检查网络及终端代理设置。", "Check the network and terminal proxy settings."),
            CheckResult.Throttled => Text("请求过于频繁，请稍后重试。", "Too many requests. Try again later."),
            CheckResult.Unsupported => Text("当前 CLI 不支持该接口，请核对 Codex 版本。", "Unsupported method. Check the CLI version."),
            CheckResult.Rejected => Text("Codex 拒绝了请求，请核对账号和 CLI 版本。", "Request rejected. Check the account and CLI version."),
            CheckResult.NoGeneralQuota => Text("连接正常，未返回可用的通用额度。", "Connected. No usable general quota was returned."),
            _ => Text("Codex 回应格式异常，请反馈报告和工具版本。", "Unexpected response. Share the report and tool version.")
        };
        Console.WriteLine($"{report.Stage}.{report.Result} · {advice}");
        if (report.Stage != CheckStage.Locate && (report.Multiple || !report.OnPath))
        {
            Console.WriteLine(Text("请核对终端与访达能否找到同一份 Codex。", "Compare CLI discovery in Terminal and Finder."));
        }
    }
}
