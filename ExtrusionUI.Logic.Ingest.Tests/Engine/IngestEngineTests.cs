using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Engine;
using ExtrusionUI.Logic.Ingest.Framing;
using Xunit;
using Xunit.Abstractions;

namespace ExtrusionUI.Logic.Ingest.Tests.Engine
{
    public class IngestEngineTests
    {
        private readonly ITestOutputHelper _out;
        private readonly ConcurrentQueue<string> _log = new();
        public IngestEngineTests(ITestOutputHelper output) => _out = output;

        private IngestOptions Opts(int ring = 1 << 16) => new IngestOptions
        {
            RingCapacity = ring,
            ReconnectInitialDelayMs = 5,
            ReconnectMaxDelayMs = 20,
            Log = s => _log.Enqueue(s),
            Name = "test",
        };

        private void DumpLog() { foreach (var l in _log) _out.WriteLine(l); }

        private static void AssertSequence(DiameterSample[] got, int startRaw, int count)
        {
            Assert.Equal(count, got.Length);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(startRaw + i, got[i].Raw);
                Assert.Equal((byte)(i & 1), got[i].Axis);
            }
        }

        [Fact]
        public void FragmentedReads_DeliverAllSamplesInOrder()
        {
            const int frames = 20000;
            var src = new ScriptedSource();
            byte[] all = TestFrames.Diameters(frames);
            // Random fragment sizes 1..37 so frames are split at every possible offset.
            var rng = new Random(7);
            for (int p = 0; p < all.Length;)
            {
                int n = Math.Min(rng.Next(1, 38), all.Length - p);
                src.Data(all.AsSpan(p, n).ToArray());
                p += n;
            }
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            Assert.True(TestFrames.WaitUntil(() => c.Count >= frames), $"got {c.Count}");
            e.Stop();
            DumpLog();

            AssertSequence(c.Snapshot(), 10000, frames);
            var st = e.GetStats();
            Assert.Equal(frames, st.DiameterSamples);
            Assert.Equal(frames, st.FramesParsed);
            Assert.Equal(all.Length, st.BytesRead);
            Assert.Equal(0, st.ChecksumErrors);
            Assert.Equal(0, st.MalformedFrames);
            Assert.Equal(0, st.DroppedSamples);
            Assert.True(st.ArrivalOk(c.Snapshot()));
        }

        [Fact]
        public void CommandsChecksumAndMalformed_AreRoutedAndCounted()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            byte[] bad = new byte[64];
            int n = FrameEncoder.WriteInt(bad, FrameEncoder.PrefixX, 12345, corruptChecksum: true);
            src.Data(FrameEncoder.Build("3", "HardwareID", "3"));
            src.Data(bad.AsSpan(0, n).ToArray());
            src.Data(Encoding.ASCII.GetBytes("garbage-without-semicolons\r\n"));
            src.Data(TestFrames.Diameters(2));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 2 && !c.Commands.IsEmpty));
            var st = e.GetStats();
            e.Stop();
            DumpLog();

            Assert.True(c.Commands.TryDequeue(out var cmd));
            Assert.Equal("3", cmd.DeviceId);
            Assert.Equal("HardwareID", cmd.Command);
            Assert.Equal("3", cmd.Value);
            Assert.Equal(1, st.Commands);
            Assert.Equal(1, st.ChecksumErrors);
            Assert.Equal(1, st.MalformedFrames);
            Assert.Equal(2, st.DiameterSamples);
            Assert.Contains(_log, l => l.Contains("checksum error"));
            Assert.Contains(_log, l => l.Contains("garbage-without-semicolons"));
        }

        [Fact]
        public void ZeroRead_Disconnects_ThenReconnects_AndKeepsDelivering()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            var events = new ConcurrentQueue<bool>();
            using var e = new IngestEngine(src, c, Opts());
            e.ConnectionChanged += events.Enqueue;
            e.Start();
            src.Data(TestFrames.Diameters(100));
            src.Disconnect();
            src.Data(TestFrames.Diameters(100, startRaw: 10100));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 200), $"got {c.Count}");
            var st = e.GetStats();
            e.Stop();
            DumpLog();

            AssertSequence(c.Snapshot(), 10000, 200);
            Assert.Equal(1, st.Reconnects);
            Assert.True(st.Connected);
            Assert.Equal(2, src.OpenCount);
            Assert.Equal(new[] { true, false, true, false }, events.ToArray()); // last false = Stop
        }

        [Fact]
        public void PartialFrameAcrossDisconnect_IsDiscarded_NotGlued()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            byte[] f = TestFrames.Diameters(1);
            src.Data(f.AsSpan(0, 7).ToArray()); // half a frame
            src.Disconnect();
            src.Data(TestFrames.Diameters(2, startRaw: 20000));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 2));
            var st = e.GetStats();
            e.Stop();
            Assert.Equal(new[] { 20000, 20001 }, c.Snapshot().Select(s => s.Raw).ToArray());
            Assert.Equal(0, st.MalformedFrames + st.ChecksumErrors);
        }

        [Fact]
        public void ThrowingRead_IOExceptionReconnects_OtherExceptionResyncs_ThreadSurvives()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            src.Data(TestFrames.Diameters(10));
            src.Throw(new IOException("port gone"));
            src.Data(TestFrames.Diameters(10, startRaw: 10010));
            src.Throw(new FormatException("bug"));
            src.Data(TestFrames.Diameters(10, startRaw: 10020));
            src.Throw(new UnauthorizedAccessException("in use"));
            src.Data(TestFrames.Diameters(10, startRaw: 10030));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 40), $"got {c.Count}");
            var st = e.GetStats();
            long readerEx = e.ReaderExceptions;
            e.Stop();
            DumpLog();

            AssertSequence(c.Snapshot(), 10000, 40);
            Assert.Equal(2, st.Reconnects);
            Assert.Equal(1, readerEx);
        }

        [Fact]
        public void OpenFailures_BackOff_AndCountReconnectOnlyOnSuccess()
        {
            var src = new ScriptedSource();
            src.AllowOpen.Reset();
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            Thread.Sleep(100);
            Assert.False(e.GetStats().Connected);
            src.AllowOpen.Set();
            src.Data(TestFrames.Diameters(4));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 4));
            var st = e.GetStats();
            e.Stop();
            Assert.True(st.Connected);
            Assert.Equal(0, st.Reconnects); // first successful connect is not a reconnect
            Assert.Contains(_log, l => l.Contains("open failed"));
        }

        [Fact]
        public void SlowConsumer_RingFull_DropsWithoutBlockingReader()
        {
            const int frames = 20000;
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            var release = new ManualResetEventSlim(false);
            // First batch blocks until the reader has pushed everything: the ring (1024) must overflow.
            c.OnBatch = b => { if (b == 1) release.Wait(5000); };
            using var e = new IngestEngine(src, c, Opts(ring: 1024));
            e.Start();
            src.Data(TestFrames.Diameters(frames));
            // The reader must finish parsing all frames even though the consumer is stuck.
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().DiameterSamples == frames), "reader blocked by consumer");
            var mid = e.GetStats();
            release.Set();
            Assert.True(TestFrames.WaitUntil(() => c.Count + e.GetStats().DroppedSamples >= frames));
            Thread.Sleep(50);
            var st = e.GetStats();
            e.Stop();
            DumpLog();

            Assert.True(mid.RingDepthNow > 0);
            Assert.True(st.DroppedSamples > 0);
            Assert.Equal(frames, c.Count + st.DroppedSamples);
            // What did arrive is still strictly in order (drops lose the newest, never reorder).
            var got = c.Snapshot();
            for (int i = 1; i < got.Length; i++) Assert.True(got[i].Raw > got[i - 1].Raw);
            Assert.Contains(_log, l => l.Contains("ring full"));
            _out.WriteLine($"dropped {st.DroppedSamples} of {frames}, delivered {got.Length}");
        }

        [Fact]
        public void ThrowingConsumer_IsCounted_AndKeepsReceiving()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            c.OnBatch = b => { if (b <= 2) throw new InvalidOperationException("consumer bug"); };
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            src.Data(TestFrames.Diameters(2));
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().ConsumerExceptions >= 1));
            src.Data(TestFrames.Diameters(2, startRaw: 30000));
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().ConsumerExceptions >= 2));
            src.Data(TestFrames.Diameters(2, startRaw: 40000));
            Assert.True(TestFrames.WaitUntil(() => c.Count >= 2));
            var st = e.GetStats();
            e.Stop();
            Assert.Equal(2, st.ConsumerExceptions);
            Assert.Equal(new[] { 40000, 40001 }, c.Snapshot().Select(s => s.Raw).ToArray());
            Assert.Contains(_log, l => l.Contains("consumer bug"));
        }

        [Fact]
        public void SendWhileDisconnected_IsFlushedAfterConnect_BoundedDropOldest()
        {
            var src = new ScriptedSource();
            src.AllowOpen.Reset();
            var c = new CollectingConsumer();
            var o = Opts();
            o.MaxPendingSends = 256;
            using var e = new IngestEngine(src, c, o);
            e.Start();
            for (int i = 0; i < 300; i++) Assert.True(e.Send(FrameEncoder.Build("1", "SetX", i.ToString())));
            Thread.Sleep(50);
            Assert.Empty(src.Written);
            src.AllowOpen.Set();
            Assert.True(TestFrames.WaitUntil(() => src.Written.Count >= 256));
            Thread.Sleep(30);
            e.Stop();
            var written = src.Written.Select(b => Encoding.ASCII.GetString(b)).ToArray();
            Assert.Equal(256, written.Length);
            Assert.StartsWith("1;SetX;44;", written[0]); // 0..43 were dropped (oldest first)
            Assert.StartsWith("1;SetX;299;", written[255]);
            Assert.Equal(44, e.DroppedSends);
            Assert.False(e.Send(new byte[] { 1 })); // stopped
        }

        [Fact]
        public void WriteTimeout_CountsError_DropsFrame_WriterSurvives()
        {
            var src = new ScriptedSource { WriteTimeouts = 3 };
            var c = new CollectingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().Connected));
            for (int i = 0; i < 5; i++) e.Send(FrameEncoder.Build("1", "Get" + i, ""));
            Assert.True(TestFrames.WaitUntil(() => src.Written.Count >= 2));
            var st = e.GetStats();
            e.Send(FrameEncoder.Build("1", "Later", ""));
            Assert.True(TestFrames.WaitUntil(() => src.Written.Count >= 3));
            e.Stop();
            Assert.Equal(3, st.WriteErrors);
            var written = src.Written.Select(b => Encoding.ASCII.GetString(b)).ToArray();
            Assert.StartsWith("1;Get3;", written[0]);
            Assert.StartsWith("1;Get4;", written[1]);
            Assert.StartsWith("1;Later;", written[2]);
        }

        [Fact]
        public void Stop_IsPrompt_WhenReadIsBlocked()
        {
            var src = new ScriptedSource(); // no steps: Read blocks until Close
            var c = new CollectingConsumer();
            var e = new IngestEngine(src, c, Opts());
            e.Start();
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().Connected));
            Thread.Sleep(50);
            var sw = Stopwatch.StartNew();
            e.Stop();
            sw.Stop();
            _out.WriteLine($"Stop took {sw.Elapsed.TotalMilliseconds:0.0} ms");
            Assert.True(sw.ElapsedMilliseconds < 1000);
            Assert.False(e.GetStats().Connected);
            e.Stop(); // idempotent
            e.Dispose();
        }

        [Fact]
        public void Stop_IsPrompt_DuringBackoff_AndFromCallbacks()
        {
            var src = new ScriptedSource();
            src.AllowOpen.Reset();
            var o = Opts();
            o.ReconnectInitialDelayMs = 5000;
            o.ReconnectMaxDelayMs = 5000;
            var e = new IngestEngine(src, new CollectingConsumer(), o);
            e.Start();
            Thread.Sleep(50);
            var sw = Stopwatch.StartNew();
            e.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");

            // Stop called from a consumer callback must not deadlock (consumer thread is not joined).
            var src2 = new ScriptedSource();
            var c2 = new CollectingConsumer();
            IngestEngine? e2 = null;
            var stopped = new ManualResetEventSlim();
            c2.OnBatch = _ => { e2!.Stop(); stopped.Set(); };
            e2 = new IngestEngine(src2, c2, Opts());
            e2.Start();
            src2.Data(TestFrames.Diameters(2));
            Assert.True(stopped.Wait(3000));
        }

        [Fact]
        public void StopDrainsRing_SamplesReadBeforeStopAreDelivered()
        {
            var src = new ScriptedSource();
            var c = new CollectingConsumer();
            var gate = new ManualResetEventSlim(false);
            c.OnBatch = b => { if (b == 1) gate.Wait(2000); };
            var e = new IngestEngine(src, c, Opts());
            e.Start();
            src.Data(TestFrames.Diameters(2));
            Assert.True(TestFrames.WaitUntil(() => c.Batches >= 1));
            src.Data(TestFrames.Diameters(100, startRaw: 50000));
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().DiameterSamples >= 102));
            var t = new Thread(() => { Thread.Sleep(50); gate.Set(); });
            t.Start();
            e.Stop();
            Assert.Equal(102, c.Count);
        }
    }

    internal static class StatsAssertExtensions
    {
        /// <summary>All samples carry a plausible, non-decreasing arrival timestamp.</summary>
        public static bool ArrivalOk(this IngestStats _, DiameterSample[] s)
        {
            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i].ArrivalQpc <= 0 || s[i].ArrivalQpc > now) return false;
                if (i > 0 && s[i].ArrivalQpc < s[i - 1].ArrivalQpc) return false;
            }
            return true;
        }
    }
}
