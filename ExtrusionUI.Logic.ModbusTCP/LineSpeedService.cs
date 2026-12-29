using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using ExtrusionUI.Infrastructure.LineSpeed;
using ExtrusionUI.Logic.Configuration;
using Jamplast.MachineLink;

namespace ExtrusionUI.Logic.ModbusTCP
{
    public enum LineSpeedState
    {
        /// <summary>Turned off in the configuration.</summary>
        Disabled,
        /// <summary>The machine link is not connected (or disabled).</summary>
        NoLink,
        /// <summary>Connected; reads are failing.</summary>
        ReadError,
        /// <summary>Reading the length counter.</summary>
        Ok,
    }

    /// <summary>One immutable reading, published after every read (a few per second).</summary>
    public sealed class LineSpeedSnapshot
    {
        public static readonly LineSpeedSnapshot Initial = new LineSpeedSnapshot { State = LineSpeedState.NoLink };

        public LineSpeedState State { get; init; }

        /// <summary>Metres (counter × MetresPerCount). NaN when not read.</summary>
        public double CurrentLength { get; init; } = double.NaN;
        public double SetLength { get; init; } = double.NaN;
        public double WheelLength { get; init; } = double.NaN;

        /// <summary>CurrentLength as read, before scaling (for on-site verification).</summary>
        public double RawCurrentLength { get; init; } = double.NaN;

        public LineSpeedEstimate Estimate { get; init; }

        public long Reads { get; init; }
        public long ReadErrors { get; init; }
        public string LastError { get; init; }

        /// <summary>Round trip of the last read, ms.</summary>
        public double LastReadMs { get; init; } = double.NaN;

        /// <summary>Length changes seen since the service started / window restarts (resets, jumps, gaps).</summary>
        public long Changes { get; init; }
        public long Restarts { get; init; }

        /// <summary>Speed is meaningful (reading, and the estimator has a value or knows the line is stopped).</summary>
        public bool HasSpeed => State == LineSpeedState.Ok && (Estimate.HasSpeed || Estimate.Stopped);
    }

    public interface ILineSpeedService
    {
        /// <summary>Starts the background reader (idempotent).</summary>
        void Start();

        /// <summary>Latest reading; never null. Safe from any thread.</summary>
        LineSpeedSnapshot Snapshot { get; }

        /// <summary>Options in use (a copy).</summary>
        LineSpeedOptions Options { get; }

        /// <summary>Spacing warning limit, mm (no copy; for the display tick).</summary>
        double SpacingWarningMm { get; }
    }

    /// <summary>
    /// Reads the PLC spool length counter over the live machine link (one FC03 request covering CurrentLength,
    /// SetLength and WheelLength) every <see cref="LineSpeedOptions.ReadInterval"/> while the link is Connected, and turns
    /// it into the line speed at the scanner with <see cref="LineSpeedEstimator"/>. Read only: the library has no write API.
    /// Runs on the thread pool (the library performs each read on its own thread); never touches the UI or ingest paths.
    /// A save on the Config screen applies at once.
    /// </summary>
    public sealed class LineSpeedService : ILineSpeedService, IDisposable
    {
        private static readonly double SecondsPerTick = 1.0 / Stopwatch.Frequency;

        private readonly IMachineLink _link;
        private readonly IAppConfigService _config;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private LineSpeedOptions _options;
        private volatile bool _optionsChanged;
        private LineSpeedSnapshot _snapshot = LineSpeedSnapshot.Initial;
        private int _started;

        /// <summary>The container's constructor: the app's live machine link.</summary>
        public LineSpeedService(IModbusTCPService modbus, IAppConfigService config)
            : this(modbus?.Link, config, 0)
        {
        }

        /// <summary>Any link (tests, tools). A factory rather than a second 2-argument constructor so the container is not ambiguous.</summary>
        public static LineSpeedService ForLink(IMachineLink link, IAppConfigService config) => new LineSpeedService(link, config, 0);

        private LineSpeedService(IMachineLink link, IAppConfigService config, int _)
        {
            _link = link;
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _options = config.LineSpeed;
            _config.LineSpeedChanged += (s, e) => { Volatile.Write(ref _options, _config.LineSpeed); _optionsChanged = true; };
        }

        public LineSpeedSnapshot Snapshot => Volatile.Read(ref _snapshot);

        public LineSpeedOptions Options => Volatile.Read(ref _options).Clone();

        public double SpacingWarningMm => Volatile.Read(ref _options).SpacingWarningMm;

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            _ = Task.Run(() => RunAsync(_cts.Token));
        }

        public void Dispose()
        {
            _cts.Cancel();
        }

        private void Publish(LineSpeedSnapshot s) => Volatile.Write(ref _snapshot, s);

        private async Task RunAsync(CancellationToken ct)
        {
            LineSpeedOptions o = Volatile.Read(ref _options);
            LineSpeedEstimator est = NewEstimator(o);
            long reads = 0, errors = 0;
            string lastError = null;
            bool linked = false;
            long next = Stopwatch.GetTimestamp();

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_optionsChanged)
                    {
                        _optionsChanged = false;
                        o = Volatile.Read(ref _options);
                        est = NewEstimator(o);
                        lastError = null;
                    }
                    long interval = (long)(o.ReadInterval.TotalSeconds * Stopwatch.Frequency);

                    if (!o.Enabled)
                    {
                        Publish(new LineSpeedSnapshot { State = LineSpeedState.Disabled });
                        linked = false;
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_link == null || _link.ConnectionState != ConnectionState.Connected)
                    {
                        if (linked) est.Reset();    // a new connection starts a new window (the gap cannot be timed)
                        linked = false;
                        Publish(new LineSpeedSnapshot { State = LineSpeedState.NoLink, Reads = reads, ReadErrors = errors, LastError = lastError });
                        await Task.Delay(o.ReadInterval, ct).ConfigureAwait(false);
                        next = Stopwatch.GetTimestamp();
                        continue;
                    }
                    linked = true;

                    int start = o.BlockStart, count = o.BlockCount;
                    long t0 = Stopwatch.GetTimestamp();
                    ushort[] words = null;
                    try
                    {
                        words = await _link.ReadHoldingRegistersAsync((ushort)start, (ushort)count, null, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        lastError = ex.Message;
                    }
                    long t1 = Stopwatch.GetTimestamp();

                    if (words == null || words.Length < count)
                    {
                        if (words != null) { errors++; lastError = "Short reply (" + words.Length + " of " + count + " registers)."; }
                        // A failed read is a gap: the estimator restarts if it lasts longer than its read-gap limit.
                        bool stillConnected = _link.ConnectionState == ConnectionState.Connected;
                        Publish(new LineSpeedSnapshot
                        {
                            State = stillConnected ? LineSpeedState.ReadError : LineSpeedState.NoLink,
                            Reads = reads, ReadErrors = errors, LastError = lastError,
                        });
                    }
                    else
                    {
                        reads++;
                        double scale = o.MetresPerCount;
                        double raw = PlcWords.Read32(words, o.CurrentLengthRegister - start, o.HighWordFirst, o.FloatValues);
                        double set = o.SetLengthRegister >= 0 ? PlcWords.Read32(words, o.SetLengthRegister - start, o.HighWordFirst, o.FloatValues) * scale : double.NaN;
                        double wheel = o.WheelLengthRegister >= 0 ? PlcWords.Read32(words, o.WheelLengthRegister - start, o.HighWordFirst, o.FloatValues) * scale : double.NaN;
                        double current = raw * scale;
                        // The value was sampled somewhere between request and reply: use the midpoint.
                        double t = (t0 + (t1 - t0) * 0.5) * SecondsPerTick;
                        est.Feed(t, current);
                        // Wheel length as the resolution hint only when plausible (0 or garbage: learn it from the steps).
                        double hint = wheel > 0 && wheel <= 100 ? wheel : double.NaN;
                        LineSpeedEstimate e = est.Evaluate(t1 * SecondsPerTick, hint);
                        Publish(new LineSpeedSnapshot
                        {
                            State = LineSpeedState.Ok,
                            CurrentLength = current, SetLength = set, WheelLength = wheel, RawCurrentLength = raw,
                            Estimate = e, Reads = reads, ReadErrors = errors, LastError = lastError,
                            LastReadMs = (t1 - t0) * SecondsPerTick * 1000.0,
                            Changes = est.Changes, Restarts = est.Restarts,
                        });
                    }

                    // Fixed cadence (not interval + read time); after a stall, resume from now instead of bursting.
                    next += interval;
                    long now = Stopwatch.GetTimestamp();
                    if (next <= now) next = now + interval / 4;
                    await Task.Delay(TimeSpan.FromTicks((long)((next - now) * SecondsPerTick * TimeSpan.TicksPerSecond)), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Never let the loop die; back off a little.
                    errors++;
                    lastError = ex.Message;
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                }
            }
        }

        private static LineSpeedEstimator NewEstimator(LineSpeedOptions o)
            => new LineSpeedEstimator(o.SpeedWindow.TotalSeconds, o.StopTimeout.TotalSeconds, o.MaxLineSpeed,
                                      // A gap of more than 4 reads (or 2 s) between two readings cannot time a change.
                                      Math.Max(2.0, o.ReadInterval.TotalSeconds * 4));
    }
}
