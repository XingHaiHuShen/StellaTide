using System.Globalization;
using StellaTide.Application;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

public sealed class ActivityPanelTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static readonly CodexSessionActivity[] Sessions =
    [
        new("run", "t1", CodexTurnStatus.Running),
        new("done", "t2", CodexTurnStatus.Completed, Now.AddMinutes(-5)),
        new("failed", "t3", CodexTurnStatus.Failed),
        new("ask", "t4", CodexTurnStatus.WaitingForAnswer),
        new("unknown", "t5", CodexTurnStatus.Unknown),
        new("approve", "t6", CodexTurnStatus.WaitingForApproval),
        new("other", "t7", CodexTurnStatus.Running),
        new("old", "t8", CodexTurnStatus.Interrupted),
        new("approve", "t6", CodexTurnStatus.WaitingForApproval)
    ];

    private static PanelLayout Main(SessionPage? page) =>
        PanelLayout.Sessions(_ => page, 600, false);

    [Fact]
    public void ClockTicksReuseTheIconOrderUntilTheSessionSnapshotChanges()
    {
        using var list = new MacSessionList(() => { });
        var state = new MacActivityState { Sessions = Sessions };
        list.Update(state, Now);
        var states = list.IconStates;
        Assert.Equal(list.Sessions.Select(s => s.Status), states);
        Assert.Equal(7, states.Length);
        Assert.Equal(CodexTurnStatus.WaitingForApproval, states[0]);
        list.Update(state, Now.AddSeconds(1));
        Assert.Same(states, list.IconStates);
        list.Update(new() { Sessions = [Sessions[0]] }, Now.AddSeconds(2));
        Assert.Equal(CodexTurnStatus.Running, Assert.Single(list.IconStates));
        list.Update(new(), Now.AddSeconds(3));
        Assert.Empty(list.IconStates);
    }

    [Fact]
    public void OnlyTheVisiblePageRequestsNamesAndCloseDropsThem()
    {
        var reader = new Reader();
        using var list = new MacSessionList(() => { });
        list.Update(new() { Sessions = Sessions, Titles = reader }, Now);
        var hidden = list.Page(Now, false)!;
        Assert.Equal(7, hidden.Total);
        Assert.Equal(2, hidden.Count);
        Assert.Empty(reader.Calls);
        Assert.Equal("Session 01", hidden.Rows[0].Details.Title);
        var first = list.Page(Now, true)!;
        Assert.Equal(["approve", "ask", "done", "failed", "unknown", "run"], Assert.Single(reader.Calls));
        Assert.Equal("Title approve", first.Rows[0].Details.Title);
        Assert.Equal("Session 02", first.Rows[1].Details.Title);
        Assert.Equal("Completed · 5m ago", first.Rows[2].Details.Status);
        Assert.Equal("Running for 3s", list.Page(Now.AddSeconds(3), true)!.Rows[^1].Details.Status);
        Assert.Single(reader.Calls);
        Assert.DoesNotContain("Title", list.Summary);
        Assert.DoesNotContain("approve", list.Summary);
        Assert.Equal(6, Main(first).Parts.OfType<SessionDot>().Count());
        Assert.True(Main(first).CanUpdateInPlace(Main(hidden)));
        Assert.True(Main(list.Page(Now.AddSeconds(1), true)).CanUpdateInPlace(Main(first)));
        list.Move(1);
        var second = list.Page(Now, true)!;
        Assert.Equal(["other"], reader.Calls[1]);
        Assert.Equal("Title other", Assert.Single(second.Rows).Details.Title);
        Assert.False(Main(second).CanUpdateInPlace(Main(first)));
        list.Hide();
        var closed = list.Page(Now, false)!;
        Assert.Equal(0, closed.Index);
        Assert.Equal("Session 01", closed.Rows[0].Details.Title);
        Assert.Equal(2, reader.Calls.Count);
        reader.Prefix = "Renamed";
        Assert.Equal("Renamed approve", list.Page(Now, true)!.Rows[0].Details.Title);
        Assert.Equal(3, reader.Calls.Count);
        list.Update(new(), Now);
        Assert.Null(list.Page(Now, true));
        Assert.Empty(list.Summary);
        Assert.Empty(Main(null).Parts.OfType<SessionDot>());
    }

    [Fact]
    public void TemporaryDetailsCancelNamesButReturnToTheSameSessionPage()
    {
        var reader = new Reader { Delayed = new() };
        int renders = 0;
        using var list = new MacSessionList(() => renders++);
        list.Update(new() { Sessions = Sessions, Titles = reader }, Now);
        list.Move(1);
        var before = list.Page(Now, true)!;
        Assert.Equal(["other"], Assert.Single(reader.Calls));
        Assert.Equal(1, before.Index);
        list.ClearTitles();
        Assert.True(reader.Token.IsCancellationRequested);
        reader.Delayed.SetResult(new Dictionary<string, CodexSessionMetadata> { ["other"] = new("Late", "Codex") });
        Assert.Equal(0, renders);
        Assert.Equal(before.Rows, list.Page(Now, false)!.Rows);
        Assert.Single(reader.Calls);

        var next = new Reader { Prefix = "Current" };
        list.Update(new() { Sessions = Sessions, Titles = next }, Now);
        var returned = list.Page(Now, true)!;
        Assert.Equal(before.Index, returned.Index);
        Assert.Equal(["other"], Assert.Single(next.Calls));
        Assert.Equal("Current other", Assert.Single(returned.Rows).Details.Title);
        list.ClearTitles();
        list.Hide();
        Assert.Equal(0, list.Page(Now, false)!.Index);
    }

    [Fact]
    public void AShortViewportOnlyReadsTheTitlesOnItsSingleVisibleRow()
    {
        using var list = new MacSessionList(() => { });
        var reader = new Reader();
        list.Update(new() { Sessions = Sessions, Titles = reader }, Now);
        var page = PanelLayout.Sessions(size => list.Page(Now, true, size), 160, false);
        Assert.InRange(page.Height, 1, 160);
        Assert.Equal(["approve"], Assert.Single(reader.Calls));
        Assert.Single(page.Parts.OfType<SessionDot>());
        Assert.True(Button(page, Command.NextSessions).Enabled);
        Assert.False(Button(page, Command.PreviousSessions).Enabled);
        var locked = PanelLayout.Sessions(size => list.Page(Now, true, size), 160, true);
        Assert.All(locked.Parts.OfType<Control>(), control => Assert.False(control.Enabled));
    }

    [Fact]
    public void ResizingTheSessionPageReplacesTheTitleRequestAndKeepsTheCurrentSessionVisible()
    {
        var reader = new Reader { Delayed = new() };
        using var list = new MacSessionList(() => { });
        list.Update(new() { Sessions = Sessions, Titles = reader }, Now);
        list.Page(Now, visible: true, size: 4);
        Assert.Equal(["approve", "ask", "done", "failed"], Assert.Single(reader.Calls));
        var first = reader.Token;
        list.Move(1);
        Assert.True(first.IsCancellationRequested);
        var second = list.Page(Now, visible: true, size: 4)!;
        var pending = reader.Token;
        Assert.Equal(["unknown", "run", "other"], reader.Calls[^1]);
        var small = list.Page(Now, visible: true, size: 2)!;
        Assert.True(pending.IsCancellationRequested);
        Assert.Equal(["unknown", "run"], reader.Calls[^1]);
        Assert.Equal(2, small.Index);
        Assert.Equal(second.Rows[0], small.Rows[0]);
        Assert.Equal(4, small.Count);
        list.Page(Now, visible: true, size: 2);
        Assert.Equal(3, reader.Calls.Count);
        var large = list.Page(Now, visible: true)!;
        Assert.Contains(small.Rows[0], large.Rows);
        Assert.Equal(6, reader.Calls[^1].Length);
        list.Hide();
        Assert.True(reader.Token.IsCancellationRequested);
        reader.Delayed.SetResult(new Dictionary<string, CodexSessionMetadata>());
    }

    [Fact]
    public void ReorderingAndClosingDetachPendingTitleRepliesWithoutChangingTheLocalNumber()
    {
        var reader = new Reader { Delayed = new() };
        int renders = 0;
        using var list = new MacSessionList(() => renders++);
        list.Update(new() { Sessions = Sessions, Titles = reader }, Now);
        var page = list.Page(Now, true)!;
        var token = reader.Token;
        Assert.False(token.IsCancellationRequested);
        list.Update(new() { Sessions = [Sessions[0]], Titles = reader }, Now.AddSeconds(1));
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(page.Rows[^1].Details.Title, list.Page(Now, true)!.Rows[0].Details.Title);
        list.Hide();
        Assert.True(reader.Token.IsCancellationRequested);
        reader.Delayed.SetResult(new Dictionary<string, CodexSessionMetadata> { ["run"] = new("Late reply", "Codex") });
        Assert.Equal(0, renders);
        Assert.Equal("Session 06", list.Page(Now, false)!.Rows[0].Details.Title);
    }

    [Fact]
    public void AFailedLookupLeavesTheNumberAndDoesNotRetryOnEveryClockTick()
    {
        var reader = new Reader { Fail = true };
        using var list = new MacSessionList(() => { });
        list.Update(new() { Sessions = [Sessions[0]], Titles = reader }, Now);
        _ = list.Page(Now, true);
        var next = list.Page(Now.AddSeconds(1), true);
        Assert.Single(reader.Calls);
        Assert.Equal("Session 01", Assert.Single(next!.Rows).Details.Title);
    }

    [Theory]
    [InlineData("zh-CN", "钩子已安装", "钩子已移除", "重新检查", "取消")]
    [InlineData("en-US", "Hooks installed", "Hooks removed", "Check again", "Cancel")]
    public void CompletedChangesAndSocketFailuresKeepSeparateRecoveryActions(
        string culture, string installed, string removed, string check, string cancel)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            foreach (bool install in new[] { true, false })
            {
                var kind = install ? ActivityHookChangeKind.Install : ActivityHookChangeKind.Uninstall;
                var status = new ActivityHookSetupStatus(install ? ActivityHookSetupState.InstalledStatusUnavailable :
                    ActivityHookSetupState.NotInstalled, HasInstalledHandlers: install);
                var page = ActivitySetupPanel.Build(new(install, status, Issue: ActivityIssue.Setup) { PendingCheck = kind });
                CheckBounds(page);
                Assert.Contains(page.Parts.OfType<Caption>(), c => c.Value == (install ? installed : removed));
                Assert.Contains(page.Parts.OfType<Caption>(), c => c.Value.Contains("MAC_ACTIVITY_CHECK", StringComparison.Ordinal));
                Assert.Equal(check, Button(page, Command.CheckActivity).Name);
                Assert.True(Button(page, install ? Command.PreviewRemoval : Command.PreviewHooks).Enabled);
                var preview = ActivitySetupPanel.Build(new(Preview: new(kind, true, "synthetic")));
                Assert.Equal(cancel, Button(preview, Command.CancelHooks).Name);
            }

            var failure = ActivitySetupPanel.Build(new(true, new(ActivityHookSetupState.Active, HasInstalledHandlers: true),
                Issue: ActivityIssue.Listener) { SocketPathTooLong = true });
            CheckBounds(failure);
            Assert.Contains(failure.Parts.OfType<Caption>(), c => c.Value.Contains("MAC_ACTIVITY_PATH", StringComparison.Ordinal));
            Assert.True(Button(failure, Command.CheckActivity).Enabled);
            Assert.True(Button(failure, Command.PreviewRemoval).Enabled);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Theory]
    [InlineData("zh-CN", "会话监测", "确认安装并启用")]
    [InlineData("en-US", "Session monitoring", "Install and enable")]
    public void SetupAndAllSixStatusesFitInBothLanguages(string culture, string heading, string confirmation)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            foreach (var status in Enum.GetValues<ActivityHookSetupState>())
            {
                var activity = new MacActivityState(true, new(status, "private value", HasInstalledHandlers: true));
                var page = ActivitySetupPanel.Build(activity);
                CheckBounds(page);
                Assert.Contains(page.Parts.OfType<Caption>(), x => x.Value == heading);
                Assert.DoesNotContain(page.Parts.OfType<Caption>(), x => x.Value.Contains("private value", StringComparison.Ordinal));
                var removal = Button(page, Command.PreviewRemoval).Bounds;
                Assert.InRange(page.Height - removal.Y - removal.Height, 0, 20);
                if (status == ActivityHookSetupState.ApprovalRequired)
                    Assert.Contains(page.Parts.OfType<Caption>(), x => x.Value.Contains("/hooks", StringComparison.Ordinal));
                if (status == ActivityHookSetupState.HooksDisabled)
                    Assert.DoesNotContain(page.Parts.OfType<Control>(), x => x.Action == Command.PreviewHooks);
                Assert.DoesNotContain(page.Parts.OfType<Control>(), x => x.Action == Command.ApplyHooks);
                var busy = ActivitySetupPanel.Build(activity with { Busy = true });
                Assert.Equal(Command.ActivityBack, Assert.Single(busy.Parts.OfType<Control>(), x => x.Enabled).Action);
            }
            var preview = new ActivityHookChangePreview(ActivityHookChangeKind.Install, true, new string('x', 4096));
            var confirm = ActivitySetupPanel.Build(new(Preview: preview));
            CheckBounds(confirm);
            Assert.Equal(preview.ProposedContent, Assert.Single(confirm.Parts.OfType<ScrollText>()).Text);
            Assert.Contains(confirm.Parts.OfType<Control>(), x => x.Action == Command.ApplyHooks && x.Name == confirmation);
            using var list = new MacSessionList(() => { });
            list.Update(new() { Sessions = Sessions }, Now);
            var first = Main(list.Page(Now, true));
            CheckBounds(first);
            Assert.Equal(6, first.Parts.OfType<SessionDot>().Select(dot => dot.Status).Distinct().Count());
            Assert.True(first.Parts.OfType<Control>().Single(x => x.Action == Command.NextSessions).Enabled);
            list.Move(1);
            var second = Main(list.Page(Now, true));
            CheckBounds(second);
            Assert.False(second.Parts.OfType<Control>().Single(x => x.Action == Command.NextSessions).Enabled);
            list.Update(new() { Sessions = [Sessions[0]] }, Now);
            Assert.Equal(0, list.Page(Now, true)!.Index);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    internal sealed class Reader : ICodexSessionMetadataReader
    {
        internal List<string[]> Calls { get; } = [];
        internal string Prefix { get; set; } = "Title";
        internal bool Fail { get; init; }
        internal TaskCompletionSource<IReadOnlyDictionary<string, CodexSessionMetadata>>? Delayed { get; init; }
        internal CancellationToken Token { get; private set; }
        public Task<IReadOnlyDictionary<string, CodexSessionMetadata>> ReadAsync(
            IReadOnlyList<string> sessionIds, CancellationToken cancellationToken)
        {
            Calls.Add([.. sessionIds]);
            Token = cancellationToken;
            if (Fail) throw new IOException("Unavailable");
            return Delayed?.Task ?? Task.FromResult<IReadOnlyDictionary<string, CodexSessionMetadata>>(
                sessionIds.ToDictionary(id => id, id => new CodexSessionMetadata(id == "ask" ? null : $"{Prefix} {id}", "Codex CLI")));
        }
    }
}
