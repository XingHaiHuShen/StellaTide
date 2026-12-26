using System.Globalization;
using System.Runtime.InteropServices;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Mac.Views;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using static StellaTide.Mac.Tests.PanelLayoutChecks;

namespace StellaTide.Mac.Tests;

internal sealed class NativeCreditsChecks
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern nint HitTest(nint view, nint selector, Pair point);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern double PointSize(nint font, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern Pair CellSize(nint cell, nint selector, Rect bounds);

    private Command? _action;

    internal void RecordAction(nint self, nint command, nint sender) => _action = (Command)(int)Get(sender, "tag");

    internal void Run(NativePanel panel, nint host, QuotaPanel quota, Reading reading, Func<Rect> measure)
    {
        var previous = Strings.Current.Culture;
        Assert.InRange(panel.AvailableHeight, 1, 600);
        try
        {
            foreach (var locale in new[] { "en-US", "zh-CN" })
            {
                Strings.Current.SetCulture(CultureInfo.GetCultureInfo(locale));
                CheckPages(panel, host, quota, reading, measure);
            }
        }
        finally { Strings.Current.SetCulture(previous); }
    }

    private void CheckPages(NativePanel panel, nint host, QuotaPanel quota, Reading reading, Func<Rect> measure)
    {
        var now = new DateTimeOffset(new DateTime(2030, 12, 30, 10, 0, 0, DateTimeKind.Local));
        var credits = new CreditDetails(new(true, false, "25"), new("20", "100", 80, now.AddDays(1)),
            new(8, Enumerable.Range(1, 8).Select(i => now.AddDays(i)).ToArray()),
            Enumerable.Range(1, 8).Select(i => new ModelLimit($"Model {i}",
                new("5-hour", 35, 300, now.AddHours(2)))).ToArray());
        var home = PanelLayout.Build(quota, reading, false, null, false, credits: credits, now: now);
        var link = Assert.Single(home.Parts.OfType<CreditLink>());
        int index = home.Parts.IndexOf(link);
        var window = Get(host, "window");

        nint Display(PanelLayout layout, Command? focus = null)
        {
            CheckBounds(layout);
            panel.Display(layout, focus);
            Assert.Equal(layout.Height, (int)measure().Height);
            var page = Get(Get(host, "subviews"), "lastObject");
            var children = Get(page, "subviews");
            Assert.Equal(layout.Parts.Count, (int)Get(children, "count"));
            return children;
        }

        var initial = Display(home, Command.Credits);
        var row = Get(initial, "objectAtIndex:", index);
        var children = Get(row, "subviews");
        var title = Get(children, "firstObject");
        var value = Get(children, "objectAtIndex:", 1);
        var arrow = Get(children, "objectAtIndex:", 2);
        var button = Get(children, "lastObject");
        Assert.True(Flag(button, "isKindOfClass:", Class("NSButton")));
        Assert.Equal(link.Title, Managed(Get(title, "stringValue")));
        Assert.Equal(14, FontSize(title));
        Assert.Equal(12, FontSize(value));
        Assert.Equal(2, (int)Get(value, "alignment"));
        Assert.NotEqual(0, Get(arrow, "image"));
        foreach (var view in new[] { title, value, arrow }) Assert.False(Flag(view, "isAccessibilityElement"));
        Assert.True(IntrinsicSize(title).X <= GetRect(title, "frame").Width);
        Assert.True(GetRect(value, "frame").X > GetRect(title, "frame").Width);
        var frame = GetRect(row, "frame");
        Assert.Equal(new Rect(0, 0, frame.Width, frame.Height), GetRect(button, "frame"));
        foreach (var x in new[] { 1, frame.Width / 2, frame.Width - 1 })
            Assert.Equal(button, HitTest(row, Sel("hitTest:"), new(frame.X + x, frame.Y + frame.Height / 2)));
        CheckFocus(button);

        void UpdateLink(string full, string shortValue, string expected, bool enabled = true)
        {
            var next = home with { Parts = [.. home.Parts] };
            next.Parts[index] = link with { Value = full, CompactDate = null, ShortValue = shortValue, Enabled = enabled };
            var before = Get(window, "firstResponder");
            bool wasEnabled = Flag(button, "isEnabled");
            Assert.Equal(row, Get(Display(next), "objectAtIndex:", index));
            if (wasEnabled && enabled) Assert.Equal(before, Get(window, "firstResponder"));
            Assert.Equal(expected, Managed(Get(value, "stringValue")));
            Assert.True(IntrinsicSize(value).X <= GetRect(value, "frame").Width);
            Assert.Equal($"{link.Title} · {full}", Managed(Get(button, "toolTip")));
            Assert.Equal(Managed(Get(button, "toolTip")), Managed(Get(button, "accessibilityLabel")));
            Assert.Equal(enabled, Flag(button, "isEnabled"));
        }

        UpdateLink(new string('9', 90), "25", "25");
        UpdateLink("24", "—", "24");
        UpdateLink("24", "—", "24", enabled: false);
        UpdateLink("25", "—", "25");
        var today = PanelLayout.Build(quota, reading, false, null, false, credits: credits with
        {
            Resets = new(2, [now.AddHours(2), now.AddDays(1)])
        }, now: now);
        var todayLink = Assert.Single(today.Parts.OfType<CreditLink>());
        Assert.Equal(row, Get(Display(today), "objectAtIndex:", index));
        Assert.Contains(Managed(Get(value, "stringValue")), new[] { todayLink.Value, todayLink.CompactDate });
        Assert.True(IntrinsicSize(value).X <= GetRect(value, "frame").Width);
        Click(button, Command.Credits);
        var details = CreditPanel.Build(credits, quota, now);
        var fields = Display(details, Command.CreditsBack);
        var back = Get(fields, "objectAtIndex:", details.Parts.IndexOf(Button(details, Command.CreditsBack)));
        CheckFocus(back);
        foreach (var command in new[] { Command.NextCredits, Command.NextModels })
        {
            var control = Button(details, command);
            Click(Get(fields, "objectAtIndex:", details.Parts.IndexOf(control)), command);
        }

        foreach (string text in new[] { new string('W', 90), "12" })
        {
            var changed = details with { Parts = [.. details.Parts] };
            for (int i = 0; i < changed.Parts.Count; i++)
                if (changed.Parts[i] is Caption { Style: LabelStyle.Detail or LabelStyle.DetailValue } label)
                    changed.Parts[i] = label with { Value = text };
            var before = Get(window, "firstResponder");
            var updated = Display(changed);
            Assert.Equal(before, Get(window, "firstResponder"));
            foreach (var style in new[] { LabelStyle.Detail, LabelStyle.DetailValue })
            {
                int i = changed.Parts.FindIndex(part => part is Caption caption && caption.Style == style);
                Assert.True(i >= 0);
                var field = Get(updated, "objectAtIndex:", i);
                Assert.Equal(Get(fields, "objectAtIndex:", i), field);
                Assert.Equal(text, Managed(Get(field, "toolTip")));
                Assert.Equal(text, Managed(Get(field, "accessibilityLabel")));
                Assert.Equal(text, Managed(Get(field, "stringValue")));
                Assert.Equal(5, (int)Get(field, "lineBreakMode"));
                Assert.Equal(text.Length == 2 ? 13 : 11, FontSize(field));
                if (((Caption)changed.Parts[i]).Right) Assert.Equal(2, (int)Get(field, "alignment"));
            }
        }

        var twoPages = credits with
        {
            Resets = new(3, [now.AddHours(1), now.AddHours(2), now.AddHours(3)]),
            Models = credits.Models.Take(3).ToArray()
        };
        var pages = new CreditPages();
        foreach (var (next, previous) in new[] { (Command.NextCredits, Command.PreviousCredits),
            (Command.NextModels, Command.PreviousModels) })
        {
            pages.Move(next);
            var end = CreditPanel.Build(twoPages, quota, now, pages);
            var reverse = Get(Display(end, next), "objectAtIndex:", end.Parts.IndexOf(Button(end, previous)));
            CheckFocus(reverse);
            Click(reverse, previous);
            pages.Move(previous);
            var start = CreditPanel.Build(twoPages, quota, now, pages);
            CheckFocus(Get(Display(start, previous), "objectAtIndex:", start.Parts.IndexOf(Button(start, next))));
        }
        Click(Get(Display(details), "objectAtIndex:", details.Parts.IndexOf(Button(details, Command.CreditsBack))),
            Command.CreditsBack);
        var returned = Get(Display(home, Command.Credits), "objectAtIndex:", index);
        CheckFocus(Get(Get(returned, "subviews"), "lastObject"));

        var compact = PanelLayout.Build(quota, reading, false, null, false,
            credits: credits, now: now, availableHeight: home.Height - 1);
        var entry = Button(compact, Command.Credits);
        int iconIndex = compact.Parts.IndexOf(entry);
        var icon = Get(Display(compact, Command.Credits), "objectAtIndex:", iconIndex);
        Assert.NotEqual(0, Get(icon, "image"));
        CheckFocus(icon);
        var refreshed = compact with { Parts = [.. compact.Parts] };
        refreshed.Parts[iconIndex] = entry with { Name = link.Title + " · 24" };
        var focused = Get(window, "firstResponder");
        Assert.Equal(icon, Get(Display(refreshed), "objectAtIndex:", iconIndex));
        Assert.Equal(focused, Get(window, "firstResponder"));
        Assert.Equal(link.Title + " · 24", Managed(Get(icon, "toolTip")));
        Assert.Equal(link.Title + " · 24", Managed(Get(icon, "accessibilityLabel")));
        Click(icon, Command.Credits);

        var plain = PanelLayout.Build(quota, reading, false, null, false);
        var refresh = Get(Display(plain, Command.Credits), "objectAtIndex:", plain.Parts.IndexOf(Button(plain, Command.Refresh)));
        CheckFocus(refresh);
        var loading = PanelLayout.Build(quota, new Reading(), false, null, false);
        var settings = Get(Display(loading, Command.Credits), "objectAtIndex:", loading.Parts.IndexOf(Button(loading, Command.Settings)));
        CheckFocus(settings);
        CheckManual(panel, Display, quota, now);
        CheckUsage(panel, Display);
    }

    private void CheckManual(NativePanel panel, Func<PanelLayout, Command?, nint> display,
        QuotaPanel quota, DateTimeOffset now)
    {
        nint[] Show(MacResetState state)
        {
            var page = CreditPanel.Build(state.Source!.ReadOnlyDetails!, quota, now, state: state);
            var views = display(page, Command.CreditsBack);
            var buttons = new List<nint>();
            for (int i = 0; i < page.Parts.Count; i++)
            {
                if (page.Parts[i] is not Control { Action: Command.UseReset } control) continue;
                var view = Get(views, "objectAtIndex:", i);
                Assert.InRange(IntrinsicSize(view).X, 1, control.Bounds.Width);
                Assert.Equal(control.Enabled, Flag(view, "isEnabled"));
                Assert.Equal(control.AccessibleName, Managed(Get(view, "accessibilityLabel")));
                Assert.Equal(control.AccessibleName, Managed(Get(view, "toolTip")));
                Assert.DoesNotContain(MacResetPanelTests.Marker, control.AccessibleName);
                Assert.Same(control.ResetChoice, panel.ResetControl(view)?.ResetChoice);
                if (control.ResetChoice is not { } choice) continue;
                Click(view, Command.UseReset); // Only the synthetic target receives the action.
                CheckPrompt(ResetText.Manual(choice, now));
                buttons.Add(view);
            }
            return buttons.ToArray();
        }

        var state = MacResetPanelTests.Ready(now);
        var buttons = Show(state);
        Assert.Equal(2, buttons.Length);
        var cards = state.Source!.ResetLimits.ResetCredits!.Credits!;
        Assert.Equal(cards[0].ExpiresAt, cards[1].ExpiresAt);
        for (int i = 0; i < buttons.Length; i++)
            Assert.Same(cards[i], panel.ResetControl(buttons[i])!.ResetChoice!.Credit);
        var old = Get(buttons[0], "retain");
        try
        {
            var retry = Assert.Single(Show(state with
            {
                Pending = true, Original = new(cards[1].Id, null, ManualExpiry: cards[1].ExpiresAt)
            }));
            Assert.Null(panel.ResetControl(old));
            Assert.True(panel.ResetControl(retry)!.ResetChoice!.RetryPending);
        }
        finally { Send(old, "release"); }
        var count = Assert.Single(Show(MacResetPanelTests.Ready(now, byCount: true)));
        Assert.Null(panel.ResetControl(count)!.ResetChoice!.Credit);
        CheckPrompt(ResetText.Enable);
    }

    private static void CheckPrompt(ResetPrompt prompt)
    {
        var alert = Dialogs.ResetAlert(prompt);
        Assert.NotEqual(0, Get(alert, "window"));
        Assert.Equal(prompt.Title, Managed(Get(alert, "messageText")));
        Assert.Equal(prompt.Explanation, Managed(Get(alert, "informativeText")));
        Assert.DoesNotContain(MacResetPanelTests.Marker, prompt.Explanation);
        var buttons = Get(alert, "buttons");
        Assert.Equal(2, (int)Get(buttons, "count"));
        var cancel = Get(buttons, "firstObject");
        var confirm = Get(buttons, "lastObject");
        Assert.Equal(ResetPrompt.Cancel, Managed(Get(cancel, "title")));
        Assert.Equal("\r", Managed(Get(cancel, "keyEquivalent")));
        Assert.Equal(prompt.Confirm, Managed(Get(confirm, "title")));
        Assert.Equal("", Managed(Get(confirm, "keyEquivalent")));
    }

    private void CheckUsage(NativePanel panel, Func<PanelLayout, Command?, nint> display)
    {
        var plugins = new MacPanelPlugins(7, _ => Assert.Fail(), _ => Assert.Fail());
        try
        {
            var modules = PluginSettingsPanel.Build(plugins.Catalog, handingOff: false);
            var entry = Button(modules, Command.UsageSettings);
            var link = Get(display(modules, null), "objectAtIndex:", modules.Parts.IndexOf(entry));
            Assert.InRange(IntrinsicSize(link).X, 1, entry.Bounds.Width);
            Click(link, Command.UsageSettings);
        }
        finally { plugins.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

        nint Show(MacResetState state, bool handingOff = false)
        {
            var layout = PluginSettingsPanel.Usage(state, handingOff);
            var toggle = Button(layout, Command.ToggleAutoReset);
            var children = display(layout, toggle.Enabled ? Command.ToggleAutoReset : null);
            for (int i = 0; i < layout.Parts.Count; i++)
            {
                var view = Get(children, "objectAtIndex:", i);
                if (layout.Parts[i] is Caption { Style: LabelStyle.Hint or LabelStyle.Warning } hint)
                {
                    var wrapped = CellSize(Get(view, "cell"), Sel("cellSizeForBounds:"),
                        new(0, 0, hint.Bounds.Width, 1000));
                    Assert.InRange(wrapped.Y, 1, hint.Bounds.Height);
                }
                else if (layout.Parts[i] is Control control)
                {
                    Assert.Equal(control.Name, Managed(Get(view, "title")));
                    Assert.Equal(control.Enabled, Flag(view, "isEnabled"));
                    Assert.InRange(IntrinsicSize(view).X, 1, control.Bounds.Width);
                    Assert.Equal((int)control.Action, (int)Get(view, "tag"));
                    if (control.Action != Command.ToggleAutoReset) Assert.Null(panel.ResetControl(view));
                }
            }
            var button = Get(children, "objectAtIndex:", layout.Parts.IndexOf(toggle));
            Assert.Equal(toggle.Checked == true, Get(button, "state") == 1);
            if (toggle.Enabled)
            {
                Assert.Same(state.Automatic, panel.ResetControl(button)?.AutoReset);
                CheckFocus(button);
            }
            else Assert.Null(panel.ResetControl(button));
            return button;
        }

        var off = new AutoResetState(true, false, null, false, null) { AccountGeneration = new object() };
        var original = Get(Show(new(off, Ready: true)), "retain");
        try
        {
            Click(original, Command.ToggleAutoReset);
            Assert.Equal(1, (int)Get(original, "state"));
            Show(new(off with { AccountGeneration = new object() }, Ready: true));
            Assert.Null(panel.ResetControl(original));
        }
        finally { Send(original, "release"); }

        var on = off with { Enabled = true };
        var revoke = Show(new(on with { IsRunning = true }, Busy: true));
        Click(revoke, Command.ToggleAutoReset);
        Assert.Equal(0, (int)Get(revoke, "state"));
        Show(new());
        Show(new(off with { PreferenceError = true }, Ready: true));
        Show(new(off, Ready: true, StorageError: true));
        Show(new(on, Ready: true), handingOff: true);
        Show(new(on, Ready: true, Pending: true));
        var due = DateTimeOffset.UnixEpoch.AddDays(1);
        Show(new(on with { NextAttemptAt = due, LastResult = RateLimitResetUseStatus.TimedOut },
            Ready: true, Pending: true) { Original = new("fixture", due.AddSeconds(20), 1, due) });
        var page = PluginSettingsPanel.Usage(new(off, Ready: true), handingOff: false);
        var controls = display(page, Command.PluginSettings);
        foreach (var action in new[] { Command.PluginSettings, Command.Settings })
            Click(Get(controls, "objectAtIndex:", page.Parts.IndexOf(Button(page, action))), action);
    }

    private static double FontSize(nint field) => PointSize(Get(field, "font"), Sel("pointSize"));

    private void Click(nint button, Command expected)
    {
        Assert.True(Flag(button, "isEnabled"));
        Assert.Equal(Sel("performAction:"), Get(button, "action"));
        _action = null;
        Send(button, "performClick:", 0);
        Assert.Equal(expected, _action);
    }

    private static void CheckFocus(nint button)
    {
        // Respect the Mac's keyboard navigation preference without changing it.
        if (Flag(button, "acceptsFirstResponder"))
            Assert.Equal(button, Get(Get(button, "window"), "firstResponder"));
    }
}
