using StellaTide.Application;
using StellaTide.Mac.Views;
using StellaTide.Views.ViewModels;

namespace StellaTide.Mac.Tests;

public sealed class PanelUpdateTests
{
    [Fact]
    public void EveryReusablePartGetsItsExactOperationInPageOrder()
    {
        var caption = new Caption(default, "First", LabelStyle.Session);
        var meter = new Meter(default, new("Weekly", 90, "", null));
        var credit = new CreditLink(default, "Credits", "2", "2", true);
        var chart = new TokenPanel(default, TokenHistory.From(null, new(2026, 12, 29)), new());
        var hit = new AnalysisHitBar(default, null);
        var range = new AnalysisRangePicker(default, "Range", "Day", "Week", "Month",
            QuotaSource.Codex, UsageAnalysisRange.Today, true);
        var toggle = new PluginSwitch(default, 1, "Overview", true, true);
        var picker = new GeneralPicker(default, GeneralOption.Theme, "Theme", 1, [new(1, "Light")], true);
        var sessions = new Control(default, "One", Command.Sessions) { SessionStates = [CodexTurnStatus.Running] };
        var pin = new Control(default, "Pin", Command.PinCodexWeekly, "pin") { PinArea = new(0, 0, 100, 32) };
        var summary = new Control(default, "Weekly", Command.GeneralSettings);
        var refresh = new Control(default, "Refresh", Command.Refresh, "arrow.clockwise");
        var entry = new Control(default, "Credits", Command.Credits, "creditcard");
        (Part Before, Part After, PartUpdate Update)[] cases =
        [
            (caption, caption with { Value = "Renamed" }, PartUpdate.Caption),
            (meter, meter with { Row = meter.Row with { Remaining = 60 } }, PartUpdate.Meter),
            (credit, credit with { Value = "1", Enabled = false }, PartUpdate.CreditLink),
            (chart, chart with { History = TokenHistory.From(null, new(2026, 12, 30)) }, PartUpdate.TokenChart),
            (hit, hit with { Fraction = 0.4 }, PartUpdate.AnalysisHitBar),
            (range, range with { Range = UsageAnalysisRange.Last7Days }, PartUpdate.AnalysisRange),
            (toggle, toggle with { Checked = false }, PartUpdate.PluginSwitch),
            (picker, picker with { Choices = [.. picker.Choices] }, PartUpdate.Keep),
            (sessions, sessions with { SessionStates = [CodexTurnStatus.Running] }, PartUpdate.Keep),
            (sessions, sessions with { Name = "Running" }, PartUpdate.SessionDescription),
            (sessions, sessions with { SessionStates = [CodexTurnStatus.Completed] }, PartUpdate.SessionImage),
            (pin, pin with { Name = "Pinned", Symbol = "pin.fill" }, PartUpdate.Pin),
            (summary, summary with { Name = "Five hours" }, PartUpdate.Summary),
            (refresh, refresh with { Enabled = false }, PartUpdate.Refresh),
            (entry, entry with { Name = "Credits 2", Enabled = false }, PartUpdate.Credits),
            (caption, caption, PartUpdate.Keep)
        ];

        var before = new PanelLayout(100, [.. cases.Select(c => c.Before)]);
        var after = new PanelLayout(100, [.. cases.Select(c => c.After)]);
        var updates = new PartUpdate[cases.Length];
        Array.Fill(updates, PartUpdate.Rebuild);
        Assert.False(after.CanUpdateInPlace(before, updates.AsSpan(1)));
        Assert.True(after.CanUpdateInPlace(before, updates));
        Assert.Equal(cases.Select(c => c.Update), updates);
    }

    [Fact]
    public void AStructuralOrActionChangeVetoesAnEarlierTextUpdate()
    {
        var label = new Caption(default, "Old", LabelStyle.Note);
        var pin = new Control(default, "Pin", Command.PinCodexWeekly, "pin") { PinArea = new(0, 0, 100, 32) };
        var chart = new TokenPanel(default, TokenHistory.From(null, new(2026, 12, 29)), new());
        var picker = new GeneralPicker(default, GeneralOption.Theme, "Theme", 1, [new(1, "Light")], true);
        var state = MacResetPanelTests.Ready(DateTimeOffset.UnixEpoch);
        var cards = state.Source!.ResetLimits.ResetCredits!.Credits!;
        var manual = new Control(default, "Use", Command.UseReset) { ResetChoice = state.Choice(cards[0], 1) };
        var consent = new Control(default, "Automatic", Command.ToggleAutoReset) { AutoReset = state.Automatic };
        (Part Before, Part After)[] cases =
        [
            (label, new Rule(default)),
            (label, new Caption(new(0, 1, 100, 20), label.Value, label.Style)),
            (label, label with { Style = LabelStyle.Warning }),
            (pin, pin with { Symbol = null }),
            (pin, pin with { Action = Command.PinCodexFiveHour }),
            (picker, picker with { Choices = [new(1, "Dark")] }),
            (chart, chart with { History = chart.History with { Days = [.. chart.History.Days, chart.History.Days[^1]] } }),
            (manual, manual with { ResetChoice = state.Choice(cards[1], 1) }),
            (consent, consent with { AutoReset = state.Automatic! with { AccountGeneration = new object() } })
        ];

        var updates = new PartUpdate[2];
        foreach (var (old, next) in cases)
        {
            var before = new PanelLayout(100, [label, old]);
            var after = new PanelLayout(100, [label with { Value = "New" }, next]);
            Assert.False(after.CanUpdateInPlace(before, updates), old.GetType().Name);
        }
    }
}
