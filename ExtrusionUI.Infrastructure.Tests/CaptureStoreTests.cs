using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ExtrusionUI.Infrastructure.Capture;
using Xunit;

namespace ExtrusionUI.Infrastructure.Tests
{
    public class SampleRingTests
    {
        [Fact]
        public void Raw_path_returns_samples_in_window()
        {
            var r = new SampleRing(64);
            for (int i = 0; i < 40; i++) r.Add(i, i * 10);
            var x = new double[256]; var y = new double[256];
            int n = r.Decimate(10, 20, 100, x, y);
            Assert.Equal(11, n);
            Assert.Equal(10, x[0]); Assert.Equal(100, y[0]);
            Assert.Equal(20, x[10]);
        }

        [Fact]
        public void Wraps_and_only_returns_recent_samples()
        {
            var r = new SampleRing(1 << 11); // 2048
            for (int i = 0; i < 100_000; i++) r.Add(i, i);
            var x = new double[8192]; var y = new double[8192];
            int n = r.Decimate(0, 1e9, 10_000, x, y);
            Assert.True(n > 0);
            Assert.True(x[0] >= 100_000 - 2048, $"oldest returned {x[0]}");
            Assert.Equal(99_999, x[n - 1]);
            for (int i = 1; i < n; i++) Assert.True(x[i] >= x[i - 1]);
        }

        [Fact]
        public void Decimation_keeps_every_pixel_extreme()
        {
            var rnd = new Random(1);
            var r = new SampleRing(1 << 16);
            var t = new double[50_000]; var v = new double[50_000];
            for (int i = 0; i < t.Length; i++) { t[i] = i * 0.001; v[i] = rnd.NextDouble(); r.Add(t[i], v[i]); }
            int pixels = 300;
            var x = new double[1024]; var y = new double[1024];
            int n = r.Decimate(0, 49.999, pixels, x, y);
            Assert.InRange(n, 2, 2 * pixels + 2);
            Assert.Equal(v.Max(), y.Take(n).Max());
            Assert.Equal(v.Min(), y.Take(n).Min());
        }
    }

    public class EnvelopePyramidTests
    {
        private static (double[] t, float[] v, EnvelopePyramid p) Build(int count, int fanout = 64, int seed = 7)
        {
            var rnd = new Random(seed);
            var t = new double[count]; var v = new float[count];
            var p = new EnvelopePyramid(fanout);
            double time = 1000;
            for (int i = 0; i < count; i++)
            {
                time += 0.25 + rnd.NextDouble() * 0.01; // slightly jittered, increasing
                t[i] = time;
                v[i] = (float)(1.75 + Math.Sin(i * 0.0007) * 0.02 + (rnd.NextDouble() - 0.5) * 0.004 + (i % 99_991 == 0 ? 0.1 : 0));
                p.Add(t[i], v[i]);
            }
            return (t, v, p);
        }

        [Theory]
        [InlineData(1_000, 200)]
        [InlineData(300_000, 1500)]
        [InlineData(2_000_000, 1500)]
        [InlineData(2_000_000, 37)]
        public void Envelope_matches_brute_force_range_extremes(int count, int pixels)
        {
            var (t, v, p) = Build(count);
            var x = new double[4 * pixels + 8]; var y = new double[4 * pixels + 8];

            // Only samples in complete level-0 buckets are visible.
            int covered = (int)(p.BucketCount(0) * p.Fanout);
            foreach (var (fa, fb) in new[] { (0.0, 1.0), (0.1, 0.4), (0.5, 0.52), (0.9, 1.0) })
            {
                double lo = t[0] + (t[covered - 1] - t[0]) * fa;
                double hi = t[0] + (t[covered - 1] - t[0]) * fb;
                int n = p.Decimate(lo, hi, pixels, x, y);
                Assert.True(n > 0);
                Assert.True(n <= 2 * pixels + 2, $"{n} points for {pixels} px");

                // Every sample in [lo, hi] lies within the envelope's overall range, and the true extremes
                // (from buckets wholly inside the range) are present.
                float trueMax = float.MinValue, trueMin = float.MaxValue;
                for (int i = 0; i < covered; i++)
                    if (t[i] >= lo && t[i] <= hi) { trueMax = Math.Max(trueMax, v[i]); trueMin = Math.Min(trueMin, v[i]); }
                double envMax = y.Take(n).Max(), envMin = y.Take(n).Min();
                Assert.True(envMax >= trueMax, $"envelope max {envMax} < true {trueMax}");
                Assert.True(envMin <= trueMin, $"envelope min {envMin} > true {trueMin}");

                for (int i = 1; i < n; i++) Assert.True(x[i] >= x[i - 1] - 1e-9, "x must be non-decreasing");
                Assert.True(x[0] >= lo - (t[covered - 1] - t[0]), "starts near lo");
            }
        }

        [Fact]
        public void Builds_levels_and_stays_small()
        {
            var p = new EnvelopePyramid(64);
            for (int i = 0; i < 10_000_000; i++) p.Add(i, 1.75f);
            Assert.True(p.LevelCount >= 3);
            Assert.Equal(10_000_000 / 64, p.BucketCount(0));
            // 10M samples -> 156K level-0 buckets -> ~3 chunks of 1 MB (64K x 16 B); far below 170 B/sample legacy.
            Assert.True(p.BytesUsed < 8L * 1024 * 1024, $"{p.BytesUsed} bytes");
        }

        [Fact]
        public void Tail_after_last_coarse_bucket_is_drawn()
        {
            // 64^2 * 3 + some: level 1 has 3 complete buckets... ensure the newest level-0 buckets show up.
            var p = new EnvelopePyramid(64);
            int count = 64 * 64 * 3 + 64 * 10;
            for (int i = 0; i < count; i++) p.Add(i, i == count - 100 ? 9f : 1f);
            var x = new double[64]; var y = new double[64];
            int n = p.Decimate(0, count, 8, x, y);
            Assert.Contains(9.0, y.Take(n));
        }
    }

    public class CaptureStoreTests
    {
        [Fact]
        public void Spool_roundtrips_to_csv()
        {
            string dir = Path.Combine(Path.GetTempPath(), "capstore-" + Guid.NewGuid().ToString("N"));
            string bin = Path.Combine(dir, "c.bin"), csv = Path.Combine(dir, "c.csv");
            try
            {
                var s = new CaptureStore(bin);
                var expected = new List<(double t, double d, char a)>();
                double t0 = new DateTime(2026, 12, 16, 9, 0, 0).ToOADate();
                for (int i = 0; i < 250_000; i++)
                {
                    double t = t0 + i / 86_400_000.0;
                    double d = Math.Round(1.75 + (i % 37) * 0.001 - (i % 3 == 0 ? 0.0001 : 0), 4);
                    int axis = i & 1;
                    s.Add(axis, t, d);
                    expected.Add((t, d, axis == 0 ? 'X' : 'Y'));
                }
                s.Add(0, t0, -0.5); expected.Add((t0, -0.5, 'X'));
                s.Complete();
                s.Add(0, t0, 1.0); // ignored after Complete

                Assert.Null(s.SpoolError);
                Assert.Equal(expected.Count * (long)CaptureStore.RecordBytes, new FileInfo(bin).Length);

                long rows = CaptureStore.ExportCsv(bin, csv);
                Assert.Equal(expected.Count, rows);

                using var reader = new StreamReader(csv);
                Assert.Equal("Timestamp,Diameter,Axis", reader.ReadLine());
                for (int i = 0; i < expected.Count; i++)
                {
                    string[] f = reader.ReadLine().Split(',');
                    Assert.Equal(expected[i].t, double.Parse(f[0], CultureInfo.InvariantCulture));
                    Assert.Equal(expected[i].d, double.Parse(f[1], CultureInfo.InvariantCulture), 6);
                    Assert.Equal(expected[i].a.ToString(), f[2]);
                    Assert.True(f[1].Split('.')[1].Length >= 3, "at least 3 decimals like legacy N3");
                }
                Assert.Null(reader.ReadLine());
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public void Display_only_store_needs_no_file()
        {
            var s = new CaptureStore(null);
            for (int i = 0; i < 1000; i++) s.Add(i & 1, i, 1.75);
            Assert.Equal(1000, s.SampleCount);
            Assert.Equal(500, s.Realtime(0).Written);
            s.Complete();
        }

        [Fact]
        public void Readers_run_concurrently_with_writer()
        {
            var s = new CaptureStore(null, 1 << 12);
            using var stop = new CancellationTokenSource();
            Exception readerError = null;
            var reader = Task.Run(() =>
            {
                var x = new double[8192]; var y = new double[8192];
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        long w = s.Realtime(0).Written;
                        double hi = w, lo = Math.Max(0, w - 2000);
                        int n = s.Realtime(0).Decimate(lo, hi, 500, x, y);
                        for (int i = 0; i < n; i++)
                            if (y[i] != x[i] * 2) throw new Exception($"torn sample t={x[i]} v={y[i]}");
                        s.Envelope(1).Decimate(0, hi, 700, x, y);
                    }
                }
                catch (Exception e) { readerError = e; }
            });
            for (int i = 0; i < 3_000_000; i++) { s.Add(0, i, i * 2.0); s.Add(1, i, 1.75); }
            stop.Cancel();
            reader.GetAwaiter().GetResult();
            Assert.Null(readerError);
        }
    }
}
