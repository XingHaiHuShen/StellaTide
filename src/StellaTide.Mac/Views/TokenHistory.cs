using System.Globalization;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Views.MacText;

namespace StellaTide.Mac.Views;

internal sealed record TokenPanel(Rect Box, TokenHistory History, TokenSelection Selection) : Part(Box);

internal sealed record TokenDay(string DateLabel, string Tick, string Value, string Tooltip, double Fraction);

internal sealed record TokenHistory(DateOnly Today, TokenDay[] Days, (string Label, string Value)[] Metrics, string Language)
{
    internal static TokenHistory From(TokenActivitySummary? activity, DateOnly today)
    {
        var calendar = TokenActivityPresentation.Calendar(activity?.DailyUsage ?? [], today, out long maximum);
        var culture = Strings.Current.Culture;
        var days = calendar.Select(entry =>
        {
            var (date, usage, fraction) = entry;
            var label = date == today ? Text("今天", "Today") : date.ToString(Text("M月d日", "MMM d"), culture);
            var tick = date.ToString("M/d", CultureInfo.InvariantCulture);
            var value = usage is null ? "—" : Strings.Format("Token_Count", usage.Tokens.ToString("N0", culture));
            var tooltip = date.ToString("D", culture) + " · " + value;
            if (usage is { Tokens: > 0 })
                tooltip += " · " + Strings.Format("Token_ChartPeak", Math.Round(100d * usage.Tokens / maximum));
            return new TokenDay(label, tick, value, tooltip, fraction);
        }).ToArray();
        var metrics = TokenActivityPresentation.Metrics(activity)
            .Select(metric => (metric.Label, metric.Value ?? "—")).ToArray();
        return new(today, days, metrics, culture.Name);
    }
}

internal enum TokenPointer { Move, Exit, Down, Drag, Up }

// A fixed historical date stays selected across midnight. The last cell always follows today.
internal sealed class TokenSelection
{
    private DateOnly? _pinned;
    private int? _preview;
    private bool _dragging;

    internal bool Summary { get; set; }

    internal int PinnedIndex(TokenHistory history)
    {
        var last = history.Days.Length - 1;
        if (_pinned is not { } date) return last;
        int index = last - (history.Today.DayNumber - date.DayNumber);
        if (index >= 0 && index <= last) return index;
        _pinned = null;
        return last;
    }

    internal int Index(TokenHistory history) => _preview ?? PinnedIndex(history);

    internal void Select(TokenHistory history, int index)
    {
        CancelPreview();
        int last = history.Days.Length - 1;
        _pinned = index >= last ? null : history.Today.AddDays(Math.Max(0, index) - last);
    }

    internal void Pointer(TokenHistory history, TokenPointer action, double x, double width)
    {
        if (action == TokenPointer.Exit)
        {
            if (!_dragging) CancelPreview();
            return;
        }
        if (!double.IsFinite(x) || !double.IsFinite(width) || width <= 0) return;
        int count = history.Days.Length;
        int index = Math.Min(count - 1, (int)(Math.Clamp(x / width, 0, 1) * count));
        switch (action)
        {
            case TokenPointer.Down:
                _dragging = true;
                _preview = index;
                break;
            case TokenPointer.Move when !_dragging:
            case TokenPointer.Drag when _dragging:
                _preview = index;
                break;
            case TokenPointer.Up when _dragging:
                Select(history, index);
                break;
        }
    }

    internal void CancelPreview()
    {
        _dragging = false;
        _preview = null;
    }
}
