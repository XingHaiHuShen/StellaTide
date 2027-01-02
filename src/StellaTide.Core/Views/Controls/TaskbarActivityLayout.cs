using StellaTide.Application;

namespace StellaTide.Views.Controls;

internal static class TaskbarActivityLayout
{
    internal const int MaximumDots = 25;
    internal const int Size = 16;
    internal const int MoveDurationMs = 260;
    internal const int BreathingPeriodMs = 2100;
    internal const int BreathingFramesPerSecond = 24;
    internal const double MinimumOpacity = 0.5;
    private const double Center = Size / 2d;

    internal enum Ring { Center, Inner, Outer }

    // Both renderers use an origin at the upper left of the 16-point pattern.
    internal readonly record struct Point(double X, double Y)
    {
        internal double DistanceTo(Point other) => double.Hypot(X - other.X, Y - other.Y);
    }

    internal readonly record struct Dot(Point Position, double Diameter, Ring Ring);

    internal static int Color(CodexTurnStatus status, bool dark) => status switch
    {
        CodexTurnStatus.Running => dark ? 0xF2F2F2 : 0x202124,
        CodexTurnStatus.WaitingForApproval => dark ? 0xC7A2FF : 0x783FCA,
        CodexTurnStatus.WaitingForAnswer or CodexTurnStatus.WaitingForAction => dark ? 0x42E5ED : 0x007387,
        CodexTurnStatus.Completed => dark ? 0x59D98E : 0x168247,
        CodexTurnStatus.Failed => dark ? 0xFF737D : 0xD52E40,
        _ => dark ? 0xFFAD3B : 0xBF6500
    };

    internal static bool HasWave(int count, int running) =>
        running > 0 && (count <= MaximumDots || running == count);

    internal static long WavePhase(long elapsedMs, int index, int running) =>
        elapsedMs % BreathingPeriodMs + BreathingPeriodMs - BreathingPeriodMs * index / running;

    internal static CodexSessionActivity[] DisplaySessions(IReadOnlyList<CodexSessionActivity> sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0) return [];
        var seen = new HashSet<string>(sessions.Count, StringComparer.Ordinal);
        var visible = new CodexSessionActivity[sessions.Count];
        int count = 0;
        for (int i = 0; i < sessions.Count; i++)
        {
            var item = sessions[i];
            if (item.Status != CodexTurnStatus.Interrupted && seen.Add(item.SessionId))
                visible[count++] = item;
        }
        if (count != visible.Length) Array.Resize(ref visible, count);
        return visible;
    }

    // The Windows tooltip keeps arrival order while the dots use priority
    // order. Filter once and leave the tooltip's snapshot untouched.
    internal static CodexTurnStatus[] Order(IReadOnlyList<CodexSessionActivity> sessions,
        out CodexSessionActivity[] visible)
    {
        visible = DisplaySessions(sessions);
        return Array.ConvertAll(OrderVisible(visible), s => s.DotStatus);
    }

    internal static CodexSessionActivity[] OrderedSessions(IReadOnlyList<CodexSessionActivity> sessions) =>
        OrderVisible(DisplaySessions(sessions));

    // Reserve the leading positions for one approval, then one question. Other non-running sessions
    // retain their order, then the running wave fills the rest of the pattern.
    private static CodexSessionActivity[] OrderVisible(CodexSessionActivity[] visible)
    {
        var running = visible.Count(s => s.Status == CodexTurnStatus.Running);
        if (running == visible.Length) return visible;

        var ordered = new CodexSessionActivity[visible.Length];
        int next = 0, wave = visible.Length - running;
        foreach (var item in visible)
        {
            if (item.Status == CodexTurnStatus.Running) ordered[wave++] = item;
            else ordered[next++] = item;
        }
        MoveFirstToFront(CodexTurnStatus.WaitingForAnswer);
        MoveFirstToFront(CodexTurnStatus.WaitingForApproval);
        return ordered;

        void MoveFirstToFront(CodexTurnStatus status)
        {
            var first = Array.FindIndex(ordered, s => s.DotStatus == status);
            if (first > 0)
            {
                var session = ordered[first];
                Array.Copy(ordered, 0, ordered, 1, first);
                ordered[0] = session;
            }
        }
    }

    internal static Dot[] Create(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > MaximumDots)
        {
            return [];
        }
        if (count <= 1)
        {
            return [new(new(Center, Center), count == 0 ? 3.75 : 5.25, Ring.Center)];
        }

        var points = new Dot[count];
        var next = 0;
        if (count <= 8)
        {
            ReadOnlySpan<double> radii = [3.25, 4.25, 4.85, 5.42, 5.88, 6.07, 6.3];
            ReadOnlySpan<double> diameters = [4.25, 4, 3.9, 3.75, 3.6, 3.3, 3.1];
            AddRing(count, radii[count - 2], diameters[count - 2], Ring.Outer, count == 2 ? -Math.PI / 2 : 0);
            return points;
        }

        // Inner count, inner radius, outer radius, dot diameter in DIPs.
        // Growing the pattern changes only one ring's population at a time.
        var (inner, innerRadius, outerRadius, diameter) = count switch
        {
            9 => (0, 0.0, 6.30, 3.10),
            10 => (2, 2.15, 6.45, 2.84),
            11 => (2, 3.35, 6.70, 2.32),
            12 => (3, 3.35, 6.70, 2.32),
            <= 15 => (4, 3.35, 6.70, 2.32),
            <= 17 => (5, 3.35, 6.70, 2.32),
            <= 19 => (6, 3.35, 6.70, 2.32),
            20 => (6, 3.35, 6.76, 2.20),
            21 => (7, 3.48, 6.78, 2.08),
            22 => (7, 3.50, 6.80, 2.00),
            23 => (8, 3.56, 6.84, 1.84),
            24 => (8, 3.56, 6.87, 1.82),
            _ => (8, 3.56, 6.90, 1.80)
        };

        // At ten the center splits vertically. The second position stays at the top.
        if (count != 10)
        {
            points[next++] = new(new(Center, Center), count >= 20 ? 2.45 : diameter, Ring.Center);
        }
        AddRing(inner, innerRadius, diameter, Ring.Inner, count == 10 ? Math.PI : 0);
        var outer = count - next;
        // Start the outer sweep on the spoke nearest the last inner position.
        var spoke = inner == 0 || count == 10 ? 0 :
            Math.Round((inner - 1.0) * outer / inner, MidpointRounding.AwayFromZero);
        AddRing(outer, outerRadius, diameter, Ring.Outer, spoke * Math.Tau / outer);
        return points;

        void AddRing(int size, double radius, double dotSize, Ring ring, double offset)
        {
            for (var i = 0; i < size; i++)
            {
                var (sin, cos) = Math.SinCos(offset + Math.Tau * i / size);
                points[next++] = new(new(Center + radius * sin, Center - radius * cos), dotSize, ring);
            }
        }
    }

    // Keep nearby positions in the same ring when a point is added or removed.
    // Matching by index instead makes the whole ring spin past the new point.
    internal static int[] Match(Dot[] previous, Dot[] current)
    {
        var candidates = new List<(double Distance, int From, int To)>();
        for (var to = 0; to < current.Length; to++)
        {
            for (var from = 0; from < previous.Length; from++)
            {
                var distance = current[to].Position.DistanceTo(previous[from].Position);
                var sameRing = current[to].Ring == previous[from].Ring;
                if (distance < 3.4 && (sameRing || current[to].Ring == Ring.Center || previous[from].Ring == Ring.Center))
                {
                    candidates.Add((sameRing ? distance : distance + 4, from, to));
                }
            }
        }
        candidates.Sort();
        var matches = new int[current.Length];
        Array.Fill(matches, -1);
        var used = new bool[previous.Length];
        foreach (var (_, from, to) in candidates)
        {
            if (!used[from] && matches[to] < 0)
            {
                used[from] = true;
                matches[to] = from;
            }
        }
        return matches;
    }
}
