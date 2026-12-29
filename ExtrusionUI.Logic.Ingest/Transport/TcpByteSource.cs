using System;
using System.IO;
using System.Net.Sockets;

namespace ExtrusionUI.Logic.Ingest.Transport
{
    /// <summary>TCP client (e.g. ExtrusionUI.Simulator --tcp). A new socket per Open.</summary>
    public sealed class TcpByteSource : IByteSource
    {
        private readonly object _gate = new();
        private TcpClient? _client;
        private NetworkStream? _stream;
        private volatile bool _open;

        public TcpByteSource(string host, int port)
        {
            Host = host ?? throw new ArgumentNullException(nameof(host));
            Port = port;
        }

        public string Host { get; }
        public int Port { get; }
        public string Name => $"tcp {Host}:{Port}";
        public bool IsOpen => _open;
        public int ConnectTimeoutMs { get; set; } = 2000;

        public void Open()
        {
            lock (_gate)
            {
                if (_open) return;
                // NoDelay: command frames are tiny and must leave now, not after Nagle's 200 ms.
                var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
                try
                {
                    // Bounded connect: a plain Connect to an unreachable host blocks ~21 s, which
                    // would make the engine's Stop() wait just as long.
                    var t = client.ConnectAsync(Host, Port);
                    if (!t.Wait(ConnectTimeoutMs))
                        throw new TimeoutException($"connect to {Host}:{Port} timed out");
                    _stream = client.GetStream();
                    _client = client;
                    _open = true;
                }
                catch (AggregateException ae) when (ae.InnerException != null)
                {
                    client.Dispose();
                    throw new IOException($"connect to {Host}:{Port} failed: {ae.InnerException.Message}", ae.InnerException);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
        }

        public void Close()
        {
            TcpClient? c;
            lock (_gate)
            {
                _open = false;
                c = _client;
                _client = null;
                _stream = null;
            }
            // Closing the socket aborts a Read blocked in another thread.
            try { c?.Close(); } catch { }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            NetworkStream? s = _stream;
            if (!_open || s == null) return 0;
            try
            {
                return s.Read(buffer, offset, count); // 0 = remote closed
            }
            catch (Exception) when (!_open)
            {
                return 0;
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            NetworkStream? s = _stream;
            if (!_open || s == null) throw new InvalidOperationException($"{Name} is not open");
            s.Write(buffer, offset, count);
        }

        public long TransportBacklogBytes
        {
            get
            {
                TcpClient? c = _client;
                if (c == null) return -1;
                try { return c.Available; } catch { return -1; }
            }
        }

        public void Dispose() => Close();

        public override string ToString() => Name;
    }
}
