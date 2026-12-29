using System;
using BenchmarkDotNet.Attributes;
using ExtrusionUI.Logic.Ingest;
using ExtrusionUI.Logic.Ingest.Framing;
using ExtrusionUI.Perf.Common;

namespace ExtrusionUI.Benchmarks
{
    /// <summary>Near no-op sink: folds results into one field so the JIT cannot drop the parse.</summary>
    internal struct IngestBenchSink : IFrameSink
    {
        public long Sum;
        public void OnDiameter(byte axis, int raw, long arrivalQpc) => Sum += raw + axis;
        public void OnCommand(ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> command, ReadOnlySpan<byte> value, long arrivalQpc) => Sum += value.Length;
        public void OnChecksumError(ReadOnlySpan<byte> line) => Sum--;
        public void OnMalformed(ReadOnlySpan<byte> line) => Sum -= 2;
    }

    internal static class IngestBenchCheck
    {
        /// <summary>FrameEncoder must stay byte-identical to the simulator's Frame (fail the run otherwise).</summary>
        public static void EncoderMatchesSimulator()
        {
            var a = new byte[Frame.MaxFrameBytes];
            var b = new byte[FrameEncoder.MaxDiameterFrameBytes];
            foreach (int v in new[] { 0, 17512, -17512, int.MinValue, int.MaxValue })
                foreach (bool corrupt in new[] { false, true })
                {
                    int na = Frame.WriteInt(a, Frame.PrefixY, v, corrupt);
                    int nb = FrameEncoder.WriteInt(b, FrameEncoder.PrefixY, v, corrupt);
                    if (!a.AsSpan(0, na).SequenceEqual(b.AsSpan(0, nb)))
                        throw new InvalidOperationException("FrameEncoder.WriteInt differs from Perf.Common.Frame.WriteInt");
                }
            if (!Frame.BuildText("1", "TraverseRPM", "30.5").AsSpan().SequenceEqual(FrameEncoder.Build("1", "TraverseRPM", "30.5"))
                || !Frame.BuildText("100", "GetHardwareID", "").AsSpan().SequenceEqual(FrameEncoder.Build("100", "GetHardwareID", "")))
                throw new InvalidOperationException("FrameEncoder.Build differs from Perf.Common.Frame.BuildText");
        }
    }

    /// <summary>
    /// New FrameSplitter + FrameParser, mirroring LegacySplitterBench. The transport writes into
    /// splitter.Buffer; here each op copies the batch in (like the legacy bench's BlockCopy) then Commits.
    /// Legacy needs 8 calls to get 8 lines out; one Commit drains them all.
    /// </summary>
    public class IngestFramingSplitterBench
    {
        /// <summary>~64 KB of d1/d2 frames (3800 x ~16.8 B).</summary>
        public const int ChunkFrames = 3800;

        private FrameSplitter _splitter;
        private FrameSplitter _chunkSplitter; // separate instance: its buffer contents must stay intact
        private IngestBenchSink _sink;
        private byte[] _batch8;
        private byte[] _batch1;
        private int _chunkLength;

        [GlobalSetup]
        public void Setup()
        {
            IngestBenchCheck.EncoderMatchesSimulator();
            _splitter = new FrameSplitter();
            _batch8 = TestData.Frames(8);
            _batch1 = TestData.Frames(1);
            // The 64 KB chunk is written into the buffer once. Commit only reads it and, because the chunk ends
            // in '\n', leaves WriteOffset at 0 without moving anything, so every op re-parses the same bytes and
            // measures pure split+parse cost (no memcpy).
            byte[] chunk = TestData.Frames(ChunkFrames);
            _chunkLength = chunk.Length;
            _chunkSplitter = new FrameSplitter();
            chunk.CopyTo(_chunkSplitter.Buffer, 0);
        }

        [Benchmark(Description = "new: 8 frames in, 1 Commit (8 lines out)")]
        public long Commit8Frames()
        {
            Buffer.BlockCopy(_batch8, 0, _splitter.Buffer, _splitter.WriteOffset, _batch8.Length);
            _splitter.Commit(_batch8.Length, 1, ref _sink);
            return _sink.Sum;
        }

        [Benchmark(Description = "new: 1 frame in, 1 Commit")]
        public long Commit1Frame()
        {
            Buffer.BlockCopy(_batch1, 0, _splitter.Buffer, _splitter.WriteOffset, _batch1.Length);
            _splitter.Commit(_batch1.Length, 1, ref _sink);
            return _sink.Sum;
        }

        [Benchmark(OperationsPerInvoke = ChunkFrames, Description = "new: 64 KB chunk per Commit (per frame)")]
        public long Commit64KbPerFrame()
        {
            _chunkSplitter.Commit(_chunkLength, 1, ref _sink);
            return _sink.Sum;
        }
    }

    /// <summary>New FrameParser on one line, mirroring LegacyParseBench (line passed without its '\n').</summary>
    public class IngestFramingParseBench
    {
        private byte[] _d1Line;
        private byte[] _otherLine;
        private IngestBenchSink _sink;

        [GlobalSetup]
        public void Setup()
        {
            IngestBenchCheck.EncoderMatchesSimulator();
            _d1Line = StripLf(FrameEncoder.Build("3", "d1", "17512"));
            _otherLine = StripLf(FrameEncoder.Build("1", "TraverseRPM", "30.5"));
        }

        private static byte[] StripLf(byte[] frame) => frame.AsSpan(0, frame.Length - 1).ToArray();

        [Benchmark(Baseline = true, Description = "new: d1 frame")]
        public long ParseD1()
        {
            FrameParser.Parse(_d1Line, 1, ref _sink);
            return _sink.Sum;
        }

        [Benchmark(Description = "new: other cmd")]
        public long ParseOther()
        {
            FrameParser.Parse(_otherLine, 1, ref _sink);
            return _sink.Sum;
        }
    }
}
