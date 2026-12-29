using System;
using System.Collections.Generic;
using System.Globalization;
using ExtrusionUI.Logic.Ingest.Simulation;

namespace ExtrusionUI.Perf.Common
{
    /// <summary>Minimal "--key value" / "--flag" parser. Durations accept 90, 90s, 8m, 2h, 1.5h.</summary>
    public sealed class Args
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public Args(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("--")) throw new ArgumentException($"Unexpected argument '{a}'");
                string key = a.Substring(2);
                string value = "true";
                int eq = key.IndexOf('=');
                if (eq >= 0) { value = key.Substring(eq + 1); key = key.Substring(0, eq); }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) value = args[++i];
                _values[key] = value;
            }
        }

        public bool Has(string key) => _values.ContainsKey(key);
        public string Str(string key, string def) => _values.TryGetValue(key, out var v) ? v : def;
        public int Int(string key, int def) => _values.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : def;
        public double Dbl(string key, double def) => _values.TryGetValue(key, out var v) ? double.Parse(v, CultureInfo.InvariantCulture) : def;
        public bool Bool(string key, bool def) => _values.TryGetValue(key, out var v) ? v != "false" && v != "0" && v != "off" : def;

        public TimeSpan Duration(string key, TimeSpan def)
        {
            if (!_values.TryGetValue(key, out var v)) return def;
            if (v == "0" || v.Equals("inf", StringComparison.OrdinalIgnoreCase)) return System.Threading.Timeout.InfiniteTimeSpan;
            char unit = v[^1];
            double n;
            switch (unit)
            {
                case 's': n = double.Parse(v[..^1], CultureInfo.InvariantCulture); return TimeSpan.FromSeconds(n);
                case 'm': n = double.Parse(v[..^1], CultureInfo.InvariantCulture); return TimeSpan.FromMinutes(n);
                case 'h': n = double.Parse(v[..^1], CultureInfo.InvariantCulture); return TimeSpan.FromHours(n);
                default: return TimeSpan.FromSeconds(double.Parse(v, CultureInfo.InvariantCulture));
            }
        }

        public DiameterProfile Profile()
        {
            return new DiameterProfile
            {
                NominalMm = Dbl("nominal", 1.75),
                NoiseMm = Dbl("noise", 0.004),
                DriftMmPerMin = Dbl("drift", 0.0),
                SineAmpMm = Dbl("sine-amp", 0.010),
                SinePeriodS = Dbl("sine-period", 7.3),
                YOffsetMm = Dbl("y-offset", 0.010),
                ExcursionEveryS = Dbl("excursion-every", 0.0),
                ExcursionMm = Dbl("excursion", 0.080),
                ExcursionMs = Dbl("excursion-ms", 400),
            };
        }

        public const string ProfileHelp =
@"  Signal profile (mm):
    --nominal 1.75  --noise 0.004  --drift 0  --sine-amp 0.010  --sine-period 7.3
    --y-offset 0.010  --excursion-every 0 (s, 0=off)  --excursion 0.080  --excursion-ms 400
    --seed 12345";
    }
}
