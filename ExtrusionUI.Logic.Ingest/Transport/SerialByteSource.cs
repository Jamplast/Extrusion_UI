using System;
using System.IO;
using System.IO.Ports;

namespace ExtrusionUI.Logic.Ingest.Transport
{
    /// <summary>
    /// COM port (native USB CDC on the ESP32 laser). A fresh SerialPort is created on every Open, so
    /// reconnecting never touches a disposed port (the legacy SerialService bug).
    /// </summary>
    public sealed class SerialByteSource : IByteSource
    {
        public const int DefaultBaudRate = 230400;

        private readonly object _gate = new();
        private SerialPort? _port;
        private Stream? _stream;
        private volatile bool _open;

        public SerialByteSource(string portName, int baudRate = DefaultBaudRate)
        {
            if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("Port name required", nameof(portName));
            PortName = portName;
            BaudRate = baudRate;
        }

        public string PortName { get; }
        public int BaudRate { get; }
        public string Name => PortName;
        public bool IsOpen => _open;

        /// <summary>Read() wakes this often to notice Close(); the timeout is swallowed internally.</summary>
        public int ReadTimeoutMs { get; set; } = 200;
        /// <summary>Write gives up after this (TimeoutException); the engine drops that frame.</summary>
        public int WriteTimeoutMs { get; set; } = 500;
        /// <summary>Driver-side receive buffer. Generous: absorbs ~60 s of 8 kHz frames during a stall.</summary>
        public int ReadBufferSize { get; set; } = 1 << 20;
        public int WriteBufferSize { get; set; } = 64 * 1024;

        /// <summary>Builds a configured, unopened port. Settings mirror legacy SerialService.SetPort except timeouts/buffers.</summary>
        internal SerialPort CreatePort()
        {
            return new SerialPort
            {
                PortName = PortName,
                BaudRate = BaudRate,   // ignored by native USB CDC, used by UART bridges
                Handshake = Handshake.None,
                StopBits = StopBits.One,
                Parity = Parity.None,
                DataBits = 8,
                DtrEnable = true,
                // NEVER true: toggling RTS resets the ESP32 into its flash routine.
                RtsEnable = false,
                DiscardNull = true,
                ReadTimeout = ReadTimeoutMs,
                WriteTimeout = WriteTimeoutMs,
                ReadBufferSize = ReadBufferSize,
                WriteBufferSize = WriteBufferSize,
            };
        }

        public void Open()
        {
            lock (_gate)
            {
                if (_open) return;
                SerialPort port = CreatePort();
                try
                {
                    port.Open();
                    _stream = port.BaseStream;
                    _port = port;
                    _open = true;
                }
                catch
                {
                    port.Dispose();
                    throw;
                }
            }
        }

        public void Close()
        {
            SerialPort? port;
            lock (_gate)
            {
                // Clear _open first: a Read that wakes up with an exception checks it to decide
                // between "closed by us -> return 0" and "real I/O failure -> throw".
                _open = false;
                port = _port;
                _port = null;
                _stream = null;
            }
            if (port == null) return;
            try { port.Close(); } catch { /* unplugged device: Close may throw, nothing to do */ }
            try { port.Dispose(); } catch { }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                Stream? s = _stream;
                if (!_open || s == null) return 0;
                try
                {
                    // BaseStream.Read returns as soon as any bytes are available (it does not wait
                    // to fill count), so latency is one USB transfer, not one buffer.
                    return s.Read(buffer, offset, count);
                }
                catch (TimeoutException)
                {
                    // No data within ReadTimeoutMs: loop so Close() from another thread is noticed.
                    continue;
                }
                catch (Exception) when (!_open)
                {
                    return 0; // we were closed underneath the read
                }
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            Stream? s = _stream;
            if (!_open || s == null) throw new InvalidOperationException($"{PortName} is not open");
            s.Write(buffer, offset, count);
        }

        public long TransportBacklogBytes
        {
            get
            {
                SerialPort? p = _port;
                if (p == null) return -1;
                try { return p.BytesToRead; }
                catch { return -1; }
            }
        }

        public void Dispose() => Close();

        public override string ToString() => $"serial {PortName}@{BaudRate}";
    }
}
