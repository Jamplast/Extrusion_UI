using ExtrusionUI.Infrastructure.Capture;
using ExtrusionUI.Logic.Configuration;
using System;
using System.Globalization;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>
    /// "Laser signal" section (generic layout): how the program treats a laser axis that stops sending, sends zero or
    /// out-of-range values, or freezes. Saving applies at once (FilamentService.ApplyLaserSignal via LaserSignalChanged).
    /// </summary>
    public sealed class LaserSignalSectionViewModel : ConfigSectionViewModel
    {
        private readonly IAppConfigService _config;
        private readonly ConfigToggleFieldViewModel _stuckOn;
        private readonly ConfigFieldViewModel _stale, _stuckN, _pair, _gap, _minF, _maxF, _minMm, _maxMm;

        public LaserSignalSectionViewModel(IAppConfigService config)
            : base("LaserSignal", "Laser signal",
                   "What the program does when the laser gauge stops sending an axis, sends zero or out-of-range values, or keeps repeating "
                   + "the same value. Affected readings are not shown, not used for spool QC and (zero / out of range) not saved. Saving applies at once.")
        {
            _config = config;
            _stale = Add(Whole("StaleAfter", "No signal after", "ms", "An axis without a usable reading for this long shows NO SIGNAL (and the ovality shows —).", 20, 60000));
            _stuckOn = Add(new ConfigToggleFieldViewModel("StuckDetection", "Detect a frozen axis",
                "On: an axis that repeats exactly the same value many times in a row is shown as STUCK and its readings are left out of QC. "
                + "Turn off if the gauge averages so much that identical values are normal."));
            _stuckN = Add(Whole("StuckSamples", "Frozen after", "readings", "Identical readings in a row before an axis counts as frozen (400 = 0.1 s at 4000 readings per second).", 1, 10000000));
            _pair = Add(Whole("MaxPairAge", "X/Y pairing window", "ms", "X and Y are only combined (average diameter, ovality) when both readings are at most this far apart.", 1, 10000), advanced: true);
            _gap = Add(Whole("GapThreshold", "Gap after", "ms", "A pause between readings longer than this counts as a gap in the spool QC file and breaks the chart line.", 5, 60000), advanced: true);
            _minF = Add(Number("PlausibleMinFactor", "Lowest plausible", "x nominal", "Readings below this share of the nominal diameter are rejected.", 0.001, 0.999), advanced: true);
            _maxF = Add(Number("PlausibleMaxFactor", "Highest plausible", "x nominal", "Readings above this multiple of the nominal diameter are rejected.", 1.001, 100), advanced: true);
            _minMm = Add(Number("PlausibleMinMm", "Lowest plausible (no nominal)", "mm", "Used when no nominal diameter is set.", 0.0001, 100000), advanced: true);
            _maxMm = Add(Number("PlausibleMaxMm", "Highest plausible (no nominal)", "mm", "Used when no nominal diameter is set.", 0.001, 200000), advanced: true);
            Load();
        }

        public override string SavedMessage => "Laser signal settings applied.";

        public override void Load()
        {
            LaserSignalOptions o = _config.LaserSignal;
            _stale.Load(Ms(o.StaleAfter));
            _stuckOn.Load(o.StuckDetection ? bool.TrueString : bool.FalseString);
            _stuckN.Load(o.StuckSamples.ToString(CultureInfo.InvariantCulture));
            _pair.Load(Ms(o.MaxPairAge));
            _gap.Load(Ms(o.GapThreshold));
            _minF.Load(o.PlausibleMinFactor.ToString("0.###", CultureInfo.CurrentCulture));
            _maxF.Load(o.PlausibleMaxFactor.ToString("0.###", CultureInfo.CurrentCulture));
            _minMm.Load(o.PlausibleMinMm.ToString("0.####", CultureInfo.CurrentCulture));
            _maxMm.Load(o.PlausibleMaxMm.ToString("0.###", CultureInfo.CurrentCulture));
            SectionError = null;
        }

        public override ConfigSaveResult Save()
        {
            LaserSignalOptions o;
            try
            {
                o = _config.LaserSignal;
                o.StaleAfter = TimeSpan.FromMilliseconds(Whole(_stale));
                o.StuckDetection = _stuckOn.IsOn;
                o.StuckSamples = (int)Whole(_stuckN);
                o.MaxPairAge = TimeSpan.FromMilliseconds(Whole(_pair));
                o.GapThreshold = TimeSpan.FromMilliseconds(Whole(_gap));
                o.PlausibleMinFactor = Num(_minF);
                o.PlausibleMaxFactor = Num(_maxF);
                o.PlausibleMinMm = Num(_minMm);
                o.PlausibleMaxMm = Num(_maxMm);
                o.Validate();
            }
            catch (Exception ex)
            {
                SectionError = ex.Message;
                return ConfigSaveResult.Fail(ex.Message);
            }
            ConfigSaveResult r = _config.SaveLaserSignal(o);
            if (!r.Success) { SectionError = r.Error; return r; }
            Load();
            return r;
        }

        private static string Ms(TimeSpan t) => Math.Round(t.TotalMilliseconds).ToString("0", CultureInfo.InvariantCulture);

        private static long Whole(ConfigFieldViewModel f)
        {
            if (!long.TryParse((f.Text ?? "").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long v)) throw new ArgumentException(f.Label + ": whole numbers only.");
            return v;
        }

        private static double Num(ConfigFieldViewModel f)
        {
            if (!ConfigValidators.TryNumber(f.Text, out double v)) throw new ArgumentException(f.Label + ": not a number.");
            return v;
        }

        private static ConfigFieldViewModel Whole(string key, string label, string unit, string help, long min, long max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.WholeNumber(min, max))
            { Hint = () => min.ToString(CultureInfo.InvariantCulture) + " to " + max.ToString(CultureInfo.InvariantCulture) };

        private static ConfigFieldViewModel Number(string key, string label, string unit, string help, double min, double max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.Number(min, max))
            { Hint = () => min.ToString(CultureInfo.CurrentCulture) + " to " + max.ToString(CultureInfo.CurrentCulture) };
    }
}
