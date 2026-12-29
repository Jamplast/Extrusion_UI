using System;
using System.Diagnostics;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Simulation
{
    /// <summary>
    /// Produces d1/d2 frames on a fixed schedule: sample k (all axes) is due at T0 + k/RateHz.
    /// Frames are emitted in order X,Y,X,Y... Writers call FillDue() and get every frame whose
    /// time has come, so a late writer catches up in a burst instead of drifting (like firmware
    /// that buffers while USB is busy).
    /// </summary>
    public sealed class PacedFrameSource
    {
        private readonly DiameterGenerator _gen;
        private readonly double _ticksPerSample;
        private readonly int _badChecksumEvery;
        private long _nextSample;
        private int _nextAxis;
        private long _frameCounter;

        public int RateHz { get; }
        public int Axes { get; }
        public long T0 { get; private set; }
        public long FramesWritten => Interlocked.Read(ref _frameCounter);
        public long BadFramesWritten { get; private set; }
        public long SamplesCompleted => Interlocked.Read(ref _nextSample);

        public PacedFrameSource(int rateHz, int axes, DiameterGenerator gen, int badChecksumEvery = 0)
        {
            if (rateHz <= 0) throw new ArgumentOutOfRangeException(nameof(rateHz));
            if (axes < 1 || axes > 2) throw new ArgumentOutOfRangeException(nameof(axes));
            RateHz = rateHz;
            Axes = axes;
            _gen = gen;
            _badChecksumEvery = badChecksumEvery;
            _ticksPerSample = Stopwatch.Frequency / (double)rateHz;
        }

        /// <summary>
        /// Starts the schedule now. On a restart (InProcByteSource re-opened after Close) T0 is shifted
        /// back by the samples already written, so the stream resumes at the live rate with
        /// continuous sample numbering instead of burst-writing the whole closed interval.
        /// First call: identical to T0 = now.
        /// </summary>
        public void Start() => T0 = Stopwatch.GetTimestamp() - (long)(Interlocked.Read(ref _nextSample) * _ticksPerSample);

        public byte[] InfoFrame() => SimInfo.BuildSimInfo(T0, RateHz, Axes, Stopwatch.Frequency);

        public long DueSamples(long nowQpc) => nowQpc < T0 ? 0 : (long)((nowQpc - T0) / _ticksPerSample) + 1;

        /// <summary>QPC tick at which the next not-yet-written sample is due.</summary>
        public long NextDueQpc => T0 + (long)(_nextSample * _ticksPerSample);

        /// <summary>Samples that are due but not yet written (generator lag).</summary>
        public long Behind(long nowQpc) => Math.Max(0, DueSamples(nowQpc) - _nextSample);

        /// <summary>Writes due frames into dst (up to maxFrames). Returns bytes written.</summary>
        public int FillDue(Span<byte> dst, long nowQpc, int maxFrames = int.MaxValue)
        {
            long due = DueSamples(nowQpc);
            int p = 0;
            int frames = 0;
            while (_nextSample < due && frames < maxFrames && dst.Length - p >= FrameEncoder.MaxDiameterFrameBytes)
            {
                double t = _nextSample / (double)RateHz;
                int raw = _gen.NextRaw(_nextAxis, t);
                long n = Interlocked.Increment(ref _frameCounter);
                bool bad = _badChecksumEvery > 0 && n % _badChecksumEvery == 0;
                if (bad) BadFramesWritten++;

                p += FrameEncoder.WriteInt(dst.Slice(p), _nextAxis == 0 ? FrameEncoder.PrefixX : FrameEncoder.PrefixY, raw, bad);
                frames++;

                if (++_nextAxis == Axes)
                {
                    _nextAxis = 0;
                    Interlocked.Increment(ref _nextSample);
                }
            }
            return p;
        }
    }

    /// <summary>
    /// Drives a PacedFrameSource into a sink.
    /// batchMicros &gt; 0 : every batchMicros write all due frames in one write (firmware batching).
    /// batchMicros == 0: write each frame on its own as soon as it is due (spin-paced, burns a core).
    /// </summary>
    public static class FramePump
    {
        public delegate void Sink(byte[] buffer, int count);

        public static void Run(PacedFrameSource src, Sink write, int batchMicros, CancellationToken ct)
        {
            byte[] buf = new byte[1 << 20];
            src.Start();
            byte[] info = src.InfoFrame();
            write(info, info.Length);

            if (batchMicros > 0)
            {
                using var timer = new HighResTimer();
                while (!ct.IsCancellationRequested)
                {
                    int n = src.FillDue(buf, Stopwatch.GetTimestamp());
                    if (n > 0) write(buf, n);
                    timer.Wait(batchMicros);
                }
            }
            else
            {
                while (!ct.IsCancellationRequested)
                {
                    long next = src.NextDueQpc;
                    long now = Stopwatch.GetTimestamp();
                    if (now < next)
                    {
                        // Sleep coarsely when far away, spin when close.
                        if (next - now > Stopwatch.Frequency / 500) Thread.Sleep(1);
                        else Thread.SpinWait(30);
                        continue;
                    }
                    int n = src.FillDue(buf, now, 1);
                    if (n > 0) write(buf, n);
                }
            }
        }
    }
}
