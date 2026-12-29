using System;
using System.Diagnostics;
using System.Threading;
using ExtrusionUI.Logic.Configuration;
using Jamplast.MachineLink;
using Jamplast.MachineLink.Transport;
using Microsoft.Extensions.Logging;

namespace ExtrusionUI.Logic.ModbusTCP
{
    /// <summary>
    /// <see cref="IModbusTCPService"/> on top of the shared Jamplast.MachineLink package. NModbus is an implementation
    /// detail of that package; this app never references it. Keeps the old contract: RunStatusChanged is raised with
    /// the raw register value (boxed ushort) as sender whenever it differs from the last value acted on, including the
    /// first reading. Unlike the original it reconnects with backoff when the PLC is unreachable or drops, without
    /// spinning or flooding the log. Raised on a background thread (as before).
    ///
    /// Connection loss is not a stop: nothing is raised while the PLC is unreachable, so a capture keeps running.
    /// The first reading of every (re)connection is acted on only once a later poll confirms it (a PLC that is
    /// booting, or a gateway, can answer the first request with a placeholder such as 0). After the confirmation
    /// it is compared with the last value acted on before the outage: same value = nothing raised (the spool goes
    /// on); different = raised (e.g. the machine stopped while we were blind, which ends the spool).
    /// Connection changes and run status changes are written to log.txt (reconnect failures rate limited).
    /// </summary>
    public sealed class MachineLinkModbusTCPService : IModbusTCPService, IDisposable
    {
        /// <summary>Repeated reconnect failures are logged at most this often.</summary>
        internal static readonly TimeSpan ReconnectLogInterval = TimeSpan.FromSeconds(60);

        private readonly MachineLink _link;
        private readonly IAppConfigService _config;
        private readonly Action<string> _log;
        private readonly object _gate = new object();
        private readonly Timer _confirmTimer;

        // Guarded by _gate.
        private int _lastRaw = -1;          // last value raised (acted on); kept across reconnects
        private int _generation;            // +1 on every drop from Connected / failed attempt: invalidates a pending confirmation
        private int _pendingGeneration = -1; // generation whose first reading awaits confirmation, -1 = none
        private bool _wasConnected;
        private int _failures;               // consecutive failed attempts since the last good connection
        private long _lastFailureLog;        // Stopwatch timestamp
        private long _downSince;             // Stopwatch timestamp of the drop / first failure, 0 = none
        private ConnectionFailureKind _lastKind;

        /// <summary>
        /// Options come from the layered configuration (shipped appsettings.json &lt; site file &lt; --plc). A save on the
        /// Config screen is applied live through <see cref="MachineLink.UpdateOptions"/> (the link reconnects; no restart).
        /// </summary>
        /// <param name="log">Sink for log.txt lines (connection, run status); null = Trace only.</param>
        public MachineLinkModbusTCPService(IAppConfigService config, Action<string> log = null)
            : this(config ?? throw new ArgumentNullException(nameof(config)), config.MachineLink, null, log)
        {
        }

        /// <summary>Test seam: custom transport (fake PLC), log sink; <paramref name="config"/> may be null.</summary>
        internal MachineLinkModbusTCPService(IAppConfigService config, MachineLinkOptions options, IMachineTransportFactory transportFactory, Action<string> log)
        {
            _config = config;
            _log = log;
            try
            {
                _link = transportFactory == null
                    ? new MachineLink(options, new TraceLogger())
                    : new MachineLink(options, transportFactory, new TraceLogger());
            }
            catch (ArgumentException ex)
            {
                // The config service only hands out validated options; belt and braces so the app always starts.
                Trace.WriteLine("Machine link options invalid (" + ex.Message + "); link disabled.", "MachineLink");
                Log("plc: options invalid (" + ex.Message + "); machine link disabled");
                _link = new MachineLink(new MachineLinkOptions { Enabled = false }, new TraceLogger());
            }
            _confirmTimer = new Timer(ConfirmTimer_Tick, null, Timeout.Infinite, Timeout.Infinite);
            _link.RawStatusChanged += Link_RawStatusChanged;
            _link.ConnectionStateChanged += Link_ConnectionStateChanged;
            if (_config != null) _config.MachineLinkChanged += Config_MachineLinkChanged;
        }

        private volatile string _lastConnectionError;

        public string LastConnectionError => _lastConnectionError;

        private void Config_MachineLinkChanged(object sender, EventArgs e)
        {
            try
            {
                _link.UpdateOptions(_config.MachineLink);
            }
            catch (Exception ex)
            {
                Trace.WriteLine("Machine link: applying saved options failed: " + ex.Message, "MachineLink");
                Log("plc: applying saved options failed: " + ex.Message);
            }
        }

        public event EventHandler RunStatusChanged;

        /// <summary>The underlying link (connection state, edges, other registers).</summary>
        public IMachineLink Link => _link;

        public void Start()
        {
            _ = _link.StartAsync();
        }

        public void Dispose()
        {
            if (_config != null) _config.MachineLinkChanged -= Config_MachineLinkChanged;
            _link.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _confirmTimer.Dispose();
        }

        // ---------------------------------------------------------------- connection

        private void Link_ConnectionStateChanged(object sender, ConnectionStateChangedEventArgs e)
        {
            if (e.State == ConnectionState.Connected) _lastConnectionError = null;
            else if (e.Error != null) _lastConnectionError = e.Error.Message;

            lock (_gate)
            {
                string where = Endpoint();
                if (e.State == ConnectionState.Connected)
                {
                    string down = _downSince != 0 ? ", unavailable " + Stopwatch.GetElapsedTime(_downSince).TotalSeconds.ToString("0.0") + " s" : "";
                    Log("plc " + where + ": connected" + (_failures > 0 ? " after " + _failures + " failed attempt(s)" : "") + down);
                    _wasConnected = true;
                    _failures = 0;
                    _downSince = 0;
                    return;
                }
                if (e.State != ConnectionState.Disconnected) return;   // Connecting: not interesting

                // Any drop or failed attempt: a first reading still waiting for confirmation is void.
                _generation++;
                _pendingGeneration = -1;
                if (e.Error == null)
                {
                    if (e.Previous == ConnectionState.Connected) Log("plc " + where + ": disconnected (link stopped or reconfigured)");
                    _wasConnected = false;
                    return;
                }

                _failures++;
                if (_downSince == 0) _downSince = Stopwatch.GetTimestamp();
                string reason = e.FailureKind + ", " + e.FailureKind.Describe() + " (" + e.Error.GetType().Name + ": " + e.Error.Message + ")";
                if (e.Previous == ConnectionState.Connected || (_wasConnected && _failures == 1))
                {
                    Log("plc " + where + ": disconnected: " + reason + "; capture state unchanged, reconnecting");
                    _lastFailureLog = Stopwatch.GetTimestamp();
                }
                else if (_failures == 1)
                {
                    Log("plc " + where + ": unavailable: " + reason + "; retrying, repeated failures logged every " + ReconnectLogInterval.TotalSeconds.ToString("0") + " s");
                    _lastFailureLog = Stopwatch.GetTimestamp();
                }
                else if (e.FailureKind != _lastKind || Stopwatch.GetElapsedTime(_lastFailureLog) >= ReconnectLogInterval)
                {
                    Log("plc " + where + ": still unavailable after " + _failures + " attempts (" + Stopwatch.GetElapsedTime(_downSince).TotalSeconds.ToString("0") + " s): " + reason);
                    _lastFailureLog = Stopwatch.GetTimestamp();
                }
                _lastKind = e.FailureKind;
                _wasConnected = false;
            }
        }

        // ---------------------------------------------------------------- run status

        private void Link_RawStatusChanged(object sender, RawStatusChangedEventArgs e)
        {
            lock (_gate)
            {
                if (e.IsInitial)
                {
                    // First reading of this connection: wait for a later poll before acting on it.
                    _pendingGeneration = _generation;
                    Log("plc: status " + Describe(e.Raw) + " on connect"
                        + (_lastRaw < 0 ? "" : e.Raw == _lastRaw ? ", same as before the outage" : ", was " + Describe((ushort)_lastRaw) + " before the outage")
                        + "; confirming");
                    _confirmTimer.Change(ConfirmDelayMs(), Timeout.Infinite);
                    return;
                }

                // A changed reading on an established connection: real, act now (it also supersedes a pending first reading).
                _pendingGeneration = -1;
                Apply(e.Raw, "");
            }
        }

        private void ConfirmTimer_Tick(object state)
        {
            try
            {
                lock (_gate)
                {
                    if (_pendingGeneration < 0 || _pendingGeneration != _generation) return;
                    _pendingGeneration = -1;
                    ushort? raw = _link.LastRawStatus;
                    if (_link.ConnectionState != ConnectionState.Connected || raw == null) return;
                    Apply(raw.Value, " (confirmed after connect)");
                }
            }
            catch (Exception ex)
            {
                Log("plc: run status confirmation failed: " + ex.Message);
            }
        }

        /// <summary>Under _gate. Raises when the value differs from the last one acted on (raised under the lock: keeps order).</summary>
        private void Apply(ushort raw, string note)
        {
            if (raw == _lastRaw)
            {
                if (note.Length > 0) Log("plc: status " + Describe(raw) + note + ", unchanged: capture state kept");
                return;
            }
            int previous = _lastRaw;
            _lastRaw = raw;
            Log("plc: run status " + Describe(raw) + (previous >= 0 ? ", was " + Describe((ushort)previous) : "") + note);
            try { RunStatusChanged?.Invoke(raw, EventArgs.Empty); }
            catch (Exception ex) { Log("plc: RunStatusChanged handler threw: " + ex.Message); }
        }

        /// <summary>Long enough for at least two more polls; 300 ms .. 5 s.</summary>
        private int ConfirmDelayMs()
        {
            double ms = _link.CurrentOptions.PollInterval.TotalMilliseconds * 3;
            return (int)Math.Min(5000, Math.Max(300, ms));
        }

        internal static string Describe(ushort raw) => raw + " (" + (RunStatus.IsRunning(raw) ? "running" : "stopped") + ")";

        private string Endpoint()
        {
            MachineLinkOptions o = _link.CurrentOptions;
            return o.Host + ":" + o.Port;
        }

        private void Log(string message)
        {
            Trace.WriteLine(message, "MachineLink");
            if (_log == null) return;
            try { _log(message); } catch { }
        }

        /// <summary>Information and above to Trace (the library rate-limits its own reconnect messages).</summary>
        private sealed class TraceLogger : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (!IsEnabled(logLevel)) return;
                Trace.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{logLevel}] {formatter(state, exception)}", "MachineLink");
            }
        }
    }
}
