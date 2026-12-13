using System.Globalization;
using StellaTide.Application;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class SessionActivityDetailsTests
{
    [Fact]
    public void TitleAndSourceStaySeparateFromTheStateClockAndLocalNumber()
    {
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("zh-CN"));
            var details = new SessionActivityDetails();
            var start = DateTimeOffset.UnixEpoch;
            var session = new CodexSessionActivity("private", "turn", CodexTurnStatus.WaitingForApproval);
            var metadata = new CodexSessionMetadata("修复任务栏灰点", "Codex CLI");
            details.Update([new("other", "run", CodexTurnStatus.Running), session], start);
            details.Update([session], start.AddMinutes(1));
            var now = start.AddMinutes(2);
            Assert.Equal("修复任务栏灰点 | Codex CLI | 等待授权 2 分钟",
                details.Describe("private", metadata, now).ToString());
            Assert.Equal("会话 02 | Codex | 等待授权 2 分钟", details.Describe("private", null, now).ToString());
            details.Update([session with { Status = CodexTurnStatus.Completed }], now);
            Assert.Equal("正常完成 · 9 秒前", details.Describe("private", metadata, now.AddSeconds(9)).Status);
            details.Update([session with { Status = CodexTurnStatus.Completed, TurnId = "new" }], now.AddSeconds(9));
            Assert.Equal("正常完成 · 1 秒前", details.Describe("private", metadata, now.AddSeconds(10)).Status);
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
            Assert.Equal("Session 02 | Codex | Completed · 1h 2m ago",
                details.Describe("private", null, now.AddMinutes(63)).ToString());
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }
}
