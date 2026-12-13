using StellaTide.Application;
using Point = System.Windows.Point;

namespace StellaTide.Views.Controls;

internal static class TaskbarActivityLayout
{
    internal const int MaximumDots = 25;
    private const double Center = 8;

    internal enum Ring { Center, Inner, Outer }

    internal readonly record struct Dot(Point Position, double Diameter, Ring Ring);

    // Reserve the leading positions for one approval, then one question. Other non-running sessions
    // retain their order, then the running wave fills the rest of the pattern.
    internal static CodexTurnStatus[] Order(IReadOnlyList<CodexSessionActivity> sessions)
    {
        var statuses = new CodexTurnStatus[sessions.Count];
        var index = 0;
        foreach (var session in sessions)
        {
            if (session.Status != CodexTurnStatus.Running)
            {
                statuses[index++] = session.Status;
            }
        }
        Array.Fill(statuses, CodexTurnStatus.Running, index, statuses.Length - index);
        MoveFirstToFront(CodexTurnStatus.WaitingForAnswer);
        MoveFirstToFront(CodexTurnStatus.WaitingForApproval);
        return statuses;

        void MoveFirstToFront(CodexTurnStatus status)
        {
            var first = Array.IndexOf(statuses, status);
            if (first > 0)
            {
                Array.Copy(statuses, 0, statuses, 1, first);
                statuses[0] = status;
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
                var distance = (current[to].Position - previous[from].Position).Length;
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
