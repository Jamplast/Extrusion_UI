using System;
using System.Numerics;

namespace ExtrusionUI.Perf.Common
{
    /// <summary>
    /// Log-linear histogram of microsecond values (exact below 64 us, ~3% buckets above,
    /// range up to ~2^40 us = 12 days). Fixed memory, allocation-free Record. Thread-safe via lock
    /// (uncontended lock ~20 ns; fine at 10k records/s).
    /// </summary>
    public sealed class LatencyHistogram
    {
        private const int Linear = 64;
        private const int SubBuckets = 32;
        private const int MaxMsb = 40;
        private const int BucketCount = Linear + (MaxMsb - 6 + 1) * SubBuckets;

        private readonly long[] _counts = new long[BucketCount];
        private readonly object _lock = new object();
        private long _count;
        private long _max;
        private long _min = long.MaxValue;
        private double _sum;

        public long Count { get { lock (_lock) return _count; } }
        public long MaxMicros { get { lock (_lock) return _count == 0 ? 0 : _max; } }
        public long MinMicros { get { lock (_lock) return _count == 0 ? 0 : _min; } }
        public double MeanMicros { get { lock (_lock) return _count == 0 ? 0 : _sum / _count; } }

        public void Record(long micros)
        {
            if (micros < 0) micros = 0;
            int idx = Index(micros);
            lock (_lock)
            {
                _counts[idx]++;
                _count++;
                _sum += micros;
                if (micros > _max) _max = micros;
                if (micros < _min) _min = micros;
            }
        }

        private static int Index(long v)
        {
            if (v < Linear) return (int)v;
            int msb = 63 - BitOperations.LeadingZeroCount((ulong)v);
            if (msb > MaxMsb) return BucketCount - 1;
            int shift = msb - 5;
            int top = (int)(v >> shift); // 32..63
            return Linear + (msb - 6) * SubBuckets + (top - SubBuckets);
        }

        private static long UpperValue(int idx)
        {
            if (idx < Linear) return idx;
            int rel = idx - Linear;
            int msb = rel / SubBuckets + 6;
            int top = rel % SubBuckets + SubBuckets;
            int shift = msb - 5;
            return ((long)(top + 1) << shift) - 1;
        }

        public long PercentileMicros(double percentile)
        {
            lock (_lock)
            {
                if (_count == 0) return 0;
                long target = (long)Math.Ceiling(_count * percentile / 100.0);
                if (target < 1) target = 1;
                long seen = 0;
                for (int i = 0; i < BucketCount; i++)
                {
                    seen += _counts[i];
                    if (seen >= target) return Math.Min(UpperValue(i), _max);
                }
                return _max;
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                Array.Clear(_counts);
                _count = 0; _max = 0; _min = long.MaxValue; _sum = 0;
            }
        }

        public void MergeFrom(LatencyHistogram other)
        {
            lock (other._lock)
            lock (_lock)
            {
                for (int i = 0; i < BucketCount; i++) _counts[i] += other._counts[i];
                _count += other._count;
                _sum += other._sum;
                if (other._count > 0)
                {
                    if (other._max > _max) _max = other._max;
                    if (other._min < _min) _min = other._min;
                }
            }
        }

        public string Summary(string unit = "ms")
        {
            double d = unit == "ms" ? 1000.0 : 1.0;
            return Count == 0
                ? "n=0"
                : $"n={Count} p50={PercentileMicros(50) / d:0.###} p99={PercentileMicros(99) / d:0.###} " +
                  $"p99.9={PercentileMicros(99.9) / d:0.###} max={MaxMicros / d:0.###} {unit}";
        }
    }
}
