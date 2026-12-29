using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Framing;
using ExtrusionUI.Logic.Ingest.Simulation;

namespace ExtrusionUI.Simulator
{
    /// <summary>What a dropped axis looks like on the wire.</summary>
    internal enum DropMode
    {
        /// <summary>No d1/d2 line for the axis at all (the other axis keeps its normal rate). "both" = silent link.</summary>
        Absent,
        /// <summary>Frames keep coming at the normal rate but repeat the last good value (stuck sensor/ADC).</summary>
        Frozen,
        /// <summary>"3;d1;nan;cs;" with a valid checksum (firmware printing a NaN float).</summary>
        Nan,
        /// <summary>Value 0 (firmware reporting "no edge found" as zero).</summary>
        Zero,
    }

    /// <summary>
    /// --drop-axis X|Y|both  --drop-after S  --drop-for S (0 = forever)  --drop-every S (0 = once)  --drop-mode absent|frozen|nan|zero
    /// Times are stream time (sample index / rate) from the start of each client session, so runs are reproducible.
    /// </summary>
    internal sealed class FaultPlan
    {
        public bool DropX, DropY;
        public double AfterS, ForS, EveryS;
        public DropMode Mode;

        public bool Enabled => DropX || DropY;

        public const string Help =
@"Fault injection (axis dropout; schedule is per client session, in stream seconds):
  --drop-axis X|Y|both       axis to drop (both = whole stream stops, link stays open)
  --drop-after 10            first dropout starts after N s (accepts 10, 10s, 2m)
  --drop-for 5               dropout length in s (0 = forever)
  --drop-every 30            repeat: a new dropout starts every N s after the first (0 = once)
  --drop-mode absent         absent  : no frames for the axis
                             frozen  : frames continue with the last good value
                             nan     : value field ""nan"" (valid checksum)
                             zero    : value 0
";

        public static FaultPlan Parse(Func<string, string?> get)
        {
            var p = new FaultPlan();
            string? axis = get("drop-axis");
            if (axis == null) return p;
            switch (axis.ToLowerInvariant())
            {
                case "x": case "d1": p.DropX = true; break;
                case "y": case "d2": p.DropY = true; break;
                case "both": case "xy": p.DropX = p.DropY = true; break;
                default: throw new ArgumentException($"--drop-axis must be X, Y or both (got '{axis}')");
            }
            p.AfterS = Seconds(get("drop-after"), 10);
            p.ForS = Seconds(get("drop-for"), 0);
            p.EveryS = Seconds(get("drop-every"), 0);
            string mode = get("drop-mode") ?? "absent";
            p.Mode = mode.ToLowerInvariant() switch
            {
                "absent" or "missing" or "none" => DropMode.Absent,
                "frozen" or "stuck" => DropMode.Frozen,
                "nan" => DropMode.Nan,
                "zero" or "0" => DropMode.Zero,
                _ => throw new ArgumentException($"--drop-mode must be absent, frozen, nan or zero (got '{mode}')"),
            };
            if (p.EveryS > 0 && p.ForS > 0 && p.ForS >= p.EveryS)
                throw new ArgumentException("--drop-for must be shorter than --drop-every");
            if (p.EveryS > 0 && p.ForS == 0)
                throw new ArgumentException("--drop-every needs a finite --drop-for");
            return p;
        }

        private static double Seconds(string? v, double def)
        {
            if (string.IsNullOrEmpty(v)) return def;
            char u = v[^1];
            double mul = u == 's' ? 1 : u == 'm' ? 60 : u == 'h' ? 3600 : 0;
            string num = mul == 0 ? v : v[..^1];
            return double.Parse(num, CultureInfo.InvariantCulture) * (mul == 0 ? 1 : mul);
        }

        /// <summary>True while a dropout is active at stream time t.</summary>
        public bool ActiveAt(double t)
        {
            if (!Enabled || t < AfterS) return false;
            if (ForS <= 0) return true;                       // forever
            double since = t - AfterS;
            if (EveryS > 0) since %= EveryS;
            else if (since >= ForS) return false;
            return since < ForS;
        }

        public bool Drops(int axis) => axis == 0 ? DropX : DropY;

        public override string ToString() =>
            !Enabled ? "off" :
            $"drop {(DropX && DropY ? "both" : DropX ? "X" : "Y")} mode={Mode.ToString().ToLowerInvariant()} after={AfterS}s " +
            $"for={(ForS <= 0 ? "forever" : ForS + "s")}{(EveryS > 0 ? $" every={EveryS}s" : "")}";
    }

    /// <summary>
    /// PacedFrameSource with axis dropouts (same schedule, same generator call order, so the healthy axis carries
    /// exactly the signal it would without the fault). Single writer thread; counters readable from the stats thread.
    /// </summary>
    internal sealed class FaultFrameSource
    {
        private static readonly byte[] NanValue = Encoding.ASCII.GetBytes("nan");

        private readonly DiameterGenerator _gen;
        private readonly FaultPlan _plan;
        private readonly double _ticksPerSample;
        private readonly int _badChecksumEvery;
        private readonly int[] _lastGood = new int[2];
        private readonly bool[] _hasGood = new bool[2];
        private long _nextSample;
        private int _nextAxis;
        private long _frameCounter;
        private long _droppedFrames, _injectedFrames;
        private bool _active;

        public int RateHz { get; }
        public int Axes { get; }
        public long T0 { get; private set; }
        public long FramesWritten => Interlocked.Read(ref _frameCounter);
        public long BadFramesWritten { get; private set; }
        public long SamplesCompleted => Interlocked.Read(ref _nextSample);
        /// <summary>Frames not sent (absent mode).</summary>
        public long FramesSuppressed => Interlocked.Read(ref _droppedFrames);
        /// <summary>Frames sent with a faulty value (frozen/nan/zero).</summary>
        public long FramesInjected => Interlocked.Read(ref _injectedFrames);
        public bool FaultActive => Volatile.Read(ref _active);

        public FaultFrameSource(int rateHz, int axes, DiameterGenerator gen, FaultPlan plan, int badChecksumEvery = 0)
        {
            if (rateHz <= 0) throw new ArgumentOutOfRangeException(nameof(rateHz));
            if (axes < 1 || axes > 2) throw new ArgumentOutOfRangeException(nameof(axes));
            RateHz = rateHz;
            Axes = axes;
            _gen = gen;
            _plan = plan;
            _badChecksumEvery = badChecksumEvery;
            _ticksPerSample = Stopwatch.Frequency / (double)rateHz;
        }

        public void Start() => T0 = Stopwatch.GetTimestamp() - (long)(Interlocked.Read(ref _nextSample) * _ticksPerSample);
        public byte[] InfoFrame() => SimInfo.BuildSimInfo(T0, RateHz, Axes, Stopwatch.Frequency);
        public long DueSamples(long nowQpc) => nowQpc < T0 ? 0 : (long)((nowQpc - T0) / _ticksPerSample) + 1;
        public long Behind(long nowQpc) => Math.Max(0, DueSamples(nowQpc) - _nextSample);

        public int FillDue(Span<byte> dst, long nowQpc)
        {
            long due = DueSamples(nowQpc);
            int p = 0;
            while (_nextSample < due && dst.Length - p >= FrameEncoder.MaxDiameterFrameBytes)
            {
                double t = _nextSample / (double)RateHz;
                int axis = _nextAxis;
                int raw = _gen.NextRaw(axis, t);   // always drawn: keeps the healthy axis' signal identical

                bool active = _plan.ActiveAt(t);
                if (active != _active)
                {
                    Volatile.Write(ref _active, active);
                    Console.WriteLine($"[fault] t={t:0.000}s {(active ? "DROP START" : "DROP END")}: {_plan}");
                }

                bool fault = active && _plan.Drops(axis);
                ReadOnlySpan<byte> prefix = axis == 0 ? FrameEncoder.PrefixX : FrameEncoder.PrefixY;
                if (!fault)
                {
                    _lastGood[axis] = raw; _hasGood[axis] = true;
                    p += WriteFrame(dst.Slice(p), prefix, raw);
                }
                else
                {
                    switch (_plan.Mode)
                    {
                        case DropMode.Absent:
                            Interlocked.Increment(ref _droppedFrames);
                            break;
                        case DropMode.Frozen:
                            Interlocked.Increment(ref _injectedFrames);
                            p += WriteFrame(dst.Slice(p), prefix, _hasGood[axis] ? _lastGood[axis] : raw);
                            break;
                        case DropMode.Zero:
                            Interlocked.Increment(ref _injectedFrames);
                            p += WriteFrame(dst.Slice(p), prefix, 0);
                            break;
                        case DropMode.Nan:
                            Interlocked.Increment(ref _injectedFrames);
                            p += WriteText(dst.Slice(p), prefix, NanValue);
                            break;
                    }
                }

                if (++_nextAxis == Axes)
                {
                    _nextAxis = 0;
                    Interlocked.Increment(ref _nextSample);
                }
            }
            return p;
        }

        private int WriteFrame(Span<byte> dst, ReadOnlySpan<byte> prefix, int raw)
        {
            long n = Interlocked.Increment(ref _frameCounter);
            bool bad = _badChecksumEvery > 0 && n % _badChecksumEvery == 0;
            if (bad) BadFramesWritten++;
            return FrameEncoder.WriteInt(dst, prefix, raw, bad);
        }

        /// <summary>"&lt;prefix&gt;&lt;text&gt;;&lt;cs&gt;;\r\n" with a correct checksum (XOR up to the 3rd ';').</summary>
        private int WriteText(Span<byte> dst, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> text)
        {
            Interlocked.Increment(ref _frameCounter);
            prefix.CopyTo(dst);
            int p = prefix.Length;
            text.CopyTo(dst.Slice(p));
            p += text.Length;
            dst[p++] = (byte)';';
            int cs = FrameParser.Checksum(dst.Slice(0, p));
            System.Buffers.Text.Utf8Formatter.TryFormat(cs, dst.Slice(p), out int w);
            p += w;
            dst[p++] = (byte)';';
            dst[p++] = (byte)'\r';
            dst[p++] = (byte)'\n';
            return p;
        }
    }

    /// <summary>FramePump for <see cref="FaultFrameSource"/> (batched mode; batch-us 0 is treated as 1000).</summary>
    internal static class FaultFramePump
    {
        public static void Run(FaultFrameSource src, Action<byte[], int> write, int batchMicros, CancellationToken ct)
        {
            if (batchMicros <= 0) batchMicros = 1000;
            byte[] buf = new byte[1 << 20];
            src.Start();
            byte[] info = src.InfoFrame();
            write(info, info.Length);
            using var timer = new HighResTimer();
            while (!ct.IsCancellationRequested)
            {
                int n = src.FillDue(buf, Stopwatch.GetTimestamp());
                if (n > 0) write(buf, n);
                timer.Wait(batchMicros);
            }
        }
    }
}
