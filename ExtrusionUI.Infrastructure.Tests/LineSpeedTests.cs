using System;
using ExtrusionUI.Infrastructure.LineSpeed;
using Xunit;

namespace ExtrusionUI.Infrastructure.Tests
{
    /// <summary>Line speed estimator, sample-rate meter, spacing math and 32-bit word decoding.</summary>
    public sealed class LineSpeedTests
    {
        private const double Read = 0.25;     // read interval, s

        private static LineSpeedEstimator New(double window = 10) => new LineSpeedEstimator(window, 5, 1500, 2);

        private static void Feed(LineSpeedEstimator est, ref double t, ref double exact, double mPerMin, double seconds, double res = 1, Random jitter = null)
        {
            double end = t + seconds;
            double last = t;
            while (t < end)
            {
                t += Read + (jitter != null ? (jitter.NextDouble() - 0.5) * 0.04 : 0);
                exact += mPerMin / 60.0 * (t - last);
                last = t;
                est.Feed(t, Math.Floor(exact / res + 1e-9) * res);
            }
        }

        [Theory]
        [InlineData(100)]
        [InlineData(25)]
        [InlineData(300)]
        [InlineData(600)]
        public void ConstantSpeed_OneMetreResolution_IsAccurate(double speed)
        {
            var est = New();
            double t = 0, len = 0.3;
            var rnd = new Random(1);
            Feed(est, ref t, ref len, speed, 30, 1, rnd);
            LineSpeedEstimate e = est.Evaluate(t, 1);
            Assert.True(e.HasSpeed);
            Assert.False(e.Stopped);
            // Timing error only: at most ~ read interval / window.
            Assert.InRange(e.MetresPerMinute, speed * 0.975, speed * 1.025);
            Assert.True(e.Uncertainty > 0 && e.Uncertainty < speed * 0.03, e.Uncertainty.ToString());
            Assert.False(e.LowConfidence);          // at least 4 changes in 10 s from 25 m/min up
        }

        [Fact]
        public void ConstantSpeed_AverageOverManyWindowsIsUnbiased()
        {
            var est = New();
            double t = 0, len = 0, sum = 0;
            int n = 0;
            var rnd = new Random(7);
            Feed(est, ref t, ref len, 100, 12, 1, rnd);
            for (int i = 0; i < 200; i++)
            {
                Feed(est, ref t, ref len, 100, 1, 1, rnd);
                sum += est.Evaluate(t, 1).MetresPerMinute; n++;
            }
            Assert.InRange(sum / n, 99, 101);
        }

        [Fact]
        public void SpeedChange_IsFollowedWithinOneWindow()
        {
            var est = New(10);
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 20);
            Assert.InRange(est.Evaluate(t, 1).MetresPerMinute, 97, 103);
            Feed(est, ref t, ref len, 200, 5);
            double mid = est.Evaluate(t, 1).MetresPerMinute;
            Assert.InRange(mid, 120, 180);                       // half way through the window: between the two
            Feed(est, ref t, ref len, 200, 6);
            Assert.InRange(est.Evaluate(t, 1).MetresPerMinute, 194, 206);
        }

        [Fact]
        public void BigSlowdown_ConvergesQuickly_WithoutBouncingBackUp()
        {
            var est = New(10);
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 200, 20);
            double prev = double.MaxValue, max = 0;
            for (int i = 0; i < 40; i++)          // 10 s at 50 m/min, evaluated every read
            {
                Feed(est, ref t, ref len, 50, Read);
                double v = est.Evaluate(t, 1).MetresPerMinute;
                if (i >= 16) max = Math.Max(max, v);     // after 4 s
                prev = v;
            }
            Assert.True(max < 65, "bounced to " + max);
            Assert.InRange(prev, 45, 55);
        }

        [Fact]
        public void BigSpeedup_IsFollowedWithinAFewSeconds()
        {
            var est = New(10);
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 20);
            Feed(est, ref t, ref len, 500, 3);
            Assert.InRange(est.Evaluate(t, 1).MetresPerMinute, 430, 570);
        }

        [Fact]
        public void ResetToZeroMidRun_RestartsWindow_AndHoldsLastSpeedMeanwhile()
        {
            var est = New();
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 120, 20);
            len = 0;                                              // end of spool / operator reset
            t += Read; est.Feed(t, 0);
            LineSpeedEstimate held = est.Evaluate(t, 1);
            Assert.True(held.HasSpeed);
            Assert.True(held.LowConfidence);
            Assert.InRange(held.MetresPerMinute, 115, 125);
            Assert.Equal(1, est.Restarts);
            Feed(est, ref t, ref len, 120, 12);
            LineSpeedEstimate e = est.Evaluate(t, 1);
            Assert.InRange(e.MetresPerMinute, 116, 124);
            Assert.False(e.LowConfidence);
        }

        [Fact]
        public void Stopped_DecaysThenReportsZero()
        {
            var est = New();
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 15);
            // Line stops: counter frozen, reads continue.
            double frozen = Math.Floor(len);
            double peak = est.Evaluate(t, 1).MetresPerMinute;
            for (int i = 0; i < 8; i++) { t += Read; est.Feed(t, frozen); }   // 2 s
            LineSpeedEstimate decaying = est.Evaluate(t, 1);
            Assert.False(decaying.Stopped);
            Assert.True(decaying.MetresPerMinute < peak, decaying.MetresPerMinute + " vs " + peak);
            Assert.True(decaying.LowConfidence);
            for (int i = 0; i < 16; i++) { t += Read; est.Feed(t, frozen); }  // +4 s = 6 s > stop timeout 5 s
            LineSpeedEstimate stopped = est.Evaluate(t, 1);
            Assert.True(stopped.Stopped);
            Assert.Equal(0, stopped.MetresPerMinute);
        }

        [Fact]
        public void NeverMoved_IsStoppedAfterTimeout_NotBefore()
        {
            var est = New();
            double t = 0;
            for (int i = 0; i < 8; i++) { t += Read; est.Feed(t, 500); }
            LineSpeedEstimate e = est.Evaluate(t, 1);
            Assert.False(e.HasSpeed);
            Assert.False(e.Stopped);
            Assert.True(double.IsNaN(e.MetresPerMinute));
            for (int i = 0; i < 20; i++) { t += Read; est.Feed(t, 500); }
            Assert.True(est.Evaluate(t, 1).Stopped);
        }

        [Fact]
        public void FewChanges_AreLowConfidence()
        {
            var est = New(10);
            double t = 0, len = 0.5;
            Feed(est, ref t, ref len, 12, 7);       // 1 m every 5 s: two changes
            LineSpeedEstimate e = est.Evaluate(t, 1);
            Assert.True(e.ChangesInWindow < 3);
            Assert.True(e.LowConfidence);
        }

        [Fact]
        public void GarbageAndJumps_AreIgnoredOrRestart()
        {
            var est = New();
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 15);
            t += Read; est.Feed(t, double.NaN);
            t += Read; est.Feed(t, double.PositiveInfinity);
            Assert.Equal(2, est.Invalid);
            long restarts = est.Restarts;
            t += Read; est.Feed(t, len + 100000);      // counter set by hand: implausible jump
            Assert.Equal(restarts + 1, est.Restarts);
            LineSpeedEstimate e = est.Evaluate(t, 1);
            Assert.False(double.IsInfinity(e.MetresPerMinute));
        }

        [Fact]
        public void LongReadGap_RestartsInsteadOfMisTiming()
        {
            var est = New();
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 15);
            long r = est.Restarts;
            t += 30; len += 50; est.Feed(t, Math.Floor(len));   // 30 s without a read (link dropped)
            Assert.Equal(r + 1, est.Restarts);
        }

        [Fact]
        public void ResolutionHint_ZeroOrGarbage_IsLearnedFromSteps()
        {
            var est = New();
            double t = 0, len = 0;
            Feed(est, ref t, ref len, 100, 15, 0.5);
            Assert.InRange(est.Evaluate(t, 0).MetresPerMinute, 97, 103);
            Assert.Equal(0.5, est.Evaluate(t, double.NaN).Resolution, 6);
            Assert.Equal(0.5, est.Evaluate(t, -3).Resolution, 6);
        }

        // ------------------------------------------------------------------ word order / type

        [Fact]
        public void PlcWords_DecodesBothWordOrdersAndTypes()
        {
            int value = 123456;                 // 0x0001E240
            ushort lo = (ushort)(value & 0xFFFF), hi = (ushort)(value >> 16);
            Assert.Equal(123456, PlcWords.Read32(new ushort[] { 9, lo, hi }, 1, highWordFirst: false, isFloat: false));
            Assert.Equal(123456, PlcWords.Read32(new ushort[] { hi, lo }, 0, highWordFirst: true, isFloat: false));
            // Wrong order gives a value 65536x off: the symptom the Config screen hint describes.
            Assert.NotEqual(123456, PlcWords.Read32(new ushort[] { lo, hi }, 0, highWordFirst: true, isFloat: false));
            Assert.Equal(-2, PlcWords.Read32(new ushort[] { 0xFFFE, 0xFFFF }, 0, false, false));

            int bits = BitConverter.SingleToInt32Bits(1234.5f);
            ushort flo = (ushort)(bits & 0xFFFF), fhi = (ushort)((uint)bits >> 16);
            Assert.Equal(1234.5, PlcWords.Read32(new ushort[] { flo, fhi }, 0, false, true), 3);
            Assert.Equal(1234.5, PlcWords.Read32(new ushort[] { fhi, flo }, 0, true, true), 3);
            Assert.True(double.IsNaN(PlcWords.Read32(new ushort[] { 1 }, 0, false, false)));
            Assert.True(double.IsNaN(PlcWords.Read32(new ushort[] { 1, 2 }, 5, false, false)));
        }

        // ------------------------------------------------------------------ spacing

        [Theory]
        [InlineData(100, 4000, 0.41667)]
        [InlineData(100, 1000, 1.66667)]
        [InlineData(60, 1000, 1.0)]
        public void Spacing_Math(double speed, double rate, double mm)
        {
            Assert.Equal(mm, SampleSpacing.Millimetres(speed, rate), 4);
        }

        [Theory]
        [InlineData(0, 4000)]
        [InlineData(100, 0)]
        [InlineData(double.NaN, 4000)]
        [InlineData(100, double.NaN)]
        [InlineData(-5, 4000)]
        [InlineData(100, double.PositiveInfinity)]
        public void Spacing_UnknownInputs_AreNaN_NeverInfinity(double speed, double rate)
        {
            Assert.True(double.IsNaN(SampleSpacing.Millimetres(speed, rate)));
        }

        // ------------------------------------------------------------------ sample-rate meter

        private static void Tick(SampleRateMeter m, ref double t, ref long x, ref long y, double rateX, double rateY, double seconds, double dt = 0.05)
        {
            double end = t + seconds;
            double ax = x, ay = y;
            while (t < end)
            {
                t += dt;
                ax += rateX * dt; ay += rateY * dt;
                x = (long)ax; y = (long)ay;
                m.Update(0, x, t);
                m.Update(1, y, t);
            }
        }

        [Fact]
        public void RateMeter_MeasuresEachAxis()
        {
            var m = new SampleRateMeter();
            double t = 0; long x = 0, y = 0;
            Tick(m, ref t, ref x, ref y, 4000, 2000, 5);
            Assert.InRange(m.Rate(0), 3990, 4010);
            Assert.InRange(m.Rate(1), 1995, 2005);
            Assert.False(m.IsStale(0));
            Assert.False(m.IsStale(1));
        }

        [Fact]
        public void RateMeter_FollowsRateChangeQuickly()
        {
            var m = new SampleRateMeter();
            double t = 0; long x = 0, y = 0;
            Tick(m, ref t, ref x, ref y, 4000, 4000, 5);
            Tick(m, ref t, ref x, ref y, 1000, 1000, 2.2);
            Assert.InRange(m.Rate(0), 990, 1010);
        }

        [Fact]
        public void RateMeter_OneAxisStops_OtherUnaffected_NoNaNLeak()
        {
            var m = new SampleRateMeter();
            double t = 0; long x = 0, y = 0;
            Tick(m, ref t, ref x, ref y, 4000, 4000, 3);
            Tick(m, ref t, ref x, ref y, 4000, 0, 1.5);          // Y axis stops sending
            Assert.True(m.IsStale(1));
            Assert.True(double.IsNaN(m.Rate(1)));
            Assert.False(m.IsStale(0));
            Assert.InRange(m.Rate(0), 3990, 4010);
            Assert.True(double.IsNaN(SampleSpacing.Millimetres(100, m.Rate(1))));
            Tick(m, ref t, ref x, ref y, 4000, 4000, 2.5);       // Y comes back
            Assert.False(m.IsStale(1));
            Assert.InRange(m.Rate(1), 3990, 4010);
        }

        [Fact]
        public void RateMeter_BothStop_AndNeverStarted_AreStale()
        {
            var m = new SampleRateMeter();
            double t = 0; long x = 0, y = 0;
            Tick(m, ref t, ref x, ref y, 0, 0, 3);
            Assert.True(m.IsStale(0) && m.IsStale(1));
            Assert.True(double.IsNaN(m.Rate(0)));
            Tick(m, ref t, ref x, ref y, 4000, 4000, 3);
            Tick(m, ref t, ref x, ref y, 0, 0, 1.2);
            Assert.True(m.IsStale(0) && m.IsStale(1));
        }

        [Fact]
        public void RateMeter_CounterGoesBackwards_Restarts_BadInputsIgnored()
        {
            var m = new SampleRateMeter();
            double t = 0; long x = 0, y = 0;
            Tick(m, ref t, ref x, ref y, 4000, 4000, 3);
            m.Update(0, 5, t + 0.05);              // source restarted
            Assert.True(double.IsNaN(m.Rate(0)));
            m.Update(7, 100, t);                   // no such axis
            m.Update(0, 100, double.NaN);
            Assert.True(double.IsNaN(m.Rate(5)));
            Assert.True(m.IsStale(-1));
        }
    }
}
