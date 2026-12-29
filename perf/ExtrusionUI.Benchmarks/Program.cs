using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using ExtrusionUI.Infrastructure;
using ExtrusionUI.Logic.FileOperations;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Perf.Common;
using ExtrusionUI.PerfHarness;
using ExtrusionUI.WindowForms.ZedGraphUserControl;

namespace ExtrusionUI.Benchmarks
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            var config = DefaultConfig.Instance
                .AddJob(Job.Default
                    .WithToolchain(InProcessEmitToolchain.Instance)
                    .WithLaunchCount(1).WithWarmupCount(3).WithIterationCount(10))
                .AddDiagnoser(MemoryDiagnoser.Default)
                .WithOptions(ConfigOptions.DisableOptimizationsValidator);
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        }
    }

    internal static class TestData
    {
        /// <summary>Realistic X/Y frame stream: n frames alternating d1/d2.</summary>
        public static byte[] Frames(int frames, int seed = 1)
        {
            var gen = new DiameterGenerator(new DiameterProfile(), seed);
            var buf = new byte[frames * Frame.MaxFrameBytes];
            int p = 0;
            for (int i = 0; i < frames; i++)
            {
                int axis = i & 1;
                p += Frame.WriteInt(buf.AsSpan(p), axis == 0 ? Frame.PrefixX : Frame.PrefixY, gen.NextRaw(axis, i / 8000.0));
            }
            Array.Resize(ref buf, p);
            return buf;
        }
    }

    /// <summary>
    /// SerialService.LineSplitter, as driven by the app: each read hands over the new bytes and takes
    /// back ONE line. One op = 8 frames in (one 1 ms batch at 4 kHz x 2 axes) and 8 lines out, at a
    /// steady backlog. Cost should be flat in Backlog; legacy copies the whole backlog twice per call.
    /// </summary>
    public class LegacySplitterBench
    {
        [Params(0, 64 * 1024, 1024 * 1024, 4 * 1024 * 1024)]
        public int BacklogBytes;

        private LegacyLineSplitter _splitter;
        private SerialService _sender;
        private byte[] _batch;
        private byte[] _readBuffer;

        [GlobalSetup]
        public void Setup()
        {
            _sender = new SerialService(new SandboxFileService(Path.Combine(Path.GetTempPath(), "extrusionui-bench")));
            _splitter = new LegacyLineSplitter();
            _batch = TestData.Frames(8);
            _readBuffer = new byte[65536];
            if (BacklogBytes > 0)
            {
                byte[] backlog = TestData.Frames(BacklogBytes / 16 + 1);
                Buffer.BlockCopy(backlog, 0, _readBuffer, 0, Math.Min(backlog.Length, _readBuffer.Length));
                int fed = 0;
                while (fed < backlog.Length)
                {
                    int n = Math.Min(_readBuffer.Length, backlog.Length - fed);
                    Buffer.BlockCopy(backlog, fed, _readBuffer, 0, n);
                    _splitter.OnIncomingBinaryBlock(_sender, _readBuffer, n); // takes one line out, rest stays
                    fed += n;
                }
            }
        }

        [Benchmark(Description = "legacy: 8 frames in, 8 lines out")]
        public int Read8Lines()
        {
            Buffer.BlockCopy(_batch, 0, _readBuffer, 0, _batch.Length);
            int got = _splitter.OnIncomingBinaryBlock(_sender, _readBuffer, _batch.Length)?.Length ?? 0;
            for (int i = 0; i < 7; i++)
                got += _splitter.OnIncomingBinaryBlock(_sender, _readBuffer, 0)?.Length ?? 0;
            return got;
        }
    }

    /// <summary>One d1 line through SerialService.OnDataReceived (no subscribers): pure parse cost.</summary>
    public class LegacyParseBench
    {
        private SerialService _svc;
        private byte[] _d1Line;
        private byte[] _otherLine;

        [GlobalSetup]
        public void Setup()
        {
            _svc = new SerialService(new SandboxFileService(Path.Combine(Path.GetTempPath(), "extrusionui-bench")));
            _d1Line = Frame.BuildText("3", "d1", "17512");
            _otherLine = Frame.BuildText("1", "TraverseRPM", "30.5");
        }

        [Benchmark(Baseline = true, Description = "legacy: d1 frame")]
        public void ParseD1() => _svc.OnDataReceived(_d1Line, null);

        [Benchmark(Description = "legacy: other cmd (reflection dispatch)")]
        public void ParseOther() => _svc.OnDataReceived(_otherLine, null);
    }

    /// <summary>
    /// ZedGraphUserControl realtime model (5 s window, uses DateTime.Now). Each iteration rebuilds a
    /// control holding Window points stamped "now", then measures AddDataPointX, which rescans the window
    /// backwards and copies it into freshly allocated arrays on every sample.
    /// Window 20000 = 5 s at 4 kHz.
    /// </summary>
    [InvocationCount(64)]
    public class LegacyRealtimeBench
    {
        [Params(4_000, 20_000)]
        public int Window;

        private ZedGraphUserControl _rt;

        [IterationSetup]
        public void Setup()
        {
            _rt = new ZedGraphUserControl
            {
                Title = "RealTime Diameter", UpperLimitDiameter = "1.80", NominalDiameter = "1.75",
                LowerLimitDiameter = "1.70", AllowZoom = false,
            };
            using (var bmp = new Bitmap(1600, 400))
            using (var g = Graphics.FromImage(bmp))
                _rt.ZedGraph.MasterPane.ReSize(g, new RectangleF(0, 0, 1600, 400));
            for (int i = 0; i < Window; i++)
                _rt.AddDataPointX("1.751");
        }

        [Benchmark(Description = "legacy: AddDataPointX (realtime, full window)")]
        public void AddPoint() => _rt.AddDataPointX("1.752");
    }

    /// <summary>
    /// ZedGraphUserControl historical model with N points already captured. AddDataPointX is what
    /// FilamentService calls per sample; Render is what the 5 s historical refresh costs; CSV is
    /// SaveHistoricalData at Stop Capture.
    /// </summary>
    public class LegacyHistoricalBench
    {
        [Params(100_000, 1_000_000, 4_000_000)]
        public int Points;

        private ZedGraphUserControl _hist;
        private Bitmap _bmp;
        private CsvService _csv;
        private string _dir;

        [GlobalSetup]
        public void Setup()
        {
            ZedGraphPlotModel.CreatePlots("1.80", "1.75", "1.70");
            _hist = new ZedGraphUserControl
            {
                Title = "Historical Diameter", UpperLimitDiameter = "1.80", NominalDiameter = "1.75",
                LowerLimitDiameter = "1.70", IsHistorical = true,
            };
            _bmp = new Bitmap(1600, 400);
            using (var g = Graphics.FromImage(_bmp))
                _hist.ZedGraph.MasterPane.ReSize(g, new RectangleF(0, 0, 1600, 400));
            _hist.ZedGraph.GraphPane.XAxis.Scale.Min = new ZedGraph.XDate(DateTime.Now.AddMilliseconds(-100));

            var gen = new DiameterGenerator(new DiameterProfile());
            for (int i = 0; i < Points; i++)
                _hist.AddDataPointX((gen.NextRaw(0, i / 4000.0) / 10000.0).ToString("N3"));

            _dir = Path.Combine(Path.GetTempPath(), "extrusionui-bench-csv");
            _csv = new CsvService(new SandboxFileService(_dir));
        }

        [Benchmark(Description = "legacy: AddDataPointX (historical)")]
        public void AddPoint() => _hist.AddDataPointX("1.751");

        [Benchmark(Description = "legacy: historical refresh (AxisChange+Draw)")]
        public void Render()
        {
            using var g = Graphics.FromImage(_bmp);
            _hist.ZedGraph.MasterPane.AxisChange(g);
            _hist.ZedGraph.MasterPane.Draw(g);
        }

        [Benchmark(Description = "legacy: Stop Capture CSV export")]
        public void ExportCsv() => _csv.SaveSettings(_hist.GetDataPoints(), "1", "bench");

        [GlobalCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }
    }
}
