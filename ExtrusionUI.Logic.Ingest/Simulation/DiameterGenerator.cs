using System;

namespace ExtrusionUI.Logic.Ingest.Simulation
{
    /// <summary>Shape of the simulated filament diameter signal. All lengths in mm.</summary>
    public sealed class DiameterProfile
    {
        public double NominalMm = 1.75;
        public double NoiseMm = 0.004;          // gaussian sigma
        public double DriftMmPerMin = 0.0;      // slow linear drift
        public double SineAmpMm = 0.010;        // puller/screw oscillation
        public double SinePeriodS = 7.3;
        public double YOffsetMm = 0.010;        // ovality: Y axis reads slightly different
        public double ExcursionEveryS = 0.0;    // 0 = off. Periodic out-of-spec bump
        public double ExcursionMm = 0.080;
        public double ExcursionMs = 400;

        public override string ToString() =>
            $"nominal={NominalMm} noise={NoiseMm} drift/min={DriftMmPerMin} sine={SineAmpMm}@{SinePeriodS}s " +
            $"yOffset={YOffsetMm} excursion={ExcursionMm}mm/{ExcursionMs}ms every {ExcursionEveryS}s";
    }

    /// <summary>
    /// Deterministic (seeded) diameter source. Values are raw firmware units: mm * 10000 as int,
    /// which SerialService.d1/d2 divide by 10000.
    /// </summary>
    public sealed class DiameterGenerator
    {
        private readonly DiameterProfile _p;
        private readonly Random _rng;
        private double _spare;
        private bool _hasSpare;

        public DiameterGenerator(DiameterProfile profile, int seed = 12345)
        {
            _p = profile;
            _rng = new Random(seed);
        }

        public int NextRaw(int axis, double tSeconds)
        {
            double mm = _p.NominalMm
                        + (axis == 1 ? _p.YOffsetMm : 0.0)
                        + _p.DriftMmPerMin * tSeconds / 60.0
                        + _p.SineAmpMm * Math.Sin(2.0 * Math.PI * tSeconds / _p.SinePeriodS + axis)
                        + Gaussian() * _p.NoiseMm;

            if (_p.ExcursionEveryS > 0 && (tSeconds % _p.ExcursionEveryS) * 1000.0 < _p.ExcursionMs && tSeconds > 1)
                mm += _p.ExcursionMm;

            return (int)Math.Round(mm * 10000.0);
        }

        private double Gaussian()
        {
            if (_hasSpare) { _hasSpare = false; return _spare; }
            double u, v, s;
            do
            {
                u = _rng.NextDouble() * 2.0 - 1.0;
                v = _rng.NextDouble() * 2.0 - 1.0;
                s = u * u + v * v;
            } while (s >= 1.0 || s == 0.0);
            double m = Math.Sqrt(-2.0 * Math.Log(s) / s);
            _spare = v * m;
            _hasSpare = true;
            return u * m;
        }
    }
}
