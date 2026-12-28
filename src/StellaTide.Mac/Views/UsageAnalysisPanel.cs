using StellaTide.Application;
using StellaTide.Mac.Infrastructure.AppKit;
using StellaTide.Views.ViewModels;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Views;

// Hit rate uses a neutral bar at every percentage. VoiceOver reads the numeric label.
internal sealed record AnalysisHitBar(Rect Box, double? Fraction) : Part(Box)
{
    internal nint Create()
    {
        var bar = View(Class("NSProgressIndicator"), default);
        Set(bar, "setIndeterminate:", false);
        Send(bar, "setControlSize:", 1);
        Real(bar, "setMaxValue:", 1);
        Set(bar, "setAccessibilityElement:", false);
        Update(bar);
        return bar;
    }

    internal void Update(nint bar)
    {
        Set(bar, "setHidden:", !Fraction.HasValue);
        Real(bar, "setDoubleValue:", Fraction ?? 0);
    }
}

internal sealed record AnalysisRangePicker(Rect Box, string Name, string Today, string Week, string Period,
    QuotaSource Source, UsageAnalysisRange Range, bool Enabled) : Part(Box)
{
    private static readonly UsageAnalysisRange[] Ranges =
        [UsageAnalysisRange.Today, UsageAnalysisRange.Last7Days, UsageAnalysisRange.Last28Days];

    internal int Selected => Array.IndexOf(Ranges, Range);
    internal UsageAnalysisRange? Selection(nint segment) =>
        Enabled && segment >= 0 && segment < Ranges.Length ? Ranges[segment] : null;

    internal nint CreatePicker(nint target)
    {
        var picker = View(Class("NSSegmentedControl"), default);
        Send(picker, "setSegmentCount:", Ranges.Length);
        Send(picker, "setLabel:forSegment:", Str(Today), 0);
        Send(picker, "setLabel:forSegment:", Str(Week), 1);
        Send(picker, "setLabel:forSegment:", Str(Period), 2);
        Send(picker, "setSelectedSegment:", Selected);
        Send(picker, "setAccessibilityLabel:", Str(Name));
        Send(picker, "setTarget:", target);
        Send(picker, "setAction:", Sel("selectAnalysisRange:"));
        Set(picker, "setEnabled:", Enabled);
        NativePanel.FitControl(picker, Bounds.Width);
        return picker;
    }
}

internal sealed partial record PanelLayout
{
    private static int AddAnalysis(List<Part> parts, int y, UsageAnalysisPresentation analysis, bool edit)
    {
        parts.Add(new Rule(new(Inset, y, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 13, 112, 22), analysis.Title, LabelStyle.Limit));
        parts.Add(new AnalysisRangePicker(new(134, y + 8, 200, 30), analysis.Title,
            analysis.TodayLabel, analysis.WeekLabel, analysis.PeriodLabel, analysis.Source, analysis.Range, edit));
        parts.Add(new Caption(new(Inset, y + 42, Inner, 18), analysis.ScopeNote, LabelStyle.Note));
        parts.Add(new Caption(new(Inset, y + 72, 118, 21), analysis.HitRateLabel, LabelStyle.Limit));
        parts.Add(new AnalysisHitBar(new(142, y + 75, 108, 12), analysis.HitFraction));
        parts.Add(new Caption(new(254, y + 68, 80, 26), analysis.HitRate, LabelStyle.Value, true));
        y += 100;

        bool money = false;
        foreach (var metric in analysis.Metrics)
        {
            if (metric.Money && !money)
            {
                parts.Add(new Rule(new(Inset, y + 3, Inner, 1)));
                y += 12;
                money = true;
            }
            int indent = metric.Detail ? 14 : 0;
            parts.Add(new Caption(new(Inset + indent, y, 188 - indent, 19), metric.Label,
                metric.Detail ? LabelStyle.Note : LabelStyle.Detail));
            parts.Add(new Caption(new(214, y, 120, 19), metric.Value,
                metric.Detail ? LabelStyle.Detail : LabelStyle.DetailValue, true));
            y += 22;
        }

        // Keep the document height stable when data arrives or a range changes.
        parts.Add(new Rule(new(Inset, y + 3, Inner, 1)));
        parts.Add(new Caption(new(Inset, y + 12, Inner, 68),
            $"{analysis.Coverage}\n{analysis.Assumptions}", LabelStyle.Hint));
        return y + 90;
    }
}
