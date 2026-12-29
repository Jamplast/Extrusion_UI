using System;
using System.Globalization;
using System.Text;
using ExtrusionUI.Logic.Ingest.Framing;
using Xunit;
using static ExtrusionUI.Logic.Ingest.Tests.Framing.FramingTestHelpers;

namespace ExtrusionUI.Logic.Ingest.Tests.Framing
{
    public class FrameEncoderTests
    {
        private static readonly int[] Values =
            { 0, 1, -1, 9, 10, 17500, 17512, -17512, 99999, 123456789, int.MaxValue, int.MinValue };

        [Fact]
        public void WriteInt_is_byte_identical_to_legacy_send_path()
        {
            var buf = new byte[FrameEncoder.MaxDiameterFrameBytes];
            var rnd = new Random(5);
            for (int i = 0; i < 5000; i++)
            {
                int v = i < Values.Length ? Values[i] : rnd.Next(int.MinValue, int.MaxValue);
                for (int axis = 0; axis < 2; axis++)
                {
                    int n = FrameEncoder.WriteInt(buf, axis == 0 ? FrameEncoder.PrefixX : FrameEncoder.PrefixY, v);
                    byte[] legacy = LegacyOracle.SendBytes("3", axis == 0 ? "d1" : "d2", v.ToString(CultureInfo.InvariantCulture));
                    Assert.Equal(legacy, buf.AsSpan(0, n).ToArray());
                }
            }
        }

        [Fact]
        public void Build_is_byte_identical_to_legacy_send_path()
        {
            foreach (var (id, cmd, value) in new[]
            {
                ("100", "GetHardwareID", ""), ("1", "TraverseRPM", "30.5"), ("2", "SetSpeed", "-12"),
                ("3", "d1", "17512"), ("100", "SimInfo", "123_4000_2_10000000"),
            })
            {
                Assert.Equal(LegacyOracle.SendBytes(id, cmd, value), FrameEncoder.Build(id, cmd, value));
            }
            Assert.Equal(A("100;GetHardwareID;;" + LegacyOracle.GetCheckSum("100;GetHardwareID;;") + ";\r\n"),
                         FrameEncoder.Build("100", "GetHardwareID", ""));
        }

        [Fact]
        public void Encoded_frames_round_trip_through_splitter_and_parser()
        {
            var buf = new byte[FrameEncoder.MaxDiameterFrameBytes * Values.Length * 2 + 256];
            int p = 0;
            foreach (int v in Values)
            {
                p += FrameEncoder.WriteInt(buf.AsSpan(p), FrameEncoder.PrefixX, v);
                p += FrameEncoder.WriteInt(buf.AsSpan(p), FrameEncoder.PrefixY, v);
            }
            byte[] cmd = FrameEncoder.Build("1", "TraverseRPM", "30.5");
            cmd.CopyTo(buf, p);
            p += cmd.Length;

            var events = FeedWhole(buf.AsSpan(0, p).ToArray());
            Assert.Equal(Values.Length * 2 + 1, events.Count);
            for (int i = 0; i < Values.Length; i++)
            {
                Assert.Equal($"D:0:{Values[i]}:1", events[2 * i]);
                Assert.Equal($"D:1:{Values[i]}:1", events[2 * i + 1]);
            }
            Assert.Equal("C:1|TraverseRPM|30.5:1", events[^1]);
        }

        [Fact]
        public void Corrupt_checksum_is_rejected_and_stays_below_128()
        {
            var buf = new byte[FrameEncoder.MaxDiameterFrameBytes];
            var rnd = new Random(9);
            for (int i = 0; i < 2000; i++)
            {
                int v = rnd.Next(-200000, 200000);
                int n = FrameEncoder.WriteInt(buf, FrameEncoder.PrefixY, v, corruptChecksum: true);
                string s = Encoding.ASCII.GetString(buf, 0, n);
                int cs = int.Parse(s.Split(';')[3], CultureInfo.InvariantCulture);
                Assert.InRange(cs, 0, 127);
                var events = ParseLine(buf.AsSpan(0, n - 1).ToArray());
                Assert.Single(events);
                Assert.StartsWith("K:", events[0]);
            }
        }

        [Fact]
        public void WriteInt_does_not_allocate()
        {
            var buf = new byte[FrameEncoder.MaxDiameterFrameBytes];
            FrameEncoder.WriteInt(buf, FrameEncoder.PrefixX, 17512); // warm up
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                FrameEncoder.WriteInt(buf, FrameEncoder.PrefixX, 17000 + i);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
    }

    public class FramingAllocationTests
    {
        private struct CountingSink : IFrameSink
        {
            public long Sum;
            public void OnDiameter(byte axis, int raw, long arrivalQpc) => Sum += raw + axis;
            public void OnCommand(ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> command, ReadOnlySpan<byte> value, long arrivalQpc) => Sum++;
            public void OnChecksumError(ReadOnlySpan<byte> line) => Sum--;
            public void OnMalformed(ReadOnlySpan<byte> line) => Sum -= 2;
        }

        [Fact]
        public void Splitter_and_parser_do_not_allocate_per_commit()
        {
            var s = new FrameSplitter();
            var data = new byte[60_000];
            int p = 0;
            int i = 0;
            while (p + FrameEncoder.MaxDiameterFrameBytes < data.Length)
                p += FrameEncoder.WriteInt(data.AsSpan(p), (i & 1) == 0 ? FrameEncoder.PrefixX : FrameEncoder.PrefixY, 17000 + i++, corruptChecksum: i % 97 == 0);
            var sink = new CountingSink();

            void Run()
            {
                // Odd chunk size so the partial-tail move happens on most commits.
                for (int off = 0; off < p;)
                {
                    int n = Math.Min(777, p - off);
                    data.AsSpan(off, n).CopyTo(s.Buffer.AsSpan(s.WriteOffset));
                    s.Commit(n, 1, ref sink);
                    off += n;
                }
            }
            Run(); // JIT warm-up
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int k = 0; k < 20; k++) Run();
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.NotEqual(0, sink.Sum);
        }
    }
}
