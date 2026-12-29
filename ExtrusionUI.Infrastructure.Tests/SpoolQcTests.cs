using System;
using System.Collections.Generic;
using System.Linq;
using ExtrusionUI.Infrastructure.Capture;
using Xunit;

namespace ExtrusionUI.Infrastructure.Tests
{
    public class SpoolQcTests
    {
        private const double Eps = 1e-9;

        private static void AssertStat(IList<double> v, QcStat s)
        {
            Assert.Equal(v.Count, s.Count);
            if (v.Count == 0) { Assert.True(double.IsNaN(s.Mean)); return; }
            double mean = v.Average();
            double sd = v.Count > 1 ? Math.Sqrt(v.Sum(a => (a - mean) * (a - mean)) / (v.Count - 1)) : 0;
            Assert.Equal(mean, s.Mean, 9);
            Assert.Equal(sd, s.StdDev, 9);
            Assert.Equal(v.Min(), s.Min, 12);
            Assert.Equal(v.Max(), s.Max, 12);
        }

        [Theory]
        [InlineData(1, 1.80, 1.70, 1.85, 1.65, 0.03)]
        [InlineData(2, 1.80, 1.70, 1.80, 1.70, 0.02)]
        [InlineData(3, 1.78, 1.72, 1.86, 1.64, double.NaN)]
        public void Matches_brute_force_on_random_data(int seed, double up, double lo, double outUp, double outLo, double ovLim)
        {
            var rnd = new Random(seed);
            var qc = new SpoolQc();
            qc.SetThresholds(up, lo, outUp, outLo, ovLim);

            var xs = new List<double>(); var ys = new List<double>(); var ds = new List<double>(); var os = new List<double>();
            int inTol = 0, dOut = 0, ovOver = 0, oosSamples = 0, excursions = 0;
            int? lastX = null; bool xOos = false, yOos = false;
            int outUpR = (int)Math.Round(outUp * 10000), outLoR = (int)Math.Round(outLo * 10000);
            int upR = (int)Math.Round(up * 10000), loR = (int)Math.Round(lo * 10000);
            int ovR = double.IsNaN(ovLim) ? int.MaxValue : (int)Math.Round(ovLim * 10000);

            for (int i = 0; i < 20000; i++)
            {
                bool isX = rnd.Next(3) != 0;                                 // uneven interleave
                int raw = 17500 + (int)Math.Round((rnd.NextDouble() - 0.5) * 2 * 1200);  // 1.63 .. 1.87 mm
                bool oos = raw >= outUpR || raw <= outLoR;
                if (oos) { oosSamples++; if (!xOos && !yOos) excursions++; }
                if (isX)
                {
                    qc.AddX(raw); xs.Add(raw / 10000.0); lastX = raw; xOos = oos;
                }
                else
                {
                    qc.AddY(raw); ys.Add(raw / 10000.0); yOos = oos;
                    if (lastX.HasValue)
                    {
                        double d = (lastX.Value + raw) / 20000.0;
                        int o = Math.Abs(lastX.Value - raw);
                        ds.Add(d); os.Add(o / 10000.0);
                        double d2 = lastX.Value + raw;
                        if (d2 <= 2.0 * upR && d2 >= 2.0 * loR) inTol++;
                        if (d2 >= 2.0 * outUpR || d2 <= 2.0 * outLoR) dOut++;
                        if (o >= ovR) ovOver++;
                    }
                }
            }

            var s = qc.Snapshot();
            AssertStat(xs, s.X); AssertStat(ys, s.Y); AssertStat(ds, s.D); AssertStat(os, s.O);
            Assert.Equal(ds.Count, s.Pairs);
            Assert.Equal(100.0 * inTol / ds.Count, s.InTolerancePct, 9);
            Assert.Equal(100.0 * dOut / ds.Count, s.OutOfSpecPct, 9);
            Assert.Equal(oosSamples, s.OutOfSpecSamples);
            Assert.Equal(excursions, s.Excursions);
            Assert.True(excursions > 0);
            if (double.IsNaN(ovLim)) Assert.True(double.IsNaN(s.OvalityOverPct));
            else Assert.Equal(100.0 * ovOver / ds.Count, s.OvalityOverPct, 9);
            Assert.Equal(os.Max(), s.OvalityMax, 12);

            double mean = ds.Average();
            double sd = Math.Sqrt(ds.Sum(a => (a - mean) * (a - mean)) / (ds.Count - 1));
            Assert.Equal((outUp - outLo) / (6 * sd), s.Cp, 9);
            Assert.Equal(Math.Min(outUp - mean, mean - outLo) / (3 * sd), s.Cpk, 9);
        }

        [Fact]
        public void Y_before_any_X_is_not_paired()
        {
            var qc = new SpoolQc();
            qc.AddY(17500); qc.AddY(17600);
            var s = qc.Snapshot();
            Assert.Equal(2, s.Y.Count);
            Assert.Equal(0, s.Pairs);
            Assert.True(double.IsNaN(s.D.Mean));
            Assert.True(double.IsNaN(s.OvalityMax));
            Assert.True(s.HasData);

            qc.AddX(17000); qc.AddY(17400);
            s = qc.Snapshot();
            Assert.Equal(1, s.Pairs);
            Assert.Equal(1.72, s.D.Mean, 12);
            Assert.Equal(0.04, s.O.Mean, 12);
            Assert.Equal(0, s.D.StdDev);
        }

        [Fact]
        public void Each_Y_pairs_with_most_recent_X()
        {
            var qc = new SpoolQc();
            qc.AddX(17000); qc.AddX(18000); qc.AddY(17800); qc.AddY(18200);
            var s = qc.Snapshot();
            Assert.Equal(2, s.Pairs);
            Assert.Equal((1.79 + 1.81) / 2, s.D.Mean, 12);
            Assert.Equal(0.02, s.O.Max, 12);
            Assert.Equal(0.02, s.O.Min, 12);
        }

        [Fact]
        public void Sigma_zero_gives_NaN_capability()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, 0.05);
            for (int i = 0; i < 100; i++) { qc.AddX(17500); qc.AddY(17500); }
            var s = qc.Snapshot();
            Assert.Equal(100, s.Pairs);
            Assert.Equal(0, s.D.StdDev);
            Assert.True(double.IsNaN(s.Cp));
            Assert.True(double.IsNaN(s.Cpk));
            Assert.Equal(100, s.InTolerancePct, 12);
            Assert.Equal(0, s.OutOfSpecPct, 12);
            Assert.Equal(0, s.OvalityOverPct, 12);
        }

        [Fact]
        public void Unset_limits_give_NaN_and_count_nothing()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
            qc.AddX(1); qc.AddY(99999); qc.AddX(50000); qc.AddY(2);
            var s = qc.Snapshot();
            Assert.True(double.IsNaN(s.InTolerancePct));
            Assert.True(double.IsNaN(s.OutOfSpecPct));
            Assert.True(double.IsNaN(s.Cp));
            Assert.True(double.IsNaN(s.Cpk));
            Assert.True(double.IsNaN(s.OvalityOverPct));
            Assert.Equal(0, s.Excursions);
            Assert.Equal(0, s.OutOfSpecSamples);
        }

        [Fact]
        public void Non_positive_ovality_limit_is_disabled()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.8, 1.7, 1.8, 1.7, 0);
            qc.AddX(17500); qc.AddY(17500);
            Assert.True(double.IsNaN(qc.Snapshot().OvalityOverPct));
            Assert.True(double.IsNaN(qc.Snapshot().OvalityLimit));
        }

        [Fact]
        public void Excursions_count_entries_into_out_of_spec_across_axes()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, double.NaN);
            qc.AddX(17500); qc.AddY(17500);           // ok
            qc.AddX(18600);                           // X out -> excursion 1
            qc.AddY(18700);                           // Y out too, still the same excursion
            qc.AddX(17500);                           // X back, Y still out -> same excursion
            qc.AddY(17500);                           // all back
            qc.AddY(16400);                           // Y low out -> excursion 2
            qc.AddY(16300);                           // still out
            qc.AddY(17500); qc.AddX(18500);           // X at limit (>=) -> excursion 3
            var s = qc.Snapshot();
            Assert.Equal(3, s.Excursions);
            Assert.Equal(5, s.OutOfSpecSamples);
        }

        [Fact]
        public void Reset_clears_statistics_but_keeps_limits()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, 0.01);
            qc.AddX(19000); qc.AddY(16000);
            qc.Reset();
            var s = qc.Snapshot();
            Assert.False(s.HasData);
            Assert.Equal(0, s.Excursions);
            Assert.Equal(0, s.OutOfSpecSamples);
            Assert.Equal(1.85, s.OutUpper);
            qc.AddY(17500);                            // no X since reset: not paired
            Assert.Equal(0, qc.Snapshot().Pairs);
            Assert.False(SpoolQcSnapshot.Empty.HasData);
        }

        // ------------------------------------------------------------------ histogram

        [Fact]
        public void Histogram_range_is_oos_limits_plus_quarter_span()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, double.NaN);
            var s = qc.Snapshot();
            Assert.Equal(1.60, s.HistogramLow, 9);       // span 0.20, margin 0.05
            Assert.Equal(1.90, s.HistogramHigh, 9);
            Assert.Equal(SpoolQc.HistogramBinCount, s.HistogramBins.Length);
        }

        [Fact]
        public void Histogram_falls_back_to_upper_lower_when_oos_unset()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, double.NaN, double.NaN, double.NaN);
            var s = qc.Snapshot();
            Assert.Equal(1.675, s.HistogramLow, 9);
            Assert.Equal(1.825, s.HistogramHigh, 9);
        }

        [Fact]
        public void Histogram_disabled_without_limits()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
            qc.AddX(17500); qc.AddY(17500);
            var s = qc.Snapshot();
            Assert.True(double.IsNaN(s.HistogramLow));
            Assert.Equal(0, s.HistogramBins.Sum());
            Assert.Equal(0, s.HistogramUnder + s.HistogramOver);
            Assert.Equal(SpoolQc.HistogramBinCount, SpoolQcSnapshot.Empty.HistogramBins.Length);
        }

        [Fact]
        public void Histogram_matches_brute_force_including_edges()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, double.NaN);   // range [1.60, 1.90): lo2 32000, span2 6000
            var rnd = new Random(7);
            var expect = new int[SpoolQc.HistogramBinCount];
            long under = 0, over = 0;
            void Pair(int x, int y)
            {
                qc.AddX(x); qc.AddY(y);
                long off = (long)x + y - 32000;
                if (off < 0) under++;
                else if (off >= 6000) over++;
                else expect[off * 64 / 6000]++;
            }
            Pair(16000, 16000);          // exactly the low edge -> bin 0
            Pair(15999, 16000);          // just below -> underflow
            Pair(19000, 19000);          // exactly the high edge -> overflow (half-open)
            Pair(18999, 19000);          // just inside -> bin 63
            for (int i = 0; i < 50000; i++)
                Pair(17500 + rnd.Next(-2000, 2001), 17500 + rnd.Next(-2000, 2001));

            var s = qc.Snapshot();
            Assert.Equal(expect, s.HistogramBins);
            Assert.Equal(under, s.HistogramUnder);
            Assert.Equal(over, s.HistogramOver);
            Assert.Equal(s.Pairs, s.HistogramBins.Sum() + s.HistogramUnder + s.HistogramOver);
            Assert.True(s.HistogramBins[0] >= 1 && s.HistogramBins[63] >= 1);
        }

        [Fact]
        public void Histogram_reset_on_capture_start_and_range_change_only()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, 0.05);
            qc.AddX(17500); qc.AddY(17500);
            Assert.Equal(1, qc.Snapshot().HistogramBins.Sum());

            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, 0.02);          // same range (ovality only): kept
            Assert.Equal(1, qc.Snapshot().HistogramBins.Sum());

            qc.SetThresholds(1.80, 1.70, 1.86, 1.65, 0.02);          // range changed: rebinned
            var s = qc.Snapshot();
            Assert.Equal(0, s.HistogramBins.Sum());
            Assert.Equal(1, s.Pairs);                                 // other statistics keep going

            qc.AddX(17500); qc.AddY(17500);
            qc.Reset();
            Assert.Equal(0, qc.Snapshot().HistogramBins.Sum());
        }

        [Fact]
        public void Histogram_snapshot_is_a_copy()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, double.NaN);
            qc.AddX(17500); qc.AddY(17500);
            var a = qc.Snapshot();
            Assert.Same(a.HistogramBins, qc.Snapshot().HistogramBins);   // no new pairs: reused
            qc.AddX(17500); qc.AddY(17500);
            var b = qc.Snapshot();
            Assert.Equal(1, a.HistogramBins.Sum());
            Assert.Equal(2, b.HistogramBins.Sum());
        }

        [Fact]
        public void Status_from_x_y_extremes_and_ovality()
        {
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.85, 1.65, 0.06);
            Assert.Equal(-1, qc.Snapshot().Status);
            qc.AddX(17500); qc.AddY(17500);
            Assert.Equal("IN SPEC", qc.Snapshot().StatusText);
            qc.AddY(18000);                                            // Y at upper
            Assert.Equal(1, qc.Snapshot().Status);
            qc.AddX(16500);                                            // X at OOS low
            Assert.Equal(2, qc.Snapshot().Status);

            qc.Reset();
            qc.AddX(17200); qc.AddY(17800);                            // ovality 0.06 at limit
            Assert.Equal("REJECT", qc.Snapshot().StatusText);
        }
    }
}
