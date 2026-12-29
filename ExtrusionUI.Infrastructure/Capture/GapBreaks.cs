using System;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// Chart line breaks across data gaps: inserts a (midpoint x, NaN) point between consecutive decimated points that are
    /// further apart than a threshold, so a line plot (ScottPlot 5 SignalXY/Scatter skip NaN) shows the gap instead of a
    /// straight line drawn across it. In place, O(n), no allocation; x stays ascending.
    /// </summary>
    public static class GapBreaks
    {
        /// <summary>
        /// Threshold = max(<paramref name="minGap"/>, 4 x the average spacing of the points), so evenly spaced sparse data
        /// (slow scanner, coarse envelope buckets) never breaks between every point. Returns the new point count; breaks
        /// beyond the arrays' capacity are skipped. Points must be in ascending x.
        /// </summary>
        public static int Insert(double[] xs, double[] ys, int n, double minGap)
        {
            if (n < 2 || !(minGap > 0)) return n;
            int cap = Math.Min(xs.Length, ys.Length);
            double avg = (xs[n - 1] - xs[0]) / (n - 1);
            double thr = Math.Max(minGap, 4.0 * avg);

            int gaps = 0;
            for (int i = 1; i < n; i++) if (xs[i] - xs[i - 1] > thr) gaps++;
            if (gaps == 0) return n;
            int allowed = Math.Min(gaps, cap - n);
            if (allowed <= 0) return n;

            // Move from the back: w - i = breaks still to insert, so writes never overtake reads. When capacity is short
            // the latest gaps keep their straight line (skip), the earlier ones get a break.
            int w = n + allowed - 1;
            int skip = gaps - allowed;
            for (int i = n - 1; i >= 1; i--)
            {
                xs[w] = xs[i]; ys[w] = ys[i]; w--;
                if (xs[i] - xs[i - 1] > thr)
                {
                    if (skip > 0) { skip--; continue; }
                    xs[w] = 0.5 * (xs[i] + xs[i - 1]); ys[w] = double.NaN; w--;
                }
            }
            return n + allowed;
        }
    }
}
