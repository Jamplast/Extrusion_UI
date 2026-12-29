using System;
using System.Diagnostics;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Engine;
using Xunit;
using Xunit.Abstractions;

namespace ExtrusionUI.Logic.Ingest.Tests.Engine
{
    public class SpscRingTests
    {
        private readonly ITestOutputHelper _out;
        public SpscRingTests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Capacity_RoundsUpToPowerOfTwo()
        {
            Assert.Equal(8, new SpscRing<long>(5).Capacity);
            Assert.Equal(1024, new SpscRing<long>(1024).Capacity);
            Assert.Equal(2, new SpscRing<long>(1).Capacity);
        }

        [Fact]
        public void TryWrite_FailsWhenFull_AndSucceedsAfterRead()
        {
            var r = new SpscRing<long>(4);
            for (int i = 0; i < 4; i++) Assert.True(r.TryWrite(i));
            Assert.False(r.TryWrite(99));
            Assert.Equal(4, r.Count);

            Span<long> dst = stackalloc long[2];
            Assert.Equal(2, r.ReadBatch(dst));
            Assert.Equal(0, dst[0]);
            Assert.Equal(1, dst[1]);
            Assert.True(r.TryWrite(4));
            Assert.True(r.TryWrite(5));
            Assert.False(r.TryWrite(6));
        }

        [Fact]
        public void Wraparound_PreservesOrder()
        {
            var r = new SpscRing<long>(8);
            var dst = new long[5];
            long next = 0, expect = 0;
            for (int round = 0; round < 1000; round++)
            {
                for (int i = 0; i < 5; i++) Assert.True(r.TryWrite(next++));
                int n = r.ReadBatch(dst);
                Assert.Equal(5, n);
                for (int i = 0; i < n; i++) Assert.Equal(expect++, dst[i]);
            }
            Assert.Equal(0, r.Count);
            Assert.Equal(0, r.ReadBatch(dst));
        }

        [Fact]
        public void TryWriteBatch_WritesWhatFits_AndWraps()
        {
            var r = new SpscRing<long>(8);
            var dst = new long[8];
            Assert.Equal(6, r.TryWriteBatch(new long[] { 0, 1, 2, 3, 4, 5 }));
            Assert.Equal(4, r.ReadBatch(dst.AsSpan(0, 4)));
            // 2 left, 6 free; write crosses the end of the array.
            Assert.Equal(6, r.TryWriteBatch(new long[] { 6, 7, 8, 9, 10, 11, 12 }));
            Assert.Equal(8, r.ReadBatch(dst));
            Assert.Equal(new long[] { 4, 5, 6, 7, 8, 9, 10, 11 }, dst);
        }

        [Fact]
        public void Concurrent_10M_PreservesOrderWithoutLoss()
        {
            const long N = 10_000_000;
            var r = new SpscRing<long>(1 << 16);
            long producerSpins = 0;
            var sw = Stopwatch.StartNew();
            var producer = new Thread(() =>
            {
                for (long i = 0; i < N; i++)
                    while (!r.TryWrite(i)) { producerSpins++; Thread.SpinWait(1); }
            }) { IsBackground = true };
            producer.Start();

            var buf = new long[4096];
            long expect = 0;
            long errors = 0;
            while (expect < N)
            {
                int n = r.ReadBatch(buf);
                if (n == 0) { Thread.SpinWait(1); continue; }
                for (int i = 0; i < n; i++)
                    if (buf[i] != expect++) errors++;
                if (sw.ElapsedMilliseconds > 30000) break;
            }
            producer.Join();
            sw.Stop();
            Assert.Equal(0, errors);
            Assert.Equal(N, expect);
            _out.WriteLine($"10M items: {sw.Elapsed.TotalMilliseconds:0} ms = {N / sw.Elapsed.TotalSeconds / 1e6:0.0} M items/s (producer full-spins {producerSpins:N0})");
        }

        [Fact]
        public void Concurrent_DiameterSamples_Throughput()
        {
            const int N = 4_000_000;
            var r = new SpscRing<DiameterSample>(1 << 20);
            var sw = Stopwatch.StartNew();
            var producer = new Thread(() =>
            {
                for (int i = 0; i < N; i++)
                    while (!r.TryWrite(new DiameterSample(i, i, (byte)(i & 1)))) Thread.SpinWait(1);
            }) { IsBackground = true };
            producer.Start();
            var buf = new DiameterSample[4096];
            int got = 0;
            long bad = 0;
            while (got < N)
            {
                int n = r.ReadBatch(buf);
                for (int i = 0; i < n; i++)
                    if (buf[i].Raw != got + i || buf[i].ArrivalQpc != got + i) bad++;
                got += n;
            }
            producer.Join();
            Assert.Equal(0, bad);
            _out.WriteLine($"4M DiameterSample: {N / sw.Elapsed.TotalSeconds / 1e6:0.0} M samples/s");
        }
    }
}
