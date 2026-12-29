using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using ExtrusionUI.Logic.Ingest.Framing;
using Xunit;
using static ExtrusionUI.Logic.Ingest.Tests.Framing.FramingTestHelpers;

namespace ExtrusionUI.Logic.Ingest.Tests.Framing
{
    public class FrameSplitterTests
    {
        /// <summary>A stream mixing every kind of line the parser distinguishes.</summary>
        private static byte[] MixedStream()
        {
            var sb = new StringBuilder();
            sb.Append(Frame("3", "d1", "17512"));
            sb.Append(Frame("3", "d2", "17488", "\n"));
            sb.Append("\r\n\n");                                       // empty lines
            sb.Append(Frame("1", "TraverseRPM", "30.5"));
            sb.Append(Frame("100", "GetHardwareID", ""));
            sb.Append("3;d1;17512;0;\r\n");                            // checksum error
            sb.Append("3;d1;17512;\r\n");                              // too few fields
            sb.Append(Frame("3", "d1", "-17600"));
            sb.Append(Frame("3", "d2", "17500.4"));
            sb.Append(Frame("3", "d1", "abc"));                        // unparseable diameter
            sb.Append("\0" + Frame("3", "d1", "17499"));               // NUL inside
            sb.Append(Frame("3", "d2", "17501").Replace("\r\n", "x\r\n")); // trailing garbage
            for (int i = 0; i < 50; i++)
                sb.Append(Frame("3", (i & 1) == 0 ? "d1" : "d2", (17400 + i * 7).ToString()));
            return A(sb.ToString());
        }

        [Fact]
        public void Single_frame_one_commit()
        {
            var events = FeedWhole(A(Frame("3", "d1", "17512")));
            Assert.Equal(new[] { "D:0:17512:1" }, events);
        }

        [Fact]
        public void Many_frames_in_one_commit_are_all_drained()
        {
            var s = new FrameSplitter();
            byte[] stream = MixedStream();
            var events = Feed(s, stream, () => int.MaxValue, out int lines);
            int newlines = stream.Count(b => b == (byte)'\n');
            Assert.Equal(newlines, lines);
            Assert.Equal(0, s.PendingBytes);
            Assert.Equal(55, events.Count(e => e.StartsWith("D:"))); // 5 hand-written + 50 generated
        }

        [Fact]
        public void Unsplit_mixed_stream_produces_expected_events()
        {
            var events = FeedWhole(MixedStream());
            var expected = new List<string>
            {
                "D:0:17512:1", "D:1:17488:1",
                "C:1|TraverseRPM|30.5:1", "C:100|GetHardwareID|:1",
                "K:3;d1;17512;0;\r", "M:3;d1;17512;\r",
                "D:0:-17600:1", "D:1:17500:1",
                "M:" + Frame("3", "d1", "abc", "\r"),
                "D:0:17499:1",
                "M:" + Frame("3", "d2", "17501", "x\r"),
            };
            for (int i = 0; i < 50; i++)
                expected.Add($"D:{i & 1}:{17400 + i * 7}:1");
            Assert.Equal(expected, events);
        }

        [Fact]
        public void Every_two_way_split_point_gives_same_result()
        {
            byte[] stream = MixedStream();
            var reference = FeedWhole(stream);
            for (int k = 0; k <= stream.Length; k++)
            {
                var s = new FrameSplitter(4096, 256);
                var sink = RecordingSink.Create();
                Buffer.BlockCopy(stream, 0, s.Buffer, 0, k);
                s.Commit(k, 1, ref sink);
                Buffer.BlockCopy(stream, k, s.Buffer, s.WriteOffset, stream.Length - k);
                s.Commit(stream.Length - k, 1, ref sink);
                Assert.Equal(reference, sink.Events);
                Assert.Equal(0, s.PendingBytes);
            }
        }

        [Fact]
        public void Byte_at_a_time_and_random_chunks_give_same_result()
        {
            byte[] stream = MixedStream();
            var reference = FeedWhole(stream);
            Assert.Equal(reference, Feed(new FrameSplitter(4096, 256), stream, () => 1, out _));
            var rnd = new Random(7);
            for (int trial = 0; trial < 200; trial++)
            {
                int max = 1 + rnd.Next(64);
                Assert.Equal(reference, Feed(new FrameSplitter(4096, 256), stream, () => 1 + rnd.Next(max), out _));
            }
        }

        [Fact]
        public void Crlf_and_lf_endings_are_equivalent()
        {
            string body = Frame("3", "d1", "17512", "");
            Assert.Equal(FeedWhole(A(body + "\r\n")), FeedWhole(A(body + "\n")));
        }

        [Fact]
        public void Partial_line_is_held_until_newline()
        {
            var s = new FrameSplitter(1024, 128);
            var sink = RecordingSink.Create();
            byte[] f = A(Frame("3", "d1", "17512"));
            Buffer.BlockCopy(f, 0, s.Buffer, 0, 10);
            Assert.Equal(0, s.Commit(10, 5, ref sink));
            Assert.Equal(10, s.PendingBytes);
            Assert.Empty(sink.Events);
            Buffer.BlockCopy(f, 10, s.Buffer, s.WriteOffset, f.Length - 10);
            Assert.Equal(1, s.Commit(f.Length - 10, 6, ref sink));
            Assert.Equal(new[] { "D:0:17512:6" }, sink.Events); // qpc of the read that completed the line
            Assert.Equal(0, s.PendingBytes);
        }

        [Fact]
        public void Overlong_line_without_newline_is_dropped_once_then_recovers()
        {
            const int max = 64;
            var s = new FrameSplitter(1024, max);
            var sink = RecordingSink.Create();
            void Push(byte[] bytes)
            {
                int off = 0;
                while (off < bytes.Length)
                {
                    int n = Math.Min(bytes.Length - off, s.FreeBytes);
                    Buffer.BlockCopy(bytes, off, s.Buffer, s.WriteOffset, n);
                    s.Commit(n, 1, ref sink);
                    off += n;
                    Assert.True(s.FreeBytes >= 1024 - max);
                    Assert.Equal(1024, s.Buffer.Length);
                }
            }

            Push(A(Frame("3", "d1", "17000")));
            Push(A(new string('g', 40)));
            Assert.Equal(40, s.PendingBytes);
            Push(A(new string('g', 40)));            // now 80 > 64 pending: dropped, discarding
            Assert.Equal(0, s.PendingBytes);
            Push(A(new string('g', 5000)));          // still discarding, no further callbacks
            Assert.Equal(0, s.PendingBytes);
            Push(A("tail-of-garbage\n" + Frame("3", "d2", "17100")));

            Assert.Equal(3, sink.Events.Count);
            Assert.Equal("D:0:17000:1", sink.Events[0]);
            Assert.Equal("M:" + new string('g', 80), sink.Events[1]);
            Assert.Equal("D:1:17100:1", sink.Events[2]);
        }

        [Fact]
        public void Overlong_complete_line_is_malformed_regardless_of_fragmentation()
        {
            byte[] stream = A(Frame("3", "d1", "17000") + Frame("1", "Big", new string('v', 300)) + Frame("3", "d2", "17100"));
            foreach (int chunk in new[] { 1, 7, 64, 200, 4096 })
            {
                var events = Feed(new FrameSplitter(4096, 128), stream, () => chunk, out _);
                Assert.Equal(3, events.Count);
                Assert.Equal("D:0:17000:1", events[0]);
                Assert.StartsWith("M:1;Big;vvv", events[1]);
                Assert.Equal("D:1:17100:1", events[2]);
            }
        }

        [Fact]
        public void Buffer_never_grows_and_free_bytes_invariant_holds_under_load()
        {
            var s = new FrameSplitter(8192, 512);
            byte[] stream = MixedStream();
            var big = new byte[stream.Length * 200];
            for (int i = 0; i < 200; i++) Buffer.BlockCopy(stream, 0, big, i * stream.Length, stream.Length);
            var rnd = new Random(3);
            byte[] bufferRef = s.Buffer;
            var events = Feed(s, big, () => rnd.Next(1, 9000), out int lines); // Feed asserts the invariants
            Assert.Same(bufferRef, s.Buffer);
            Assert.Equal(big.Count(b => b == (byte)'\n'), lines);
            Assert.Equal(FeedWhole(stream).Count * 200, events.Count);
        }

        [Fact]
        public void Reset_drops_pending_bytes_and_discard_state()
        {
            var s = new FrameSplitter(1024, 32);
            var sink = RecordingSink.Create();
            byte[] junk = A(new string('j', 40));
            Buffer.BlockCopy(junk, 0, s.Buffer, 0, junk.Length);
            s.Commit(junk.Length, 1, ref sink); // discarding now
            s.Reset();
            byte[] f = A(Frame("3", "d1", "17512"));
            Buffer.BlockCopy(f, 0, s.Buffer, s.WriteOffset, f.Length);
            s.Commit(f.Length, 1, ref sink);
            Assert.Equal(new[] { "M:" + new string('j', 40), "D:0:17512:1" }, sink.Events);

            Buffer.BlockCopy(f, 0, s.Buffer, 0, 5);
            s.Commit(5, 1, ref sink);
            Assert.Equal(5, s.PendingBytes);
            s.Reset();
            Assert.Equal(0, s.PendingBytes);
            Assert.Equal(1024, s.FreeBytes);
        }

        [Fact]
        public void Commit_rejects_out_of_range_counts_and_ctor_validates()
        {
            var s = new FrameSplitter(100, 10);
            var sink = RecordingSink.Create();
            Assert.Throws<ArgumentOutOfRangeException>(() => { var k = sink; s.Commit(101, 0, ref k); });
            Assert.Throws<ArgumentOutOfRangeException>(() => { var k = sink; s.Commit(-1, 0, ref k); });
            Assert.Throws<ArgumentOutOfRangeException>(() => new FrameSplitter(10, 10));
            Assert.Throws<ArgumentOutOfRangeException>(() => new FrameSplitter(10, 0));
            Assert.Equal(0, s.Commit(0, 0, ref sink));
        }
    }
}
