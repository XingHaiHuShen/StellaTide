using System.Globalization;
using System.Text.Json;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class MacResetPanelTests
{
    private static readonly DateTimeOffset Now = new(2030, 12, 30, 11, 20, 0, TimeSpan.Zero);
    private static readonly QuotaPanel Quota = new("", "", "", "Sync", "", [], MenuMode.Icon, []);
    internal const string Marker = "synthetic-card-";

    internal static MacResetState Ready(DateTimeOffset now, bool byCount = false)
    {
        var windows = new[] { new UsageWindow("Weekly limit", 23, 10080, now.AddDays(6)) };
        var credits = new ResetCreditSummary(4, byCount ? null :
            Enumerable.Range(0, 4).Select(i => new RateLimitResetCredit(Marker + i, "available",
                now.AddDays(-1), i < 2 ? now.AddDays(5) : null, null, null)
                { IsCodexRateLimitReset = true, HasNoExpiry = i >= 2 }).ToArray());
        var limits = new UsageRateLimits([
            new("codex", "Codex", true, windows, new(true, false, "1234"),
                new("10", "100", 90, now.AddDays(1)), null, null),
            new("sample", "Example", false, [.. windows, .. windows, .. windows], null, null, null, null)
        ], null, credits) { AccountKey = new string('A', 64) };
        var source = new UsageSnapshot(limits with { ResetCredits = null }, now)
        {
            ResetSource = ResetCreditSelection.For(limits, limits.Limits, now),
            ReadOnlyDetails = CreditDetails.From(limits, now)
        };
        return new(new AutoResetState(true, false, null, false, null), Ready: true)
            { Source = source, Generation = new object() };
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void ActionRowsUseTheBoundCreditAndNeverExposePrivateFields(string language)
    {
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            bool zh = language == "zh-CN";
            var state = Ready(Now);
            var details = state.Source!.ReadOnlyDetails!;
            var pages = new CreditPages();
            var choices = new List<ManualResetChoice>();
            for (int i = 0; i < 2; ++i)
            {
                var page = CreditPanel.Build(details, Quota, Now, pages, state: state);
                CheckBounds(page);
                var controls = page.Parts.OfType<Control>().Where(item => item.Action == Command.UseReset).ToArray();
                Assert.Equal(2, controls.Length);
                foreach (var control in controls)
                {
                    var choice = Assert.IsType<ManualResetChoice>(control.ResetChoice);
                    var confirmation = ResetText.Manual(choice, Now);
                    Assert.Equal(zh ? "取消" : "Cancel", ResetPrompt.Cancel);
                    Assert.Contains("77%", confirmation.Explanation);
                    Assert.Contains(i == 0 ? zh ? "到期" : "expires" : zh ? "长期有效" : "never expires", confirmation.Explanation);
                    Assert.Same(state.Source.ResetLimits.ResetCredits!.Credits![choices.Count], choice.Credit);
                    Assert.DoesNotContain(Marker, JsonSerializer.Serialize(choice));
                    Assert.DoesNotContain(Marker, control.ToString() + control.AccessibleName + confirmation);
                    choices.Add(choice);
                }
                pages.Move(Command.NextCredits);
            }
            Assert.Equal(4, choices.Select(choice => choice.Credit!.Id).Distinct().Count());
            var count = Ready(Now, byCount: true);
            var single = CreditPanel.Build(count.Source!.ReadOnlyDetails!, Quota, Now, state: count);
            CheckBounds(single);
            var next = Button(single, Command.UseReset).ResetChoice!;
            Assert.Null(next.Credit);
            var text = ResetText.Manual(next, Now);
            Assert.Contains(zh ? "Codex 将选择" : "Codex will choose", text.Explanation);
            Assert.Contains(zh ? "其他设备" : "other devices", ResetText.Enable.Explanation);
        }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    [Fact]
    public void ReplacedDataRefreshExpiryAndHandoffNeverReuseOldButtons()
    {
        var first = Ready(Now);
        var details = first.Source!.ReadOnlyDetails!;
        var other = Ready(Now);
        var current = CreditPanel.Build(details, Quota, Now, state: first);
        var replacement = CreditPanel.Build(other.Source!.ReadOnlyDetails!, Quota, Now, state: other);
        Assert.False(replacement.CanUpdateInPlace(current));
        foreach (var page in new[]
        {
            CreditPanel.Build(details, Quota, Now, state: other),
            CreditPanel.Build(details, Quota, Now, state: first with { Ready = false }),
            CreditPanel.Build(details, Quota, Now, state: first with { StorageError = true }),
            CreditPanel.Build(details, Quota, Now, state: first with { Busy = true }),
            CreditPanel.Build(details, Quota, Now, refreshing: true, state: first),
            CreditPanel.Build(details, Quota, Now, handingOff: true, state: first),
            CreditPanel.Build(details, Quota, Now.AddDays(5), state: first)
        })
        {
            CheckBounds(page);
            Assert.DoesNotContain(page.Parts, item => item is Control { ResetChoice: not null });
        }
    }

    [Fact]
    public void OnlyTheOriginalChoiceOffersRetryAndItsPromptExplainsTheUncertainty()
    {
        var state = Ready(Now) with { Pending = true, Original = new(Marker + 1, null, ManualExpiry: Now.AddDays(5)) };
        var page = CreditPanel.Build(state.Source!.ReadOnlyDetails!, Quota with { Warning = "Example" }, Now, state: state);
        CheckBounds(page);
        var retry = Assert.Single(page.Parts.OfType<Control>(), button => button.ResetChoice is not null);
        var choice = retry.ResetChoice!;
        Assert.True(choice.RetryPending);
        Assert.Equal(Marker + 1, choice.Credit!.Id);
        Assert.Contains(MacText.Text("原请求编号", "same request ID"), ResetText.Manual(choice, Now).Explanation);
        Assert.DoesNotContain(Marker, string.Join(" ", page.Parts));
        var expired = CreditPanel.Build(state.Source.ReadOnlyDetails!, Quota, Now.AddDays(5), state: state);
        Assert.DoesNotContain(expired.Parts, item => item is Control { ResetChoice: not null });
        Assert.Contains(PluginSettingsPanel.Usage(state, handingOff: false).Parts.OfType<Caption>(),
            hint => hint.Value.Contains(MacText.Text("请先刷新", "Refresh, then"), StringComparison.Ordinal));
    }
}
