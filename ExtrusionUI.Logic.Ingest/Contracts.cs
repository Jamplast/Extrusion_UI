using System;

// ============================================================================================
//  Phase 1 contracts. Shared by every part of the ingest pipeline. Change only with care:
//  framing (FrameSplitter/FrameParser), engine (SpscRing/IngestEngine), transports and the
//  SerialService integration are built against these signatures in parallel.
//
//  Wire format (firmware + legacy SerialService, must stay byte-compatible):
//      "<deviceId>;<command>;<value>;<checksum>;\r\n"      ('\r' optional, '\n' terminates)
//      checksum = XOR of every byte of "<deviceId>;<command>;<value>;" (i.e. up to and including
//      the 3rd ';'), written as a decimal integer (legacy parses it with Int16.TryParse).
//      Exactly 4 ';' per frame (legacy: Split(';').Length == 5); anything after the 4th ';'
//      other than '\r', '\0' or whitespace makes the frame malformed.
//  Diameter frames: command "d1" (X axis) / "d2" (Y axis), value = mm * 10000 as an integer
//  (legacy parses with Double.TryParse then divides by 10000, so a decimal value is legal too).
// ============================================================================================

namespace ExtrusionUI.Logic.Ingest
{
    /// <summary>One diameter reading. 16 bytes, blittable. Raw = mm * 10000.</summary>
    public readonly struct DiameterSample
    {
        /// <summary>Stopwatch.GetTimestamp() of the transport read that delivered this frame.</summary>
        public readonly long ArrivalQpc;
        /// <summary>Raw firmware value: diameter in mm * 10000 (17500 = 1.7500 mm).</summary>
        public readonly int Raw;
        /// <summary>0 = X (d1), 1 = Y (d2).</summary>
        public readonly byte Axis;

        public DiameterSample(long arrivalQpc, int raw, byte axis)
        {
            ArrivalQpc = arrivalQpc;
            Raw = raw;
            Axis = axis;
        }

        public double Millimeters => Raw / 10000.0;
    }

    /// <summary>Any non-diameter frame. Rare (settings, status), so strings are fine here.</summary>
    public readonly struct DeviceCommand
    {
        public readonly string DeviceId;
        public readonly string Command;
        public readonly string Value;
        public readonly long ArrivalQpc;

        public DeviceCommand(string deviceId, string command, string value, long arrivalQpc)
        {
            DeviceId = deviceId;
            Command = command;
            Value = value;
            ArrivalQpc = arrivalQpc;
        }

        public override string ToString() => $"{DeviceId};{Command};{Value}";
    }

    /// <summary>
    /// Receives parsed frames. Implemented as a struct by the engine and passed by ref as a generic
    /// constraint so the JIT can inline the calls (no interface dispatch on the hot path).
    /// Called on the reader thread: must be fast and must not throw.
    /// </summary>
    public interface IFrameSink
    {
        void OnDiameter(byte axis, int raw, long arrivalQpc);
        /// <summary>The span is only valid during the call.</summary>
        void OnCommand(ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> command, ReadOnlySpan<byte> value, long arrivalQpc);
        /// <summary>Well-formed frame whose checksum did not match. Span = whole line without '\n'.</summary>
        void OnChecksumError(ReadOnlySpan<byte> line);
        /// <summary>Wrong field count, bad numbers, over-long line, garbage. Span = offending bytes.</summary>
        void OnMalformed(ReadOnlySpan<byte> line);
    }

    /// <summary>
    /// A bidirectional byte stream to a device (COM port, TCP socket, in-process generator).
    /// Read blocks until at least one byte is available (like SerialStream) and returns 0 only
    /// when the source has been closed/disconnected. Implementations must be safe for one reader
    /// thread and one writer thread used concurrently.
    /// </summary>
    public interface IByteSource : IDisposable
    {
        string Name { get; }
        bool IsOpen { get; }
        void Open();
        void Close();
        /// <summary>Blocking. Returns bytes read (&gt;0), or 0 if closed/disconnected. May throw IOException.</summary>
        int Read(byte[] buffer, int offset, int count);
        /// <summary>Writes a complete frame. May throw IOException/TimeoutException.</summary>
        void Write(byte[] buffer, int offset, int count);
        /// <summary>Bytes received by the transport but not yet read (-1 if unknown).</summary>
        long TransportBacklogBytes { get; }
    }

    /// <summary>
    /// Consumer side of the engine. Called on the engine's single consumer thread, never on the
    /// reader thread, so slow work here cannot stall the transport. Exceptions are caught,
    /// counted and logged by the engine; the consumer thread keeps running.
    /// </summary>
    public interface IIngestConsumer
    {
        /// <summary>Samples in arrival order. The span is only valid during the call.</summary>
        void OnDiameterBatch(ReadOnlySpan<DiameterSample> samples);
        void OnCommand(in DeviceCommand command);
    }

    /// <summary>Counters exposed by the engine (all monotonic except the *Now values).</summary>
    public readonly struct IngestStats
    {
        public long BytesRead { get; init; }
        public long Reads { get; init; }
        public long FramesParsed { get; init; }
        public long DiameterSamples { get; init; }
        public long Commands { get; init; }
        public long ChecksumErrors { get; init; }
        public long MalformedFrames { get; init; }
        /// <summary>Samples dropped because the ring was full (consumer too slow).</summary>
        public long DroppedSamples { get; init; }
        public long ConsumerExceptions { get; init; }
        public long Reconnects { get; init; }
        public long WriteErrors { get; init; }
        /// <summary>Unterminated bytes currently held by the splitter.</summary>
        public int SplitterPendingBytesNow { get; init; }
        /// <summary>Samples waiting in the ring for the consumer.</summary>
        public int RingDepthNow { get; init; }
        public int RingCapacity { get; init; }
        public bool Connected { get; init; }
    }
}
