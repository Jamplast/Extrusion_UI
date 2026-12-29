using ExtrusionUI.Logic.Configuration;
using ExtrusionUI.Logic.ModbusTCP;
using Jamplast.MachineLink;
using Prism.Commands;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>
    /// "PLC connection" section: the MachineLink options, a live status row and a one-shot connection test.
    /// Live status: the link's events only set a flag (and keep the last error); a 250 ms DispatcherTimer, running only
    /// while the screen is shown, reads the link's properties on the UI thread. Nothing runs on the poll/dispatch path.
    /// </summary>
    public sealed class PlcConnectionSectionViewModel : ConfigSectionViewModel
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(250);

        private readonly IAppConfigService _config;
        private readonly IMachineLink _link;
        private readonly IMachineLinkTester _tester;

        private readonly ConfigToggleFieldViewModel _enabled;
        private readonly ConfigFieldViewModel _host, _port, _unitId, _register, _poll;
        private readonly ConfigFieldViewModel _connectTimeout, _requestTimeout, _reconnectMax, _minRunTime;

        private DispatcherTimer _statusTimer;
        private int _statusDirty;
        private readonly IModbusTCPService _modbus;
        private CancellationTokenSource _testCts;

        private string _connectionState, _connectionText, _lastErrorText, _rawText, _runText, _liveEndpointText, _overrideNote;
        private string _testResult;
        private bool? _testSucceeded;
        private bool _isTesting;

        public PlcConnectionSectionViewModel(IAppConfigService config, IModbusTCPService modbus, IMachineLinkTester tester)
            : base("Plc", "PLC connection",
                   "Modbus TCP link to the machine PLC. The run-status register starts and stops capture. Saving reconnects the link at once; no restart needed.")
        {
            _config = config;
            _modbus = modbus;
            _link = modbus?.Link;
            _tester = tester;

            _enabled = Add(new ConfigToggleFieldViewModel("Enabled", "Machine link enabled",
                "Off: the app never connects to the PLC (capture is started and stopped by hand only)."));
            _host = Add(new ConfigFieldViewModel("Host", "PLC address", null, "IP address (e.g. 192.168.3.5) or host name of the PLC.")
            { BoxWidth = 150, IsAddress = true });
            _host.SetValidator(ConfigValidators.Host(() => _enabled.IsOn));
            _port = Add(Whole("Port", "Port", null, "Modbus TCP port (normally 502).", 1, 65535));
            _unitId = Add(Whole("UnitId", "Unit ID", null, "Modbus unit (slave) id of the PLC.", 0, 255));
            _register = Add(Whole("RunStatusRegister", "Run-status register", null,
                "Zero-based holding register address (function 03). 10 here is 40011 in 1-based PLC notation.", 0, 65535));
            _poll = Add(Whole("PollInterval", "Poll interval", "ms", "How often the run-status register is read.", 10, 60000));

            _connectTimeout = Add(Whole("ConnectTimeout", "Connect timeout", "ms", "Give up a connection attempt after this long.", 100, 60000), advanced: true);
            _requestTimeout = Add(Whole("RequestTimeout", "Request timeout", "ms", "A read taking longer than this counts as a lost connection.", 100, 60000), advanced: true);
            _reconnectMax = Add(Number("ReconnectDelayMax", "Reconnect max delay", "s", "Longest wait between reconnect attempts while the PLC is unreachable.", 1, 600), advanced: true);
            _minRunTime = Add(Number("MinRunTime", "Minimum run time", "s",
                "A stop after a shorter run is ignored (filters start/stop flicker). 0 = off.", 0, 3600), advanced: true);

            TestConnection = new DelegateCommand(async () => await TestAsync(), () => !IsTesting && _tester != null);
            Load();
        }

        // ------------------------------------------------------------ status / test bindings

        /// <summary>"Connected", "Connecting", "Disconnected" or "Disabled" (drives the status colour).</summary>
        public string ConnectionState { get => _connectionState; private set => SetProperty(ref _connectionState, value); }
        public string ConnectionText { get => _connectionText; private set => SetProperty(ref _connectionText, value); }
        public string LastErrorText { get => _lastErrorText; private set => SetProperty(ref _lastErrorText, value); }
        public string RawText { get => _rawText; private set => SetProperty(ref _rawText, value); }
        public string RunText { get => _runText; private set => SetProperty(ref _runText, value); }
        public string LiveEndpointText { get => _liveEndpointText; private set => SetProperty(ref _liveEndpointText, value); }

        /// <summary>Shown when the command line overrides the saved values this session; null otherwise.</summary>
        public string OverrideNote { get => _overrideNote; private set => SetProperty(ref _overrideNote, value); }

        public DelegateCommand TestConnection { get; }
        public string TestResult { get => _testResult; private set => SetProperty(ref _testResult, value); }
        public bool? TestSucceeded { get => _testSucceeded; private set => SetProperty(ref _testSucceeded, value); }

        public bool IsTesting
        {
            get => _isTesting;
            private set
            {
                if (SetProperty(ref _isTesting, value))
                {
                    RaisePropertyChanged(nameof(TestButtonText));
                    TestConnection.RaiseCanExecuteChanged();
                }
            }
        }

        public string TestButtonText => IsTesting ? "Testing…" : "Test connection";

        public override string SavedMessage => _config.MachineLinkOverride == null
            ? "Saved. The PLC link is reconnecting with the new settings."
            : "Saved to the site file. The command line (" + _config.MachineLinkOverride + ") still overrides it until the app is restarted without it.";

        // ------------------------------------------------------------ load / save

        public override void Load()
        {
            MachineLinkOptions o = _config.SavedMachineLink;
            _enabled.Load(o.Enabled ? bool.TrueString : bool.FalseString);
            _host.Load(o.Host);
            _port.Load(o.Port.ToString(CultureInfo.InvariantCulture));
            _unitId.Load(o.UnitId.ToString(CultureInfo.InvariantCulture));
            _register.Load(o.RunStatusRegister.ToString(CultureInfo.InvariantCulture));
            _poll.Load(Ms(o.PollInterval));
            _connectTimeout.Load(Ms(o.ConnectTimeout));
            _requestTimeout.Load(Ms(o.RequestTimeout));
            _reconnectMax.Load(Seconds(o.ReconnectDelayMax));
            _minRunTime.Load(Seconds(o.MinRunTime));
            SectionError = null;

            OverrideNote = _config.MachineLinkOverride == null ? null
                : "Command line " + _config.MachineLinkOverride + " is overriding the saved value for this session. Saved values take effect when the app is started without it.";
            UpdateLiveEndpoint();
        }

        public override ConfigSaveResult Save()
        {
            MachineLinkOptions o = BuildOptions(out string error);
            if (o == null)
            {
                SectionError = error;
                return ConfigSaveResult.Fail(error);
            }
            ConfigSaveResult result = _config.SaveMachineLink(o);
            if (!result.Success)
            {
                SectionError = result.Error;
                return result;
            }
            Load();
            MarkStatusDirty();
            return result;
        }

        /// <summary>Saved options with the fields applied (unshown options such as KeepAliveTime keep their saved value).</summary>
        private MachineLinkOptions BuildOptions(out string error)
        {
            error = null;
            if (HasFieldErrors())
            {
                error = "Fix the highlighted fields first.";
                return null;
            }
            try
            {
                MachineLinkOptions o = _config.SavedMachineLink;
                o.Enabled = _enabled.IsOn;
                o.Host = _host.Text.Trim();
                o.Port = int.Parse(_port.Text.Trim(), CultureInfo.InvariantCulture);
                o.UnitId = byte.Parse(_unitId.Text.Trim(), CultureInfo.InvariantCulture);
                o.RunStatusRegister = ushort.Parse(_register.Text.Trim(), CultureInfo.InvariantCulture);
                o.PollInterval = TimeSpan.FromMilliseconds(int.Parse(_poll.Text.Trim(), CultureInfo.InvariantCulture));
                o.ConnectTimeout = TimeSpan.FromMilliseconds(int.Parse(_connectTimeout.Text.Trim(), CultureInfo.InvariantCulture));
                o.RequestTimeout = TimeSpan.FromMilliseconds(int.Parse(_requestTimeout.Text.Trim(), CultureInfo.InvariantCulture));
                ConfigValidators.TryNumber(_reconnectMax.Text, out double reconnectMax);
                o.ReconnectDelayMax = TimeSpan.FromMilliseconds(Math.Round(reconnectMax * 1000));
                ConfigValidators.TryNumber(_minRunTime.Text, out double minRun);
                o.MinRunTime = TimeSpan.FromMilliseconds(Math.Round(minRun * 1000));
                if (o.ReconnectDelayInitial > o.ReconnectDelayMax) o.ReconnectDelayInitial = o.ReconnectDelayMax;
                o.Validate();
                return o;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private bool HasFieldErrors()
        {
            foreach (ConfigFieldViewModel f in Fields) if (f.HasErrors) return true;
            foreach (ConfigFieldViewModel f in AdvancedFields) if (f.HasErrors) return true;
            return false;
        }

        protected override void OnFieldChanged(ConfigFieldViewModel field)
        {
            if (ReferenceEquals(field, _enabled)) _host.Revalidate();   // host is optional while disabled
            base.OnFieldChanged(field);
        }

        // ------------------------------------------------------------ test connection

        private async Task TestAsync()
        {
            MachineLinkOptions o = BuildOptions(out string error);
            if (o == null)
            {
                TestSucceeded = false;
                TestResult = error;
                return;
            }
            if (string.IsNullOrWhiteSpace(o.Host))
            {
                TestSucceeded = false;
                TestResult = "Enter the PLC address first.";
                return;
            }

            _testCts?.Cancel();
            var cts = new CancellationTokenSource();
            _testCts = cts;
            IsTesting = true;
            TestSucceeded = null;
            TestResult = "Connecting to " + o.Host + ":" + o.Port + "…";
            try
            {
                // Awaited on the UI thread's context; the tester itself never blocks it.
                MachineLinkTestResult r = await _tester.TestAsync(o, TestTimeout, cts.Token);
                if (cts.IsCancellationRequested) return;
                TestSucceeded = r.Success;
                TestResult = r.Success
                    ? $"OK: {o.Host}:{o.Port} answered in {r.Elapsed.TotalMilliseconds:0} ms. Register {o.RunStatusRegister} = {r.Raw} ({(r.IsRunning == true ? "Running" : "Stopped")})."
                    : $"Failed after {r.Elapsed.TotalSeconds:0.0} s: {r.Message}";
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                TestSucceeded = false;
                TestResult = "Failed: " + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_testCts, cts)) _testCts = null;
                IsTesting = false;
            }
        }

        // ------------------------------------------------------------ live status

        public override void Activate()
        {
            if (_link != null)
            {
                _link.ConnectionStateChanged += Link_ConnectionStateChanged;
                _link.RawStatusChanged += Link_StatusChanged;
                _link.RunStateChanged += Link_StatusChanged;
            }
            if (_statusTimer == null)
            {
                _statusTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = StatusInterval };
                _statusTimer.Tick += StatusTimer_Tick;
            }
            _statusTimer.Start();
            RefreshStatus();
        }

        public override void Deactivate()
        {
            if (_link != null)
            {
                _link.ConnectionStateChanged -= Link_ConnectionStateChanged;
                _link.RawStatusChanged -= Link_StatusChanged;
                _link.RunStateChanged -= Link_StatusChanged;
            }
            _statusTimer?.Stop();
            _testCts?.Cancel();
        }

        // Link dispatch thread: flag only (the service keeps the last error).
        private void Link_ConnectionStateChanged(object sender, ConnectionStateChangedEventArgs e) => MarkStatusDirty();

        private void Link_StatusChanged(object sender, EventArgs e) => MarkStatusDirty();

        private void MarkStatusDirty() => Interlocked.Exchange(ref _statusDirty, 1);

        private void StatusTimer_Tick(object sender, EventArgs e)
        {
            // Also refresh about once a second without events (Connecting -> Disconnected cycles while unreachable).
            if (Interlocked.Exchange(ref _statusDirty, 0) == 1 || ++_ticks % 4 == 0) RefreshStatus();
        }
        private int _ticks;

        private void RefreshStatus()
        {
            UpdateLiveEndpoint();
            if (_link == null)
            {
                ConnectionState = "Disconnected";
                ConnectionText = "Not available";
                return;
            }

            MachineLinkOptions live = _config.MachineLink;
            Jamplast.MachineLink.ConnectionState state = _link.ConnectionState;
            if (!live.Enabled)
            {
                ConnectionState = "Disabled";
                ConnectionText = "Disabled";
                LastErrorText = null;
            }
            else
            {
                ConnectionState = state.ToString();
                ConnectionText = state.ToString();
                LastErrorText = state == Jamplast.MachineLink.ConnectionState.Connected ? null : _modbus.LastConnectionError;
            }

            ushort? raw = _link.LastRawStatus;
            RawText = raw.HasValue ? raw.Value.ToString(CultureInfo.InvariantCulture) + " (0x" + raw.Value.ToString("X4") + ")" : "—";
            bool? running = _link.IsRunning;
            RunText = running == null ? "Unknown" : running.Value ? "Running" : "Stopped";
        }

        private void UpdateLiveEndpoint()
        {
            MachineLinkOptions live = _config.MachineLink;
            LiveEndpointText = live.Enabled
                ? live.Host + ":" + live.Port + ", unit " + live.UnitId + ", register " + live.RunStatusRegister
                : "Off";
        }

        // ------------------------------------------------------------ helpers

        private static ConfigFieldViewModel Whole(string key, string label, string unit, string help, long min, long max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.WholeNumber(min, max))
            { Hint = () => min.ToString(CultureInfo.InvariantCulture) + " to " + max.ToString(CultureInfo.InvariantCulture) };

        private static ConfigFieldViewModel Number(string key, string label, string unit, string help, double min, double max)
            => new ConfigFieldViewModel(key, label, unit, help, ConfigValidators.Number(min, max))
            { Hint = () => min.ToString(CultureInfo.CurrentCulture) + " to " + max.ToString(CultureInfo.CurrentCulture) };

        private static string Ms(TimeSpan t) => Math.Round(t.TotalMilliseconds).ToString("0", CultureInfo.InvariantCulture);

        private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.###", CultureInfo.CurrentCulture);
    }
}
