using System;
using System.Net.Sockets;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Perf.Common;

namespace ExtrusionUI.PerfHarness
{
    /// <summary>Byte stream feeding the legacy read loop. Read blocks until at least one byte (like SerialStream).</summary>
    internal interface IByteSource : IDisposable
    {
        int Read(byte[] buffer, int offset, int count);
        /// <summary>Bytes delivered by the transport but not yet read by the app (-1 if unknown).</summary>
        long TransportBacklogBytes { get; }
        string Describe();
    }

    /// <summary>Growable single-producer/single-consumer byte ring with blocking read.</summary>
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
                if (_count == 0) return 0;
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

    /// <summary>Generator runs on its own thread in this process and writes into a ByteRing.</summary>
    internal sealed class InProcSource : IByteSource
    {
        private readonly ByteRing _ring = new ByteRing();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly Thread _thread;
        private readonly int _readChunk;
        private readonly string _desc;
        public PacedFrameSource Source { get; }

        public InProcSource(PacedFrameSource source, int batchMicros, int readChunk)
        {
            Source = source;
            _readChunk = readChunk;
            _desc = $"inproc rate={source.RateHz} axes={source.Axes} batch-us={batchMicros} read-chunk={readChunk}";
            _thread = new Thread(() =>
            {
                try { FramePump.Run(source, _ring.Write, batchMicros, _cts.Token); }
                finally { _ring.Close(); }
            })
            { IsBackground = true, Name = "inproc-generator", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public int Read(byte[] buffer, int offset, int count) => _ring.Read(buffer, offset, Math.Min(count, _readChunk));
        public long TransportBacklogBytes => _ring.Buffered;
        public string Describe() => _desc;

        public void Dispose()
        {
            _cts.Cancel();
            _thread.Join(2000);
            _ring.Close();
        }
    }

    /// <summary>Connects to ExtrusionUI.Simulator --tcp. Generator CPU is in the other process.</summary>
    internal sealed class TcpSource : IByteSource
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly string _desc;

        public TcpSource(string host, int port)
        {
            _client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
            _client.Connect(host, port);
            _stream = _client.GetStream();
            _desc = $"tcp {host}:{port}";
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            try { return _stream.Read(buffer, offset, count); }
            catch (System.IO.IOException) { return 0; }
            catch (ObjectDisposedException) { return 0; }
        }

        public long TransportBacklogBytes
        {
            get { try { return _client.Available; } catch { return -1; } }
        }

        public string Describe() => _desc;

        public void Dispose()
        {
            try { _client.Close(); } catch { }
        }
    }
}
