using System;
using System.Diagnostics;
using ExtrusionUI.Infrastructure.Capture;
using Xunit;

namespace ExtrusionUI.Infrastructure.Tests
{
    /// <summary>
    /// Laser axis dropout handling: pairing age, plausibility gate, gap/coverage metrics, stuck detection, reset at start,
    /// chart gap breaks.
    /// </summary>
    public class LaserSignalTests
    {
        private static readonly long T0 = 10_000_000_000L;                       // any non-zero Stopwatch time
        private static long Ms(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);
        private static int R(double mm) => (int)Math.Round(mm * 10000);

        private static SpoolQc NewQc(double pairMs = 50, double gapMs = 100)
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.82, 1.68, 0.05);
            qc.SetSignalThresholds(Ms(pairMs), Ms(gapMs));
            qc.Reset(T0);
            return qc;
        }

        // ------------------------------------------------------------------ pairing age

        [Fact]
        public void Y_does_not_pair_with_an_X_older_than_MaxPairAge()
        {
            var qc = NewQc();
            qc.AddX(R(1.75), T0 + Ms(1));
            qc.AddY(R(1.76), T0 + Ms(1));                // fresh pair: D 1.755, O 0.01
            qc.AddY(R(1.76), T0 + Ms(1 + 50));           // exactly MaxPairAge: still pairs
            qc.AddY(R(1.90), T0 + Ms(1 + 51));           // X too old: not paired (would be O 0.15)
            var s = qc.Snapshot(T0 + Ms(60));
            Assert.Equal(2, s.Pairs);
            Assert.Equal(0.01, s.O.Max, 9);
            Assert.Equal(3, s.Y.Count);                   // Y statistics still count every valid Y
        }

        [Fact]
        public void Dead_X_does_not_fabricate_ovality_or_a_reject()
        {
            // Audit case: X stops (its last reading 1.725, a dip), Y continues for 10 s and drifts to 1.79 (in spec). Before
            // the fix every Y paired with the frozen X: ovality up to 0.065 against a true ~0.01, REJECT from the 0.05 limit.
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, double.NaN, double.NaN, 0.05);
            qc.SetSignalThresholds(Ms(50), Ms(100));
            qc.Reset(T0);
            long t = T0;
            for (int i = 0; i < 4000; i++) { t += Ms(0.25); qc.AddY(R(1.760), t); qc.AddX(R(1.751), t); }
            qc.AddX(R(1.725), t);                          // last X reading before X dies
            for (int i = 0; i < 4000; i++) { t += Ms(0.25); qc.AddY(R(1.760), t); }
            for (int i = 0; i < 36000; i++) { t += Ms(0.25); qc.AddY(R(1.790), t); }
            var s = qc.Snapshot(t);
            Assert.Equal(0.035, s.O.Max, 9);               // only the 50 ms right after X died pair with its last value
            Assert.InRange(s.Pairs, 4199, 4201);           // 4000 healthy + 200 within MaxPairAge, nothing later
            Assert.NotEqual(2, s.Status);                  // no false REJECT
            Assert.Equal("IN SPEC", s.StatusText);
        }

        [Fact]
        public void Untimed_calls_keep_the_old_pairing()
        {
            var qc = new SpoolQc();
            qc.SetSignalThresholds(Ms(50), Ms(100));
            qc.AddX(R(1.75));
            for (int i = 0; i < 10; i++) qc.AddY(R(1.76));
            Assert.Equal(10, qc.Snapshot().Pairs);
        }

        [Fact]
        public void Excursion_flag_of_a_stale_axis_is_cleared()
        {
            var qc = NewQc();
            long t = T0 + Ms(1);
            qc.AddX(R(1.90), t); qc.AddY(R(1.75), t);    // X out of spec: excursion 1
            // X dies while out of spec; Y alone for 1 s, then Y goes out of spec: a new excursion (X's flag is history).
            for (int i = 0; i < 1000; i++) { t += Ms(1); qc.AddY(R(1.75), t); }
            t += Ms(1); qc.AddY(R(1.90), t);
            Assert.Equal(2, qc.Snapshot(t).Excursions);

            // Control: with X live (and still out of spec), the Y excursion is part of the same running one.
            var qc2 = NewQc();
            t = T0 + Ms(1);
            qc2.AddX(R(1.90), t); qc2.AddY(R(1.75), t);
            for (int i = 0; i < 100; i++) { t += Ms(1); qc2.AddX(R(1.90), t); qc2.AddY(R(1.75), t); }
            t += Ms(1); qc2.AddX(R(1.90), t); qc2.AddY(R(1.90), t);
            Assert.Equal(1, qc2.Snapshot(t).Excursions);
        }

        // ------------------------------------------------------------------ gaps and coverage

        [Fact]
        public void Gap_metrics_count_interior_and_open_gaps()
        {
            var qc = NewQc();
            long t = T0;
            for (int i = 1; i <= 1000; i++) qc.AddX(R(1.75), T0 + Ms(i));           // 0..1 s
            for (int i = 1500; i <= 2000; i++) qc.AddX(R(1.75), T0 + Ms(i));        // 0.5 s gap, then to 2 s
            var s = qc.Snapshot(T0 + Ms(2000));
            Assert.Equal(1, s.XSignal.GapCount);
            Assert.Equal(0.5, s.XSignal.GapLongestSeconds, 3);
            Assert.Equal(0.5, s.XSignal.GapTotalSeconds, 3);
            Assert.Equal(74.9, s.XSignal.CoveragePct, 0);                              // 1.499 s of 2 s
            Assert.Equal(2.0, s.ElapsedSeconds, 6);
            // Y never sent: one open gap over the whole spool, 0 % coverage.
            Assert.Equal(1, s.YSignal.GapCount);
            Assert.Equal(2.0, s.YSignal.GapTotalSeconds, 3);
            Assert.Equal(0.0, s.YSignal.CoveragePct, 6);
        }

        [Fact]
        public void Gap_at_spool_start_and_still_open_gap_at_the_end()
        {
            var qc = NewQc();
            for (int i = 300; i <= 1000; i++) qc.AddY(R(1.75), T0 + Ms(i));         // first sample 0.3 s after Start
            var s = qc.Snapshot(T0 + Ms(1400));                                        // and silent for the last 0.4 s
            Assert.Equal(2, s.YSignal.GapCount);
            Assert.Equal(0.7, s.YSignal.GapTotalSeconds, 3);
            Assert.Equal(0.4, s.YSignal.GapLongestSeconds, 3);
            // Intervals at the threshold are not gaps.
            var qc2 = NewQc(gapMs: 100);
            qc2.AddX(R(1.75), T0 + Ms(1)); qc2.AddX(R(1.75), T0 + Ms(101));
            Assert.Equal(0, qc2.Snapshot(T0 + Ms(101)).XSignal.GapCount);
        }

        [Fact]
        public void Snapshot_without_time_has_no_coverage_and_no_open_gap()
        {
            var qc = NewQc();
            qc.AddX(R(1.75), T0 + Ms(1));
            var s = qc.Snapshot();
            Assert.True(double.IsNaN(s.XSignal.CoveragePct));
            Assert.True(double.IsNaN(s.ElapsedSeconds));
            Assert.Equal(0, s.YSignal.GapCount);
            Assert.True(double.IsNaN(SpoolQcSnapshot.Empty.XSignal.CoveragePct));
            Assert.Equal(0, SpoolQcSnapshot.Empty.XSignal.Invalid);
        }

        [Fact]
        public void Invalid_and_stuck_samples_are_counted_not_used()
        {
            var qc = NewQc();
            long t = T0;
            for (int i = 0; i < 100; i++) { t += Ms(1); qc.AddX(R(1.75), t); qc.AddY(R(1.75), t); }
            for (int i = 0; i < 7; i++) qc.AddInvalid(0);
            // Y frozen for 0.5 s (stuck samples every 1 ms), then live again.
            for (int i = 0; i < 500; i++) { t += Ms(1); qc.AddX(R(1.75), t); qc.AddStuck(1, t); }
            for (int i = 0; i < 100; i++) { t += Ms(1); qc.AddX(R(1.75), t); qc.AddY(R(1.76), t); }
            var s = qc.Snapshot(t);
            Assert.Equal(7, s.XSignal.Invalid);
            Assert.Equal(500, s.YSignal.Stuck);
            Assert.Equal(0.5, s.YSignal.StuckSeconds, 3);
            Assert.Equal(200, s.Y.Count);                  // frozen samples are not in the statistics
            Assert.Equal(200, s.Pairs);                    // nor paired
            Assert.Equal(1, s.YSignal.GapCount);           // the frozen stretch is a gap in valid data
            Assert.Equal(0.501, s.YSignal.GapLongestSeconds, 3);
            Assert.Equal(0, s.XSignal.GapCount);
        }

        // ------------------------------------------------------------------ reset at start

        [Fact]
        public void Reset_clears_statistics_and_signal_state()
        {
            var qc = NewQc();
            for (int i = 1; i <= 100; i++) { qc.AddX(R(1.75), T0 + Ms(i)); qc.AddY(R(1.90), T0 + Ms(i)); }
            qc.AddInvalid(1); qc.AddStuck(0, T0 + Ms(101));
            long start2 = T0 + Ms(5000);
            qc.Reset(start2);
            var s = qc.Snapshot(start2 + Ms(50));
            Assert.False(s.HasData);
            Assert.Equal(-1, s.Status);
            Assert.Equal(0, s.Pairs);
            Assert.Equal(0, s.Excursions);
            Assert.Equal(0, s.XSignal.Invalid + s.YSignal.Invalid + s.XSignal.Stuck);
            Assert.Equal(0, s.XSignal.GapCount);           // 50 ms after Start: not a gap yet
            // The old X must not pair with a new Y after the reset.
            qc.AddY(R(1.75), start2 + Ms(60));
            Assert.Equal(0, qc.Snapshot(start2 + Ms(60)).Pairs);
        }

        // ------------------------------------------------------------------ plausibility gate

        [Theory]
        [InlineData(0, false)]
        [InlineData(-10000, false)]                          // legacy "nan" -> -1.00 mm
        [InlineData(-1, false)]
        [InlineData(3499, false)]                            // < 0.2 x 1.75
        [InlineData(3500, true)]
        [InlineData(17500, true)]
        [InlineData(52500, true)]                            // 3 x 1.75
        [InlineData(52501, false)]
        [InlineData(int.MinValue, false)]
        [InlineData(int.MaxValue, false)]
        public void Plausibility_gate_around_nominal(int raw, bool ok)
        {
            new LaserSignalOptions().PlausibleRawBand(1.75, out int lo, out int hi);
            Assert.Equal(3500, lo);
            Assert.Equal(52500, hi);
            Assert.Equal(ok, LaserSignalOptions.IsPlausible(raw, lo, (uint)(hi - lo)));
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(0.0)]
        [InlineData(500.0)]                                  // mistyped nominal outside the absolute band
        public void Plausibility_falls_back_to_the_absolute_band(double nominal)
        {
            new LaserSignalOptions().PlausibleRawBand(nominal, out int lo, out int hi);
            Assert.Equal(1000, lo);                          // 0.1 mm
            Assert.Equal(100000, hi);                        // 10 mm
            uint span = (uint)(hi - lo);
            Assert.False(LaserSignalOptions.IsPlausible(0, lo, span));
            Assert.False(LaserSignalOptions.IsPlausible(999, lo, span));
            Assert.True(LaserSignalOptions.IsPlausible(17500, lo, span));
            Assert.False(LaserSignalOptions.IsPlausible(100001, lo, span));
        }

        [Fact]
        public void Plausible_band_lower_bound_is_never_below_one()
        {
            var o = new LaserSignalOptions { PlausibleMinMm = 0.00001, PlausibleMinFactor = 0.000001 };
            o.PlausibleRawBand(1.75, out int lo, out _);
            Assert.Equal(1, lo);
            Assert.False(LaserSignalOptions.IsPlausible(0, lo, 1000));
        }

        // ------------------------------------------------------------------ stuck detection

        [Fact]
        public void Stuck_after_threshold_identical_values()
        {
            int last = 0, same = 0; bool has = false;
            bool S(int raw) => LaserSignalOptions.StuckStep(raw, ref last, ref has, ref same, 3);
            Assert.False(S(5));                              // first sample of a run
            Assert.False(S(5));                              // 1 repeat
            Assert.False(S(5));                              // 2
            Assert.True(S(5));                               // 3 repeats = stuck
            Assert.True(S(5));                               // stays stuck
            Assert.False(S(6));                              // value changed: run over
            Assert.False(S(6));
            Assert.Equal(1, same);
        }

        [Fact]
        public void Stuck_detection_off()
        {
            var o = new LaserSignalOptions { StuckDetection = false };
            Assert.Equal(0, o.EffectiveStuckSamples);
            Assert.Equal(0, new LaserSignalOptions { StuckSamples = 0 }.EffectiveStuckSamples);
            Assert.Equal(400, new LaserSignalOptions().EffectiveStuckSamples);
            int last = 0, same = 0; bool has = false;
            for (int i = 0; i < 100000; i++) Assert.False(LaserSignalOptions.StuckStep(7, ref last, ref has, ref same, int.MaxValue));
        }

        // ------------------------------------------------------------------ options

        [Fact]
        public void Options_defaults_are_valid_and_ranges_are_checked()
        {
            new LaserSignalOptions().Validate();
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { MaxPairAge = TimeSpan.Zero }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { StaleAfter = TimeSpan.FromMilliseconds(5) }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { GapThreshold = TimeSpan.FromMinutes(5) }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { StuckSamples = -1 }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { PlausibleMinFactor = 1.5 }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { PlausibleMaxFactor = 0.9 }.Validate());
            Assert.Throws<ArgumentException>(() => new LaserSignalOptions { PlausibleMinMm = 20 }.Validate());
        }

        // ------------------------------------------------------------------ chart gap breaks

        [Fact]
        public void GapBreaks_inserts_NaN_at_the_gap_midpoint()
        {
            var xs = new double[64]; var ys = new double[64];
            int n = 0;
            for (int i = 0; i < 10; i++) { xs[n] = i * 0.01; ys[n] = 1.75; n++; }          // 0 .. 0.09
            for (int i = 0; i < 10; i++) { xs[n] = 2.0 + i * 0.01; ys[n] = 1.76; n++; }    // 2.00 .. 2.09
            int m = GapBreaks.Insert(xs, ys, n, 0.1);
            Assert.Equal(21, m);
            Assert.True(double.IsNaN(ys[10]));
            Assert.Equal((0.09 + 2.0) / 2, xs[10], 9);
            Assert.Equal(0.09, xs[9], 9);
            Assert.Equal(2.0, xs[11], 9);
            Assert.Equal(1.76, ys[11], 9);
            for (int i = 1; i < m; i++) Assert.True(xs[i] > xs[i - 1]);                     // still ascending
        }

        [Fact]
        public void GapBreaks_leaves_even_sparse_data_alone_and_respects_capacity()
        {
            // Evenly spaced but sparse (slow scanner / coarse buckets): spacing 0.5 s > 0.1 s, but no break between all.
            var xs = new double[16]; var ys = new double[16];
            for (int i = 0; i < 10; i++) { xs[i] = i * 0.5; ys[i] = 1.75; }
            Assert.Equal(10, GapBreaks.Insert(xs, ys, 10, 0.1));
            for (int i = 0; i < 10; i++) Assert.False(double.IsNaN(ys[i]));

            // Four clusters (three gaps), room for only two breaks: the earlier two get one, nothing is overwritten.
            var x2 = new double[42]; var y2 = new double[42];
            for (int c = 0; c < 4; c++)
                for (int i = 0; i < 10; i++) { x2[c * 10 + i] = c * 10 + i * 0.01; y2[c * 10 + i] = c * 10 + i; }
            int m = GapBreaks.Insert(x2, y2, 40, 0.1);
            Assert.Equal(42, m);
            Assert.True(double.IsNaN(y2[10]) && double.IsNaN(y2[21]));
            int k = 0;
            for (int i = 0; i < m; i++)
            {
                if (double.IsNaN(y2[i])) continue;
                Assert.Equal(k, y2[i]); k++;              // every original point, in order
            }
            Assert.Equal(40, k);
            Assert.Equal(0, GapBreaks.Insert(x2, y2, 0, 0.1));
            Assert.Equal(1, GapBreaks.Insert(x2, y2, 1, 0.1));
        }
    }
}
