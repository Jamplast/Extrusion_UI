using System;
using System.Threading;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// Min/max envelope of one axis over the whole capture, as a pyramid:
    ///   level 0 bucket = <c>fanout</c> samples, level L bucket = <c>fanout</c> level L-1 buckets.
    /// Each bucket is 16 B (double start time, float min, float max) in fixed 64K-bucket chunks, so
    /// appends never copy and readers never see a reallocation. Drawing any time range costs
    /// O(pixels) bucket reads at the right level, independent of capture length.
    /// One writer, many readers (counts published with Volatile.Write after the data).
    /// </summary>
    public sealed class EnvelopePyramid
    {
        public const int MaxLevels = 6;          // 64^6 samples: far beyond any capture
        private const int ChunkShift = 16;
        private const int ChunkSize = 1 << ChunkShift;
        private const int ChunkMask = ChunkSize - 1;

        private readonly int _fanout;
        private readonly Level[] _levels = new Level[MaxLevels];
        private int _levelCount;

        public EnvelopePyramid(int fanout)
        {
            if (fanout < 2) throw new ArgumentOutOfRangeException(nameof(fanout));
            _fanout = fanout;
            _levels[0] = new Level(1 << 14);
            _levelCount = 1;
        }

        public int Fanout => _fanout;
        public int LevelCount => Volatile.Read(ref _levelCount);
        public long BucketCount(int level) => level < LevelCount ? _levels[level].PublishedCount : 0;

        /// <summary>Approximate managed bytes held (for the debug panel / tests).</summary>
        public long BytesUsed
        {
            get
            {
                long b = 0;
                for (int l = 0; l < LevelCount; l++) b += _levels[l].AllocatedChunks * (long)ChunkSize * 16;
                return b;
            }
        }

        // ------------------------------------------------------------------ writer

        public void Add(double t, float v) => Feed(0, t, v, v);

        private void Feed(int level, double t, float min, float max)
        {
            Level lv = _levels[level];
            if (lv.AccN == 0) { lv.AccT = t; lv.AccMin = min; lv.AccMax = max; }
            else
            {
                if (min < lv.AccMin) lv.AccMin = min;
                if (max > lv.AccMax) lv.AccMax = max;
            }
            if (++lv.AccN < _fanout) return;

            double bt = lv.AccT; float bmin = lv.AccMin, bmax = lv.AccMax;
            lv.AccN = 0;
            lv.Append(bt, bmin, bmax);

            if (level + 1 < MaxLevels)
            {
                if (_levels[level + 1] == null)
                {
                    _levels[level + 1] = new Level(Math.Max(4, (1 << 14) >> (6 * (level + 1))));
                    Volatile.Write(ref _levelCount, level + 2);
                }
                Feed(level + 1, bt, bmin, bmax);
            }
        }

        // ------------------------------------------------------------------ readers

        /// <summary>
        /// Per-pixel min/max of the envelope over [lo, hi] into dstX/dstY (2 points per pixel column,
        /// min and max at the times of the buckets that hold them). Returns points written.
        /// The newest (&lt; fanout) samples not yet in a level-0 bucket are omitted (~16 ms at 4 kHz).
        /// </summary>
        public int Decimate(double lo, double hi, int pixels, double[] dstX, double[] dstY)
        {
            if (pixels < 1 || hi <= lo) return 0;
            int levels = LevelCount;

            // Coarsest level that still gives every pixel column at least one bucket.
            int level = 0;
            for (int l = levels - 1; l > 0; l--)
            {
                Level lv = _levels[l];
                long n = lv.PublishedCount;
                if (n == 0) continue;
                long a = lv.LowerBound(lo, n), b = lv.LowerBound(hi, n);
                if (b - a >= pixels) { level = l; break; }
            }

            var agg = new PixelAggregator(lo, hi, pixels, dstX, dstY);

            // Complete buckets at the chosen level, starting with the one that contains lo.
            Level top = _levels[level];
            long topCount = top.PublishedCount;
            long start = Math.Max(0, top.LowerBound(lo, topCount) - 1);
            for (long i = start; i < topCount; i++)
            {
                if (!agg.Add(top.T(i), top.Min(i), top.Max(i))) return agg.Finish();
            }

            // Tail: samples after the last complete bucket at this level live in finer levels' complete
            // buckets. Level L-1 bucket index for the first child of level-L bucket k is k * fanout.
            long next = topCount;
            for (int l = level - 1; l >= 0; l--)
            {
                Level lv = _levels[l];
                long n = lv.PublishedCount;
                long from = next * _fanout;
                // n >= from always: a parent bucket is published only after all its children.
                for (long i = from; i < n; i++)
                {
                    if (!agg.Add(lv.T(i), lv.Min(i), lv.Max(i))) return agg.Finish();
                }
                next = Math.Max(from, n); // children of the first incomplete bucket at this level
            }
            return agg.Finish();
        }

        private struct PixelAggregator
        {
            private readonly double _lo, _hi, _scale;
            private readonly int _pixels, _cap;
            private readonly double[] _x, _y;
            private int _k, _col;
            private double _minT, _maxT;
            private float _min, _max;

            public PixelAggregator(double lo, double hi, int pixels, double[] x, double[] y)
            {
                _lo = lo; _hi = hi; _pixels = pixels; _scale = pixels / (hi - lo);
                _x = x; _y = y; _cap = Math.Min(x.Length, y.Length);
                _k = 0; _col = -1; _minT = _maxT = 0; _min = _max = 0;
            }

            /// <summary>false = past hi, stop.</summary>
            public bool Add(double t, float min, float max)
            {
                if (t > _hi) return false;
                int c = t < _lo ? 0 : (int)((t - _lo) * _scale);
                if (c >= _pixels) c = _pixels - 1;
                if (c != _col)
                {
                    if (_col >= 0) _k = SampleRing.EmitPair(_x, _y, _k, _cap, _minT, _min, _maxT, _max);
                    _col = c; _min = min; _max = max; _minT = _maxT = t;
                }
                else
                {
                    if (min < _min) { _min = min; _minT = t; }
                    if (max > _max) { _max = max; _maxT = t; }
                }
                return true;
            }

            public int Finish()
            {
                if (_col >= 0) { _k = SampleRing.EmitPair(_x, _y, _k, _cap, _minT, _min, _maxT, _max); _col = -1; }
                return _k;
            }
        }

        private sealed class Level
        {
            private readonly double[][] _t;
            private readonly float[][] _min;
            private readonly float[][] _max;
            private long _count;
            public int AllocatedChunks;

            // Writer-only accumulator for the bucket in progress.
            public double AccT;
            public float AccMin, AccMax;
            public int AccN;

            public Level(int directoryCapacity)
            {
                _t = new double[directoryCapacity][];
                _min = new float[directoryCapacity][];
                _max = new float[directoryCapacity][];
            }

            public long PublishedCount => Volatile.Read(ref _count);

            public void Append(double t, float min, float max)
            {
                long i = _count;
                int c = (int)(i >> ChunkShift), o = (int)(i & ChunkMask);
                if (c >= _t.Length) return; // directory full: beyond years of data; stop growing
                if (_t[c] == null)
                {
                    _t[c] = new double[ChunkSize];
                    _min[c] = new float[ChunkSize];
                    _max[c] = new float[ChunkSize];
                    AllocatedChunks++;
                }
                _t[c][o] = t; _min[c][o] = min; _max[c][o] = max;
                Volatile.Write(ref _count, i + 1);
            }

            public double T(long i) => _t[i >> ChunkShift][i & ChunkMask];
            public float Min(long i) => _min[i >> ChunkShift][i & ChunkMask];
            public float Max(long i) => _max[i >> ChunkShift][i & ChunkMask];

            /// <summary>First index in [0, n) with T >= x (n if none).</summary>
            public long LowerBound(double x, long n)
            {
                long a = 0, b = n;
                while (a < b)
                {
                    long m = (a + b) >> 1;
                    if (T(m) < x) a = m + 1; else b = m;
                }
                return a;
            }
        }
    }
}
