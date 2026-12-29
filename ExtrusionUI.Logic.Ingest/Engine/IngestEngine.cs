using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Engine
{
    /// <summary>
    /// Transport -> splitter -> parser -> SPSC ring -> consumer, on three dedicated threads:
    /// <list type="bullet">
    /// <item>reader: owns the source and the splitter; parses in place and pushes samples into the
    /// ring. Never blocks on downstream work: a full ring drops (and counts) samples.</item>
    /// <item>consumer: drains the ring in batches into <see cref="IIngestConsumer"/>.</item>
    /// <item>writer: sends queued command frames, so a slow/blocked write never stalls reading.</item>
    /// </list>
    /// One engine instance runs once: Start, then Stop/Dispose. Create a new engine to restart.
    /// </summary>
    public sealed class IngestEngine : IDisposable
    {
        private readonly IByteSource _source;
        private readonly IIngestConsumer _consumer;
        private readonly IngestOptions _opt;
        private readonly FrameSplitter _splitter;
        private readonly SpscRing<DiameterSample> _ring;
        private readonly RateLimitedLog _log;

        private readonly ConcurrentQueue<DeviceCommand> _commandQueue = new();
        private int _pendingCommands;

        // Slim events: no kernel handle unless someone actually blocks, and safe to leave undisposed
        // if a thread failed to exit within the Stop timeout (disposing under it would throw there).
        private readonly ManualResetEventSlim _dataSignal = new(false);
        private readonly ManualResetEventSlim _stopEvent = new(false);
        private readonly ManualResetEventSlim _sendSignal = new(false);

        private readonly object _sendLock = new();
        private readonly Queue<byte[]> _sendQueue = new();

        private Thread? _readerThread;
        private Thread? _consumerThread;
        private Thread? _writerThread;

        private int _started;
        private int _stopRequested;
        private volatile bool _stopping;
        private volatile bool _consumerStop;
        private volatile bool _connected;

        // ---- stats published by the reader thread (single writer -> Volatile.Write, no Interlocked) ----
        private long _bytesRead, _reads, _framesParsed, _diameterSamples, _commands;
        private long _checksumErrors, _malformedFrames, _droppedSamples;
        private int _splitterPending;
        // ---- stats written from several threads -> Interlocked ----
        private long _consumerExceptions, _reconnects, _writeErrors, _readerExceptions, _droppedCommands, _droppedSends;

        public IngestEngine(IByteSource source, IIngestConsumer consumer, IngestOptions? options = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
            _opt = options ?? new IngestOptions();
            if (_opt.ConsumerBatchSize < 1) throw new ArgumentOutOfRangeException(nameof(options), "ConsumerBatchSize must be >= 1");
            _splitter = new FrameSplitter(_opt.SplitterCapacity, _opt.MaxLineBytes);
            _ring = new SpscRing<DiameterSample>(_opt.RingCapacity);
            _log = new RateLimitedLog(_opt.Log, _opt.Name, TimeSpan.FromSeconds(1));
        }

        public IByteSource Source => _source;

        /// <summary>Raised on the reader thread (true after open, false after loss/stop). Keep handlers cheap.</summary>
        public event Action<bool>? ConnectionChanged;

        public bool IsConnected => _connected;

        /// <summary>Unexpected (non-I/O) exceptions caught in the reader loop. Not part of IngestStats.</summary>
        public long ReaderExceptions => Interlocked.Read(ref _readerExceptions);
        /// <summary>Non-diameter frames dropped because the consumer let MaxPendingCommands pile up.</summary>
        public long DroppedCommands => Interlocked.Read(ref _droppedCommands);
        /// <summary>Queued outgoing frames dropped (oldest first) because more than MaxPendingSends were waiting.</summary>
        public long DroppedSends => Interlocked.Read(ref _droppedSends);

        public void Start()
        {
            if (Volatile.Read(ref _stopRequested) != 0) throw new ObjectDisposedException(nameof(IngestEngine), "Engine was stopped; create a new one.");
            if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Engine already started.");

            _consumerThread = new Thread(ConsumerLoop) { IsBackground = true, Name = _opt.Name + "-consumer" };
            _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = _opt.Name + "-writer" };
            _readerThread = new Thread(ReaderLoop) { IsBackground = true, Name = _opt.Name + "-reader", Priority = _opt.ReaderPriority };
            _consumerThread.Start();
            _writerThread.Start();
            _readerThread.Start();
        }

        /// <summary>
        /// Stops all threads (each join bounded by StopJoinTimeoutMs) and closes the source. Idempotent.
        /// Safe to call from a ConnectionChanged or consumer callback (that thread is not joined).
        /// Samples already in the ring are delivered to the consumer before it exits.
        /// </summary>
        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;
            _stopping = true;
            _stopEvent.Set();
            _sendSignal.Set();

            // Closing the source is what unblocks a reader parked inside Read().
            SafeClose();
            Join(_readerThread);

            // Only after the reader is gone: the consumer's final drain then sees everything.
            _consumerStop = true;
            _dataSignal.Set();
            Join(_consumerThread);
            Join(_writerThread);

            // Again, in case the reader re-opened the source between our first Close and its exit.
            SafeClose();
            _connected = false;
        }

        public void Dispose() => Stop();

        /// <summary>
        /// Queues a complete, pre-built frame (see FrameEncoder.Build) for the writer thread. Frames
        /// queued while disconnected are sent after reconnect; beyond MaxPendingSends the oldest is
        /// dropped. Returns false once the engine is stopped.
        /// </summary>
        public bool Send(byte[] frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (_stopping) return false;
            lock (_sendLock)
            {
                while (_sendQueue.Count >= Math.Max(1, _opt.MaxPendingSends))
                {
                    _sendQueue.Dequeue();
                    Interlocked.Increment(ref _droppedSends);
                }
                _sendQueue.Enqueue(frame);
            }
            _sendSignal.Set();
            return true;
        }

        public IngestStats GetStats() => new IngestStats
        {
            BytesRead = Volatile.Read(ref _bytesRead),
            Reads = Volatile.Read(ref _reads),
            FramesParsed = Volatile.Read(ref _framesParsed),
            DiameterSamples = Volatile.Read(ref _diameterSamples),
            Commands = Volatile.Read(ref _commands),
            ChecksumErrors = Volatile.Read(ref _checksumErrors),
            MalformedFrames = Volatile.Read(ref _malformedFrames),
            DroppedSamples = Volatile.Read(ref _droppedSamples),
            ConsumerExceptions = Interlocked.Read(ref _consumerExceptions),
            Reconnects = Interlocked.Read(ref _reconnects),
            WriteErrors = Interlocked.Read(ref _writeErrors),
            SplitterPendingBytesNow = Volatile.Read(ref _splitterPending),
            RingDepthNow = _ring.Count,
            RingCapacity = _ring.Capacity,
            Connected = _connected,
        };

        // =====================================================================================
        //  Reader thread
        // =====================================================================================

        private void ReaderLoop()
        {
            // The sink lives for the whole thread and accumulates totals in plain fields (no
            // Interlocked per frame); they are published to the stats fields once per read.
            var sink = new Sink(this);
            long bytes = 0, reads = 0, lastDroppedLogged = 0;
            int delay = Math.Max(1, _opt.ReconnectInitialDelayMs);
            bool everConnected = false;

            while (!_stopping)
            {
                try
                {
                    if (!_connected)
                    {
                        if (!TryOpen())
                        {
                            Backoff(ref delay);
                            continue;
                        }
                        if (_stopping) break;
                        if (everConnected) Interlocked.Increment(ref _reconnects);
                        everConnected = true;
                        _splitter.Reset();
                        SetConnected(true);
                        continue;
                    }

                    int free = _splitter.FreeBytes;
                    if (free <= 0)
                    {
                        // Cannot happen with a correct splitter (it discards lines > MaxLineBytes),
                        // but a zero-length Read would look like a disconnect, so resync instead.
                        _splitter.Reset();
                        _log.TryWrite(LogCategory.Reader, "splitter full; buffer reset");
                        free = _splitter.FreeBytes;
                    }

                    int n;
                    try
                    {
                        n = _source.Read(_splitter.Buffer, _splitter.WriteOffset, free);
                    }
                    catch (Exception e) when (IsDisconnectException(e))
                    {
                        if (!_stopping) _log.TryWrite(LogCategory.Connection, $"{_source.Name}: read failed: {e.GetType().Name}: {e.Message}");
                        n = 0;
                    }
                    // Timestamp immediately after the read returns: this is the arrival time of every
                    // frame completed by these bytes.
                    long qpc = Stopwatch.GetTimestamp();

                    if (n <= 0)
                    {
                        if (_stopping) break;
                        Disconnect();
                        Backoff(ref delay);
                        continue;
                    }

                    // Data is flowing, so the link is healthy: the next outage starts with a short backoff.
                    delay = Math.Max(1, _opt.ReconnectInitialDelayMs);
                    bytes += n;
                    reads++;

                    try
                    {
                        _splitter.Commit(n, qpc, ref sink);
                    }
                    finally
                    {
                        Publish(ref sink, bytes, reads);
                    }

                    if (sink.Dropped != lastDroppedLogged && _log.ShouldLog(LogCategory.RingFull))
                    {
                        _log.Write(LogCategory.RingFull, $"ring full (consumer too slow): {sink.Dropped - lastDroppedLogged} samples dropped, {sink.Dropped} total");
                        lastDroppedLogged = sink.Dropped;
                    }

                    // One wake-up per read, not per sample. Skipping Set when already set avoids the
                    // interlocked op entirely while the consumer is busy.
                    if (!_dataSignal.IsSet) _dataSignal.Set();
                }
                catch (Exception e)
                {
                    // Bug in a sink/splitter/source or a handler: keep the reader alive, resync framing.
                    Interlocked.Increment(ref _readerExceptions);
                    _log.TryWrite(LogCategory.Reader, $"reader exception (resync): {e.GetType().Name}: {e.Message}");
                    try { _splitter.Reset(); } catch { }
                    Volatile.Write(ref _splitterPending, 0);
                    // Brief pause so a persistently throwing source cannot spin a core at 100%.
                    _stopEvent.Wait(1);
                }
            }

            SafeClose();
            if (_connected) SetConnected(false);
            if (!_dataSignal.IsSet) _dataSignal.Set();
        }

        private static bool IsDisconnectException(Exception e) =>
            e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException ||
            e is ObjectDisposedException || e is OperationCanceledException;

        private bool TryOpen()
        {
            try
            {
                _source.Open();
                return true;
            }
            catch (Exception e)
            {
                if (!_stopping) _log.TryWrite(LogCategory.Connection, $"{_source.Name}: open failed: {e.GetType().Name}: {e.Message}");
                SafeClose();
                return false;
            }
        }

        private void Disconnect()
        {
            SafeClose();
            _splitter.Reset();
            Volatile.Write(ref _splitterPending, 0);
            SetConnected(false);
        }

        private void Backoff(ref int delay)
        {
            // Waiting on the stop event (not Thread.Sleep) keeps Stop() prompt during backoff.
            _stopEvent.Wait(delay);
            delay = (int)Math.Min((long)delay * 2, Math.Max(delay, _opt.ReconnectMaxDelayMs));
        }

        private void SafeClose()
        {
            try { _source.Close(); }
            catch (Exception e) { _log.TryWrite(LogCategory.Connection, $"{_source.Name}: close failed: {e.GetType().Name}: {e.Message}"); }
        }

        private void SetConnected(bool connected)
        {
            _connected = connected;
            _log.TryWrite(LogCategory.Connection, $"{_source.Name}: {(connected ? "connected" : "disconnected")}");
            if (connected) _sendSignal.Set(); // flush frames queued while we were down
            try { ConnectionChanged?.Invoke(connected); }
            catch (Exception e) { _log.TryWrite(LogCategory.Reader, $"ConnectionChanged handler threw: {e.GetType().Name}: {e.Message}"); }
        }

        private void Publish(ref Sink s, long bytes, long reads)
        {
            // Single writer: plain-volatile stores are enough for readers using Volatile.Read, and
            // a 64-bit store is atomic on x64 (the only platform this app ships on).
            Volatile.Write(ref _bytesRead, bytes);
            Volatile.Write(ref _reads, reads);
            Volatile.Write(ref _framesParsed, s.Frames);
            Volatile.Write(ref _diameterSamples, s.Diameter);
            Volatile.Write(ref _commands, s.Commands);
            Volatile.Write(ref _checksumErrors, s.Checksum);
            Volatile.Write(ref _malformedFrames, s.Malformed);
            Volatile.Write(ref _droppedSamples, s.Dropped);
            Volatile.Write(ref _splitterPending, _splitter.PendingBytes);
        }

        // Kept out of line: commands are rare, and inlining the string building into the sink would
        // bloat the hot OnDiameter path that the JIT inlines into the splitter loop.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnqueueCommand(ReadOnlySpan<byte> id, ReadOnlySpan<byte> cmd, ReadOnlySpan<byte> value, long qpc)
        {
            if (Volatile.Read(ref _pendingCommands) >= _opt.MaxPendingCommands)
            {
                Interlocked.Increment(ref _droppedCommands);
                _log.TryWrite(LogCategory.CommandQueueFull, "command queue full (consumer too slow); command dropped");
                return;
            }
            _commandQueue.Enqueue(new DeviceCommand(
                Encoding.ASCII.GetString(id), Encoding.ASCII.GetString(cmd), Encoding.ASCII.GetString(value), qpc));
            Interlocked.Increment(ref _pendingCommands);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LogBadLine(LogCategory c, string what, long total, ReadOnlySpan<byte> line)
        {
            // Check first so a garbage flood costs a timestamp compare, not a string allocation.
            if (!_log.ShouldLog(c)) return;
            _log.Write(c, $"{what} (#{total}): \"{Printable(line)}\"");
        }

        internal static string Printable(ReadOnlySpan<byte> line, int max = 96)
        {
            var sb = new StringBuilder(Math.Min(line.Length, max) + 8);
            int n = Math.Min(line.Length, max);
            for (int i = 0; i < n; i++)
            {
                byte b = line[i];
                if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                else if (b == (byte)'\r') sb.Append("\\r");
                else sb.Append("\\x").Append(b.ToString("X2"));
            }
            if (line.Length > max) sb.Append("...(").Append(line.Length).Append(" B)");
            return sb.ToString();
        }

        /// <summary>
        /// Frame sink handed to the splitter by ref as a struct type argument, so the JIT
        /// specialises Commit/Parse for it and inlines OnDiameter (no interface dispatch per frame).
        /// Counters are plain fields: only the reader thread touches them.
        /// </summary>
        private struct Sink : IFrameSink
        {
            private readonly IngestEngine _e;
            private readonly SpscRing<DiameterSample> _ring;
            public long Frames, Diameter, Commands, Checksum, Malformed, Dropped;

            public Sink(IngestEngine e)
            {
                _e = e;
                _ring = e._ring;
                Frames = Diameter = Commands = Checksum = Malformed = Dropped = 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void OnDiameter(byte axis, int raw, long arrivalQpc)
            {
                Frames++;
                Diameter++;
                // Never block the reader: if the consumer has fallen a full ring behind, drop the
                // newest sample and count it (the ring holds ~2 min at 8 kHz with the default size).
                if (!_ring.TryWrite(new DiameterSample(arrivalQpc, raw, axis))) Dropped++;
            }

            public void OnCommand(ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> command, ReadOnlySpan<byte> value, long arrivalQpc)
            {
                Frames++;
                Commands++;
                _e.EnqueueCommand(deviceId, command, value, arrivalQpc);
            }

            public void OnChecksumError(ReadOnlySpan<byte> line)
            {
                Checksum++;
                _e.LogBadLine(LogCategory.Checksum, "checksum error", Checksum, line);
            }

            public void OnMalformed(ReadOnlySpan<byte> line)
            {
                Malformed++;
                _e.LogBadLine(LogCategory.Malformed, "malformed frame", Malformed, line);
            }
        }

        // =====================================================================================
        //  Consumer thread
        // =====================================================================================

        private void ConsumerLoop()
        {
            // Preallocated once: the diameter path allocates nothing per batch.
            var batch = new DiameterSample[_opt.ConsumerBatchSize];
            while (true)
            {
                // Short timeout so a lost wake-up or Stop() never strands the consumer for long.
                _dataSignal.Wait(50);
                // Reset BEFORE draining: anything the reader publishes after this point sets the
                // event again, so no data can be left behind without a pending wake-up.
                _dataSignal.Reset();
                // Read the stop flag before the drain: Stop sets it only after the reader has
                // exited, so this drain is guaranteed to see the reader's last samples.
                bool stop = _consumerStop;
                Drain(batch);
                if (stop) break;
            }
        }

        private void Drain(DiameterSample[] batch)
        {
            int n;
            while ((n = _ring.ReadBatch(batch)) > 0)
            {
                try { _consumer.OnDiameterBatch(new ReadOnlySpan<DiameterSample>(batch, 0, n)); }
                catch (Exception e) { ConsumerFault(e, "OnDiameterBatch"); }
                // Interleave commands between batches so they are not starved by a continuous stream.
                if (Volatile.Read(ref _pendingCommands) > 0) DrainCommands();
            }
            if (Volatile.Read(ref _pendingCommands) > 0) DrainCommands();
        }

        private void DrainCommands()
        {
            while (_commandQueue.TryDequeue(out DeviceCommand cmd))
            {
                Interlocked.Decrement(ref _pendingCommands);
                try { _consumer.OnCommand(in cmd); }
                catch (Exception e) { ConsumerFault(e, "OnCommand(" + cmd.Command + ")"); }
            }
        }

        private void ConsumerFault(Exception e, string where)
        {
            long n = Interlocked.Increment(ref _consumerExceptions);
            if (_log.ShouldLog(LogCategory.Consumer))
                _log.Write(LogCategory.Consumer, $"consumer {where} threw (#{n}): {e.GetType().Name}: {e.Message}");
        }

        // =====================================================================================
        //  Writer thread
        // =====================================================================================

        private void WriterLoop()
        {
            while (!_stopping)
            {
                _sendSignal.Wait(100);
                _sendSignal.Reset();
                // Frames stay queued (bounded by Send) while disconnected; SetConnected(true) wakes us.
                while (!_stopping && _connected)
                {
                    byte[] frame;
                    lock (_sendLock)
                    {
                        if (_sendQueue.Count == 0) break;
                        frame = _sendQueue.Dequeue();
                    }
                    try
                    {
                        _source.Write(frame, 0, frame.Length);
                    }
                    catch (Exception e)
                    {
                        // Drop this frame, no retry: a stuck port would otherwise turn every
                        // queued command into a retry storm. The reader detects real disconnects.
                        long n = Interlocked.Increment(ref _writeErrors);
                        if (_log.ShouldLog(LogCategory.Writer))
                            _log.Write(LogCategory.Writer, $"{_source.Name}: write failed (#{n}), frame dropped: {e.GetType().Name}: {e.Message}");
                    }
                }
            }
        }

        private void Join(Thread? t)
        {
            if (t == null || t == Thread.CurrentThread || !t.IsAlive) return;
            if (!t.Join(_opt.StopJoinTimeoutMs))
                _log.Write(LogCategory.Reader, $"thread {t.Name} did not stop within {_opt.StopJoinTimeoutMs} ms");
        }
    }
}
