using System;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Simulation;

namespace ExtrusionUI.Logic.Ingest.Transport
{
    /// <summary>
    /// Simulated device in this process: a generator thread pumps paced d1/d2 frames into a byte
    /// ring that Read() drains; frames written to the source are answered by a SimDeviceResponder
    /// whose replies are injected into the same read stream. Open() starts the generator; Close()
    /// stops it; Open() again restarts it (live rate, continuous sample numbering).
    /// </summary>
    public sealed class InProcByteSource : IByteSource
    {
        private readonly object _gate = new();
        private readonly object _writeLock = new();
        private readonly int _batchMicros;
        private readonly int _maxReadChunk;
        private volatile ByteRing? _ring;
        private CancellationTokenSource? _cts;
        private Thread? _thread;
        private volatile bool _open;

        public InProcByteSource(PacedFrameSource source, int batchMicros, int maxReadChunk = 65536, SimDeviceResponder? responder = null)
        {
            Generator = source ?? throw new ArgumentNullException(nameof(source));
            if (maxReadChunk < 1) throw new ArgumentOutOfRangeException(nameof(maxReadChunk));
            _batchMicros = batchMicros;
            _maxReadChunk = maxReadChunk;
            Responder = responder ?? new SimDeviceResponder();
        }

        public PacedFrameSource Generator { get; }
        public SimDeviceResponder Responder { get; }
        public string Name => $"inproc rate={Generator.RateHz} axes={Generator.Axes} batch-us={_batchMicros}";
        public bool IsOpen => _open;

        public void Open()
        {
            lock (_gate)
            {
                if (_open) return;
                var ring = new ByteRing();
                var cts = new CancellationTokenSource();
                var thread = new Thread(() =>
                {
                    try { FramePump.Run(Generator, ring.Write, _batchMicros, cts.Token); }
                    finally { ring.Close(); }
                })
                { IsBackground = true, Name = "inproc-generator", Priority = ThreadPriority.AboveNormal };
                _ring = ring;
                _cts = cts;
                _thread = thread;
                _open = true;
                thread.Start();
            }
        }

        public void Close()
        {
            Thread? t;
            lock (_gate)
            {
                _open = false;
                _cts?.Cancel();
                _ring?.Close(); // unblocks a Read waiting in another thread
                t = _thread;
                _thread = null;
            }
            // Join outside the lock; the pump exits within one batch interval.
            if (t != null && t != Thread.CurrentThread) t.Join(2000);
            lock (_gate)
            {
                if (!_open) { _cts?.Dispose(); _cts = null; }
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            ByteRing? r = _ring;
            if (r == null || !_open) return 0;
            return r.Read(buffer, offset, Math.Min(count, _maxReadChunk));
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            ByteRing? r = _ring;
            if (r == null || !_open) throw new InvalidOperationException("inproc source is not open");
            lock (_writeLock) // Feed keeps a partial-line buffer: one writer at a time
            {
                Responder.Feed(buffer, offset, count, (_, reply) =>
                {
                    // ByteRing.Write is atomic per call and the pump writes whole frames, so the
                    // reply lands between data frames, never inside one.
                    if (reply != null) r.Write(reply, reply.Length);
                });
            }
        }

        public long TransportBacklogBytes => _ring?.Buffered ?? -1;

        public void Dispose() => Close();

        public override string ToString() => Name;
    }

    /// <summary>
    /// Growable byte FIFO with blocking read (ported from the perf harness). Writers may be on any
    /// thread (lock); Read blocks until data or Close. Grows instead of dropping, like a USB host
    /// buffer that is effectively unbounded relative to a test run.
    /// </summary>
    internal sealed class ByteRing
    {
        private byte[] _buf = new byte[1 << 20];
        private int _head;
        private int _count;
        private bool _closed;
        private readonly object _lock = new object();

        public long Buffered => Volatile.Read(ref _count);

        public void Write(byte[] src, int n)
        {
            lock (_lock)
            {
                if (_closed) return;
                if (_count + n > _buf.Length) Grow(_count + n);
                int tail = (_head + _count) % _buf.Length;
                int first = Math.Min(n, _buf.Length - tail);
                Buffer.BlockCopy(src, 0, _buf, tail, first);
                if (first < n) Buffer.BlockCopy(src, first, _buf, 0, n - first);
                _count += n;
                Monitor.Pulse(_lock);
            }
        }

        public int Read(byte[] dst, int offset, int max)
        {
            lock (_lock)
            {
                while (_count == 0 && !_closed) Monitor.Wait(_lock);
                // Closed: report "disconnected" even if bytes remain, like a pulled cable.
                if (_closed || _count == 0) return 0;
                int n = Math.Min(max, _count);
                int first = Math.Min(n, _buf.Length - _head);
                Buffer.BlockCopy(_buf, _head, dst, offset, first);
                if (first < n) Buffer.BlockCopy(_buf, 0, dst, offset + first, n - first);
                _head = (_head + n) % _buf.Length;
                _count -= n;
                return n;
            }
        }

        public void Close()
        {
            lock (_lock) { _closed = true; Monitor.PulseAll(_lock); }
        }

        private void Grow(int needed)
        {
            int size = _buf.Length;
            while (size < needed) size *= 2;
            byte[] nb = new byte[size];
            int first = Math.Min(_count, _buf.Length - _head);
            Buffer.BlockCopy(_buf, _head, nb, 0, first);
            if (first < _count) Buffer.BlockCopy(_buf, 0, nb, first, _count - first);
            _buf = nb;
            _head = 0;
        }
    }
}
