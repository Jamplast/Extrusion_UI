using System;
using System.Threading;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// Fixed-capacity ring of (time, value) for one axis: the real-time plot window.
    /// One writer, many readers. Times must be non-decreasing (arrival order).
    /// </summary>
    public sealed class SampleRing
    {
        private readonly double[] _t;
        private readonly double[] _v;
        private readonly int _mask;
        private long _written;

        public SampleRing(int capacityPowerOfTwo)
        {
            if (capacityPowerOfTwo < 2 || (capacityPowerOfTwo & (capacityPowerOfTwo - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(capacityPowerOfTwo), "must be a power of two");
            _t = new double[capacityPowerOfTwo];
            _v = new double[capacityPowerOfTwo];
            _mask = capacityPowerOfTwo - 1;
        }

        public int Capacity => _t.Length;
        public long Written => Volatile.Read(ref _written);

        public void Add(double t, double v)
        {
            long w = _written;
            int i = (int)(w & _mask);
            _t[i] = t;
            _v[i] = v;
            Volatile.Write(ref _written, w + 1);
        }

        /// <summary>
        /// Per-pixel min/max decimation of samples with lo &lt;= t &lt;= hi into dst (pairs of x,y).
        /// Emits at most 2 points per pixel column (min and max in time order), or the raw samples when
        /// there are fewer samples than 2 x pixels. Returns points written. Reader-side only; never blocks the writer.
        /// </summary>
        public int Decimate(double lo, double hi, int pixels, double[] dstX, double[] dstY)
        {
            if (pixels < 1 || hi <= lo) return 0;
            // Seqlock-style validation: if the writer lapped the oldest slot we read during the pass,
            // that slot may pair a new time with an old value; redo the pass. At 4 kHz into a 16 s ring
            // this never triggers; it only matters for writers thousands of times faster.
            for (int attempt = 0; ; attempt++)
            {
                int n = DecimateOnce(lo, hi, pixels, dstX, dstY, out long oldestRead);
                long end = Volatile.Read(ref _written);
                if (oldestRead < 0 || oldestRead >= end - _t.Length || attempt == 3)
                    return n;
            }
        }

        private int DecimateOnce(double lo, double hi, int pixels, double[] dstX, double[] dstY, out long oldestRead)
        {
            oldestRead = -1;
            long end = Volatile.Read(ref _written);
            // Margin: the writer may overwrite the oldest slots while we read; skip them.
            long begin = Math.Max(0, end - _t.Length + Math.Min(1024, _t.Length / 8));

            // Binary search first index with t >= lo (times ascending in [begin, end)).
            long a = begin, b = end;
            while (a < b)
            {
                long m = (a + b) >> 1;
                if (_t[(int)(m & _mask)] < lo) a = m + 1; else b = m;
            }
            long first = a;
            oldestRead = first;
            if (first >= end) return 0;

            int cap = Math.Min(dstX.Length, dstY.Length);
            long n = end - first;
            if (n <= 2L * pixels)
            {
                int k = 0;
                for (long s = first; s < end && k < cap; s++)
                {
                    int i = (int)(s & _mask);
                    double t = _t[i];
                    if (t > hi) break;
                    dstX[k] = t; dstY[k] = _v[i]; k++;
                }
                return k;
            }

            double scale = pixels / (hi - lo);
            int outCount = 0;
            int col = -1;
            double minV = 0, maxV = 0, minT = 0, maxT = 0;
            for (long s = first; s < end; s++)
            {
                int i = (int)(s & _mask);
                double t = _t[i];
                if (t > hi) break;
                double v = _v[i];
                int c = (int)((t - lo) * scale);
                if (c != col)
                {
                    if (col >= 0) outCount = EmitPair(dstX, dstY, outCount, cap, minT, minV, maxT, maxV);
                    col = c;
                    minV = maxV = v; minT = maxT = t;
                }
                else if (v < minV) { minV = v; minT = t; }
                else if (v > maxV) { maxV = v; maxT = t; }
            }
            if (col >= 0) outCount = EmitPair(dstX, dstY, outCount, cap, minT, minV, maxT, maxV);
            return outCount;
        }

        internal static int EmitPair(double[] x, double[] y, int k, int cap, double minT, double minV, double maxT, double maxV)
        {
            if (k + 2 > cap) return k;
            if (minT <= maxT)
            {
                x[k] = minT; y[k] = minV; k++;
                x[k] = maxT; y[k] = maxV; k++;
            }
            else
            {
                x[k] = maxT; y[k] = maxV; k++;
                x[k] = minT; y[k] = minV; k++;
            }
            return k;
        }
    }
}
