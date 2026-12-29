using System;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// The "LaserSignal" configuration section: how the app treats a laser gauge axis that stops sending, sends nonsense or
    /// freezes (the gauge has been seen to drop one axis, X or Y, while the other continues, or to stall completely).
    /// Defaults come from the shipped appsettings.json (ConfigFallbacks.LaserSignal only if a value is missing or invalid).
    ///
    /// Thresholds and where they act:
    ///   MaxPairAge   - an X/Y pair (mean diameter, ovality) is only formed when the other axis' last valid sample is at
    ///                  most this old (spool QC, live ovality). Older = that axis is not paired at all.
    ///   StaleAfter   - live display: no valid sample for this long = "NO SIGNAL" for that axis, ovality "—".
    ///                  (The sample-rate meter keeps its own 1 s "no data" threshold, IFilamentService.IsAxisStale.)
    ///   GapThreshold - spool QC gap metrics and chart breaks: two consecutive valid samples further apart than this are a gap.
    ///   StuckSamples - this many identical consecutive raw values = the axis is frozen ("STUCK"); 0 or StuckDetection
    ///                  false = off (firmware averaging can legitimately repeat values; raise it or turn it off then).
    ///   Plausible*   - a raw value outside [PlausibleMinFactor, PlausibleMaxFactor] x nominal (or the absolute
    ///                  [PlausibleMinMm, PlausibleMaxMm] when no usable nominal is set) is invalid: not displayed, not in
    ///                  QC or highest/lowest, not written to the spool file. Zero and negative values are always invalid.
    /// </summary>
    public sealed class LaserSignalOptions
    {
        public const string SectionName = "LaserSignal";

        public TimeSpan MaxPairAge { get; set; } = TimeSpan.FromMilliseconds(50);
        public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMilliseconds(250);
        public TimeSpan GapThreshold { get; set; } = TimeSpan.FromMilliseconds(100);
        public bool StuckDetection { get; set; } = true;
        public int StuckSamples { get; set; } = 400;
        public double PlausibleMinFactor { get; set; } = 0.2;
        public double PlausibleMaxFactor { get; set; } = 3.0;
        public double PlausibleMinMm { get; set; } = 0.1;
        public double PlausibleMaxMm { get; set; } = 10.0;

        public LaserSignalOptions Clone() => (LaserSignalOptions)MemberwiseClone();

        /// <summary>Stuck threshold in samples, 0 = detection off.</summary>
        public int EffectiveStuckSamples => StuckDetection && StuckSamples > 0 ? StuckSamples : 0;

        /// <summary>Throws <see cref="ArgumentException"/> with a short message when a value is out of range.</summary>
        public void Validate()
        {
            Check(MaxPairAge >= TimeSpan.FromMilliseconds(1) && MaxPairAge <= TimeSpan.FromSeconds(10), "MaxPairAge must be 1 ms to 10 s.");
            Check(StaleAfter >= TimeSpan.FromMilliseconds(20) && StaleAfter <= TimeSpan.FromSeconds(60), "StaleAfter must be 20 ms to 60 s.");
            Check(GapThreshold >= TimeSpan.FromMilliseconds(5) && GapThreshold <= TimeSpan.FromSeconds(60), "GapThreshold must be 5 ms to 60 s.");
            Check(StuckSamples >= 0 && StuckSamples <= 10_000_000, "StuckSamples must be 0 (off) to 10000000.");
            Check(PlausibleMinFactor > 0 && PlausibleMinFactor < 1, "PlausibleMinFactor must be above 0 and below 1.");
            Check(PlausibleMaxFactor > 1 && PlausibleMaxFactor <= 100, "PlausibleMaxFactor must be above 1 and at most 100.");
            Check(PlausibleMinMm > 0 && PlausibleMinMm < PlausibleMaxMm, "PlausibleMinMm must be above 0 and below PlausibleMaxMm.");
            Check(PlausibleMaxMm <= 200000, "PlausibleMaxMm must be at most 200000.");
        }

        /// <summary>
        /// Plausible raw band (mm x 10000, inclusive) for a nominal diameter in mm (NaN/unset = absolute band). The relative
        /// band is used only when the nominal itself lies inside the absolute band (a nominal of 0 or a wildly mistyped one
        /// falls back to the absolute band), and it is clipped to the absolute band. The lower bound is at least 1 (raw &lt;= 0
        /// is never plausible).
        /// </summary>
        public void PlausibleRawBand(double nominalMm, out int loRaw, out int hiRaw)
        {
            double lo = PlausibleMinMm, hi = PlausibleMaxMm;
            if (nominalMm > PlausibleMinMm && nominalMm < PlausibleMaxMm)
            {
                lo = Math.Max(lo, nominalMm * PlausibleMinFactor);
                hi = Math.Min(hi, nominalMm * PlausibleMaxFactor);
            }
            loRaw = (int)Math.Max(1, Math.Round(lo * 10000.0));
            double h = Math.Round(hi * 10000.0);
            hiRaw = h >= int.MaxValue ? int.MaxValue : (int)Math.Max(loRaw, h);
        }

        /// <summary>The per-sample gate: one subtraction and one unsigned compare (raw in [loRaw, hiRaw]).</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static bool IsPlausible(int raw, int loRaw, uint spanRaw) => (uint)(raw - loRaw) <= spanRaw;

        /// <summary>
        /// Stuck detection, one step per plausible sample of one axis: counts identical consecutive raw values and returns
        /// true once <paramref name="same"/> repeats reached <paramref name="threshold"/> (int.MaxValue = off). The first
        /// sample of a run is never stuck; a different value ends the run.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static bool StuckStep(int raw, ref int last, ref bool has, ref int same, int threshold)
        {
            if (has && raw == last) return same >= threshold || ++same >= threshold;
            last = raw; has = true; same = 0;
            return false;
        }

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new ArgumentException(message);
        }
    }
}
