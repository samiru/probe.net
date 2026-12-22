namespace Probe.Analysis;

public readonly record struct IntervalUnionResult(
    long ExclusiveTicks,
    long ChildrenUnionTicks,
    long ParallelOverlapTicks);

public static class IntervalUnionCalculator
{
    /// <summary>
    /// Computes exclusive elapsed ticks inside [parentStart, parentEnd] using the union of
    /// direct child execution intervals. Never subtracts raw child sums so concurrent Task.WhenAll
    /// children remain accurate and non-negative.
    /// </summary>
    public static IntervalUnionResult Compute(
        long parentStart,
        long parentEnd,
        IEnumerable<(long Start, long End)> childIntervals)
    {
        var parentLength = Math.Max(0L, parentEnd - parentStart);
        if (parentLength == 0)
        {
            return new IntervalUnionResult(0, 0, 0);
        }

        var clamped = new List<(long Start, long End)>();
        long sumClamped = 0;

        foreach (var (start, end) in childIntervals)
        {
            var cStart = Math.Max(parentStart, start);
            var cEnd = Math.Min(parentEnd, end);
            if (cEnd > cStart)
            {
                clamped.Add((cStart, cEnd));
                sumClamped += cEnd - cStart;
            }
        }

        if (clamped.Count == 0)
        {
            return new IntervalUnionResult(parentLength, 0, 0);
        }

        clamped.Sort(static (a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        long unionTicks = 0;
        var currentStart = clamped[0].Start;
        var currentEnd = clamped[0].End;

        for (var i = 1; i < clamped.Count; i++)
        {
            var next = clamped[i];
            if (next.Start <= currentEnd)
            {
                if (next.End > currentEnd)
                {
                    currentEnd = next.End;
                }
            }
            else
            {
                unionTicks += currentEnd - currentStart;
                currentStart = next.Start;
                currentEnd = next.End;
            }
        }

        unionTicks += currentEnd - currentStart;

        var exclusiveTicks = Math.Max(0L, parentLength - unionTicks);
        var parallelOverlapTicks = Math.Max(0L, sumClamped - unionTicks);

        return new IntervalUnionResult(exclusiveTicks, unionTicks, parallelOverlapTicks);
    }

    public static double Percentile(IReadOnlyList<double> sortedValues, double percentile)
    {
        if (sortedValues.Count == 0)
        {
            return 0;
        }

        if (sortedValues.Count == 1)
        {
            return sortedValues[0];
        }

        var clamped = Math.Clamp(percentile, 0.0, 1.0);
        var position = clamped * (sortedValues.Count - 1);
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper)
        {
            return sortedValues[lower];
        }

        var weight = position - lower;
        return sortedValues[lower] + (sortedValues[upper] - sortedValues[lower]) * weight;
    }
}
