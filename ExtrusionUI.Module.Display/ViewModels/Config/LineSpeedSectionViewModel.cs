using ExtrusionUI.Infrastructure.LineSpeed;
using ExtrusionUI.Logic.Configuration;
using ExtrusionUI.Logic.ModbusTCP;
using System;
using System.Globalization;
using System.Windows.Threading;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>
    /// "Line speed" section: where the PLC keeps the spool length counter, how to decode it, and the speed/spacing
    /// settings. Live status (250 ms while the screen is shown) shows the raw and scaled length, the computed speed and the
    /// number of changes seen, for verifying the registers, word order and units on site. Saving applies at once.
    /// </summary>
    public sealed class LineSpeedSectionViewModel : ConfigSectionViewModel
    {
        private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

        private readonly IAppConfigService _config;
        private readonly ILineSpeedService _service;
        private readonly ConfigToggleFieldViewModel _enabled, _highWordFirst, _floatValues;
        private readonly ConfigFieldViewModel _current, _set, _wheel, _scale, _interval, _window, _warn, _stop, _maxSpeed;
        private DispatcherTimer _timer;
        private LineSpeedSnapshot _shown;
        private string _stateText, _rawText, _lengthText, _speedText, _changesText, _readsText, _lastErrorText;
        private string _stateKey;

        public LineSpeedSectionViewModel(IAppConfigService config, ILineSpeedService service)
            : base("LineSpeed", "Line speed",
                   "Line speed at the scanner from the PLC spool length counter (the length wheel next to the scanner), read over the PLC connection above. "
                   + "Sample spacing on the main screen = line speed ÷ measured sample rate. Read only; saving applies at once.")
        {
            _config = config;
            _service = service;

            _enabled = Add(new ConfigToggleFieldViewModel("LineSpeedEnabled", "Line speed enabled", "Off: no length registers are read; line speed, spacing and spool length show \"—\"."));
            _current = Add(Register("CurrentLengthRegister", "Current length register", "Zero-based holding register of the wound length (%MD1201 = 2402 on the Delta MC). Two registers.", allowOff: false));
            _set = Add(Register("SetLengthRegister", "Target length register", "Target spool length (%MD1202 = 2404). -1 = do not read.", allowOff: true));
            _wheel = Add(Register("WheelLengthRegister", "Wheel length register", "Length added per wheel pulse (%MD1200 = 2400); used as the counter resolution. -1 = learn it from the counter.", allowOff: true));
            _highWordFirst = Add(new ConfigToggleFieldViewModel("HighWordFirst", "High word first", "Order of the two registers of a 32-bit value. Delta PLCs: off (low word first). If the length jumps by 65536 steps, switch it."));
            _scale = Add(Number("MetresPerCount", "Metres per count", "m", "1 when the counter is in metres; 0.1 for decimetres, 0.001 for millimetres.", 0.000001, 1000));
            _interval = Add(Whole("ReadInterval", "Read interval", "ms", "How often the length is read (one request for all three values).", 50, 10000));
            _window = Add(Number("SpeedWindow", "Speed window", "s", "Speed is averaged over this time. Longer is steadier; shorter follows speed changes faster.", 1, 600));
            _warn = Add(Number("SpacingWarningMm", "Spacing warning", "mm", "Sample spacing coarser than this is shown in orange.", 0.001, 100000));

            _floatValues = Add(new ConfigToggleFieldViewModel("FloatValues", "Values are REAL (float)", "On if the PLC stores the lengths as REAL instead of DINT (e.g. a wheel length of 0.1 m)."), advanced: true);
            _stop = Add(Number("StopTimeout", "Stopped after", "s", "No length change for this long (or 3 expected changes, if longer) shows Stopped.", 0.5, 600), advanced: true);
            _maxSpeed = Add(Number("MaxLineSpeed", "Maximum line speed", "m/min", "A length step faster than this is treated as a jump (counter set by hand), not as movement.", 1, 100000), advanced: true);
            Load();
        }

        // ------------------------------------------------------------ live status

        public string StateKey { get => _stateKey; private set => SetProperty(ref _stateKey, value); }
        public string StateText { get => _stateText; private set => SetProperty(ref _stateText, value); }
        public string RawText { get => _rawText; private set => SetProperty(ref _rawText, value); }
        public string LengthText { get => _lengthText; private set => SetProperty(ref _lengthText, value); }
        public string SpeedText { get => _speedText; private set => SetProperty(ref _speedText, value); }
        public string ChangesText { get => _changesText; private set => SetProperty(ref _changesText, value); }
        public string ReadsText { get => _readsText; private set => SetProperty(ref _readsText, value); }
        public string LastErrorText { get => _lastErrorText; private set => SetProperty(ref _lastErrorText, value); }

        public override string SavedMessage => "Line speed settings applied.";

        public override void Activate()
        {
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = StatusInterval };
                _timer.Tick += (s, e) => RefreshStatus();
            }
            _timer.Start();
            RefreshStatus();
        }

        public override void Deactivate() => _timer?.Stop();

        private void RefreshStatus()
        {
            LineSpeedSnapshot s = _service?.Snapshot;
            if (s == null)
            {
                StateKey = "Disconnected"; StateText = "Not available";
                return;
            }
            if (ReferenceEquals(s, _shown)) return;
            _shown = s;
            const string none = "—";
            switch (s.State)
            {
                case LineSpeedState.Disabled: StateKey = "Disabled"; StateText = "Disabled"; break;
                case LineSpeedState.NoLink: StateKey = "Disconnected"; StateText = "Waiting for the PLC connection"; break;
                case LineSpeedState.ReadError: StateKey = "Connecting"; StateText = "Read failing"; break;
                default: StateKey = "Connected"; StateText = "Reading"; break;
            }
            bool ok = s.State == LineSpeedState.Ok;
            RawText = ok ? Fmt(s.RawCurrentLength, "0.###") + (double.IsNaN(s.WheelLength) ? "" : "  (wheel " + Fmt(s.WheelLength, "0.####") + " m)") : none;
            LengthText = ok ? Fmt(s.CurrentLength, "N1") + " m" + (s.SetLength > 0 ? " of " + Fmt(s.SetLength, "N0") + " m" : "") : none;
            LineSpeedEstimate e = s.Estimate;
            SpeedText = !s.HasSpeed ? none
                : e.Stopped ? "Stopped (no change for " + e.SecondsSinceChange.ToString("0", CultureInfo.CurrentCulture) + " s)"
                : Fmt(e.MetresPerMinute, "0.0") + " m/min" + (double.IsNaN(e.Uncertainty) ? "" : " ± " + Fmt(e.Uncertainty, "0.0"))
                  + (e.LowConfidence ? " (settling)" : "");
            ChangesText = ok ? e.ChangesInWindow + " in window, " + s.Changes + " total, " + s.Restarts + " restarts"
                               + (double.IsNaN(e.Resolution) ? "" : ", step " + Fmt(e.Resolution, "0.####") + " m") : none;
            ReadsText = s.Reads + " ok, " + s.ReadErrors + " failed" + (double.IsNaN(s.LastReadMs) ? "" : ", last " + s.LastReadMs.ToString("0", CultureInfo.CurrentCulture) + " ms");
            LastErrorText = s.State == LineSpeedState.Ok ? null : s.LastError;
        }

        private static string Fmt(double v, string format)
            => double.IsNaN(v) || double.IsInfinity(v) ? "—" : v.ToString(format, CultureInfo.CurrentCulture);

        // ------------------------------------------------------------ load / save

        public override void Load()
        {
            LineSpeedOptions o = _config.LineSpeed;
            _enabled.Load(o.Enabled ? bool.TrueString : bool.FalseString);
            _current.Load(o.CurrentLengthRegister.ToString(CultureInfo.InvariantCulture));
            _set.Load(o.SetLengthRegister.ToString(CultureInfo.InvariantCulture));
            _wheel.Load(o.WheelLengthRegister.ToString(CultureInfo.InvariantCulture));
            _highWordFirst.Load(o.HighWordFirst ? bool.TrueString : bool.FalseString);
            _floatValues.Load(o.FloatValues ? bool.TrueString : bool.FalseString);
            _scale.Load(o.MetresPerCount.ToString("0.######", CultureInfo.CurrentCulture));
            _interval.Load(Math.Round(o.ReadInterval.TotalMilliseconds).ToString("0", CultureInfo.InvariantCulture));
            _window.Load(o.SpeedWindow.TotalSeconds.ToString("0.###", CultureInfo.CurrentCulture));
            _warn.Load(o.SpacingWarningMm.ToString("0.###", CultureInfo.CurrentCulture));
            _stop.Load(o.StopTimeout.TotalSeconds.ToString("0.###", CultureInfo.CurrentCulture));
            _maxSpeed.Load(o.MaxLineSpeed.ToString("0.###", CultureInfo.CurrentCulture));
            SectionError = null;
        }

        public override ConfigSaveResult Save()
        {
            LineSpeedOptions o;
            try
            {
                o = _config.LineSpeed;
                o.Enabled = _enabled.IsOn;
                o.CurrentLengthRegister = int.Parse(_current.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                o.SetLengthRegister = int.Parse(_set.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                o.WheelLengthRegister = int.Parse(_wheel.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                o.HighWordFirst = _highWordFirst.IsOn;
                o.FloatValues = _floatValues.IsOn;
                o.MetresPerCount = Num(_scale);
                o.ReadInterval = TimeSpan.FromMilliseconds(int.Parse(_interval.Text.Trim(), CultureInfo.InvariantCulture));
                o.SpeedWindow = TimeSpan.FromMilliseconds(Math.Round(Num(_window) * 1000));
                o.SpacingWarningMm = Num(_warn);
                o.StopTimeout = TimeSpan.FromMilliseconds(Math.Round(Num(_stop) * 1000));
                o.MaxLineSpeed = Num(_maxSpeed);
                o.Validate();
            }
            catch (Exception ex)
            {
                SectionError = ex.Message;
                return ConfigSaveResult.Fail(ex.Message);
            }
            ConfigSaveResult r = _config.SaveLineSpeed(o);
            if (!r.Success) { SectionError = r.Error; return r; }
            Load();
            return r;
        }

        private static double Num(ConfigFieldViewModel f)
        {
            if (!ConfigValidators.TryNumber(f.Text, out double v)) throw new ArgumentException(f.Label + ": not a number.");
            return v;
        }

        // ------------------------------------------------------------ helpers

        private static ConfigFieldViewModel Register(string key, string label, string help, bool allowOff)
        {
            long min = allowOff ? -1 : 0;
            return new ConfigFieldViewModel(key, label, null, help, text =>
            {
                string t = (text ?? string.Empty).Trim();
                if (t.Length == 0) return "Enter a value";
                if (!long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) return "Whole numbers only";
                if (v < min || v > 65534) return allowOff ? "Must be -1 (off) or 0 to 65534" : "Must be 0 to 65534";
                return null;
            })
            { Hint = () => (allowOff ? "-1 (off) or 0" : "0") + " to 65534" };
        }

        private static ConfigFieldViewModel Whole(string key, string label, string unit, string help, long min, long max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.WholeNumber(min, max))
            { Hint = () => min.ToString(CultureInfo.InvariantCulture) + " to " + max.ToString(CultureInfo.InvariantCulture) };

        private static ConfigFieldViewModel Number(string key, string label, string unit, string help, double min, double max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.Number(min, max))
            { Hint = () => min.ToString(CultureInfo.CurrentCulture) + " to " + max.ToString(CultureInfo.CurrentCulture) };
    }
}
