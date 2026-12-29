using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Threading;

namespace ExtrusionUI.Infrastructure.Capture
{
    /// <summary>
    /// Storage for one capture (spool). Replaces the per-plot HashSet&lt;DataListXY&gt; + ResizableArray
    /// copies, which grew ~170 B per sample without bound (37 GB after 16 h at 4 kHz x 2).
    ///
    /// Per sample, O(1), no allocation:
    ///   - raw record appended to a binary spool file on disk (12 B: double OADate, int32 packed raw)
    ///   - real-time ring per axis (last <see cref="RealtimeCapacity"/> samples, for the 5 s plot)
    ///   - min/max envelope pyramid per axis (16 B per 64 samples, for the historical plot)
    /// Memory for a 24 h capture at 4 kHz x 2: ~175 MB (envelope) + 2 MB (rings), flat after that.
    /// The CSV is streamed from the spool file on stop (<see cref="ExportCsv"/>); nothing is held for it.
    ///
    /// Threading: exactly one writer thread calls <see cref="Add"/> (the serial consumer thread).
    /// Any number of reader threads (the UI) may read rings/envelopes concurrently; readers see a
    /// consistent prefix because counts are published with Volatile.Write after the data.
    /// <see cref="Complete"/> may be called from another thread; it is serialized with Add.
    /// </summary>
    public sealed class CaptureStore : IDisposable
    {
        public const int Axes = 2;
        public const int RecordBytes = 12;
        public const int RealtimeCapacity = 1 << 16;   // 16 s per axis at 4 kHz
        public const int EnvelopeFanout = 64;          // samples per level-0 bucket, buckets per higher bucket

        private readonly SampleRing[] _rings = new SampleRing[Axes];
        private readonly EnvelopePyramid[] _envelopes = new EnvelopePyramid[Axes];
        private readonly object _spoolLock = new object();
        private FileStream _spool;
        private readonly byte[] _spoolBuffer = new byte[1 << 20];
        private int _spoolFill;
        private long _samples;
        private volatile bool _completed;

        /// <summary>Path of the raw binary spool file, or null when spooling to disk is off.</summary>
        public string SpoolPath { get; }

        /// <summary>Wall-clock start of the capture (OADate), the historical plot's left edge.</summary>
        public double StartOADate { get; } = DateTime.Now.ToOADate();

        /// <summary>First spool IO error (disk full, etc.). Display keeps working; the spool stops.</summary>
        public string SpoolError { get; private set; }

        public long SampleCount => Volatile.Read(ref _samples);
        public bool IsCompleted => _completed;

        public SampleRing Realtime(int axis) => _rings[axis];
        public EnvelopePyramid Envelope(int axis) => _envelopes[axis];

        /// <param name="spoolPath">Binary spool file to create, or null for display-only (tests, benchmarks).</param>
        public CaptureStore(string spoolPath, int realtimeCapacity = RealtimeCapacity)
        {
            for (int a = 0; a < Axes; a++)
            {
                _rings[a] = new SampleRing(realtimeCapacity);
                _envelopes[a] = new EnvelopePyramid(EnvelopeFanout);
            }

            SpoolPath = spoolPath;
            if (spoolPath != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(spoolPath)));
                // Unbuffered FileStream: we buffer 1 MB ourselves and write whole blocks.
                _spool = new FileStream(spoolPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.SequentialScan);
            }
        }

        /// <summary>Hot path. axis 0 = X, 1 = Y. oaDate = DateTime.ToOADate() (ZedGraph XDate).</summary>
        public void Add(int axis, double oaDate, double diameterMm)
        {
            if ((uint)axis >= Axes || _completed) return;

            _rings[axis].Add(oaDate, diameterMm);
            _envelopes[axis].Add(oaDate, (float)diameterMm);

            if (_spool != null)
            {
                lock (_spoolLock)
                {
                    if (_spool != null)
                    {
                        int raw = (int)Math.Round(diameterMm * 10000.0);
                        Span<byte> rec = _spoolBuffer.AsSpan(_spoolFill, RecordBytes);
                        BinaryPrimitives.WriteInt64LittleEndian(rec, BitConverter.DoubleToInt64Bits(oaDate));
                        BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(8), (raw << 1) | axis);
                        _spoolFill += RecordBytes;
                        if (_spoolFill > _spoolBuffer.Length - RecordBytes)
                            FlushSpoolLocked();
                    }
                }
            }

            Volatile.Write(ref _samples, _samples + 1);
        }

        private void FlushSpoolLocked()
        {
            if (_spoolFill == 0 || _spool == null) return;
            try
            {
                _spool.Write(_spoolBuffer, 0, _spoolFill);
            }
            catch (Exception e)
            {
                SpoolError ??= e.Message;
                try { _spool.Dispose(); } catch { }
                _spool = null;
            }
            _spoolFill = 0;
        }

        /// <summary>Stops accepting samples and flushes/closes the spool file. Display data stays readable.</summary>
        public void Complete()
        {
            _completed = true;
            lock (_spoolLock)
            {
                FlushSpoolLocked();
                try { _spool?.Dispose(); }
                catch (Exception e) { SpoolError ??= e.Message; }
                _spool = null;
            }
        }

        public void Dispose() => Complete();

        // ---------------------------------------------------------------------------------------------
        // CSV export (streamed; constant memory). Columns: Timestamp (OADate, as legacy), Diameter (mm), Axis.
        // ---------------------------------------------------------------------------------------------

        /// <summary>Streams a spool file to CSV. Returns rows written.</summary>
        public static long ExportCsv(string spoolPath, string csvPath)
        {
            const int InChunk = RecordBytes * 87381; // ~1 MB, whole records
            byte[] input = new byte[InChunk];
            byte[] output = new byte[1 << 21];
            long rows = 0;

            using var src = new FileStream(spoolPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.SequentialScan);
            using var dst = new FileStream(csvPath, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.SequentialScan);

            int o = 0;
            o += WriteAscii(output, o, "Timestamp,Diameter,Axis\r\n");

            int carry = 0;
            while (true)
            {
                int n = src.Read(input, carry, input.Length - carry);
                if (n <= 0) break;
                int avail = carry + n;
                int whole = avail - avail % RecordBytes;

                for (int p = 0; p < whole; p += RecordBytes)
                {
                    if (o > output.Length - 64)
                    {
                        dst.Write(output, 0, o);
                        o = 0;
                    }
                    ReadOnlySpan<byte> rec = input.AsSpan(p, RecordBytes);
                    double t = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(rec));
                    int packed = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8));
                    int axis = packed & 1;
                    int raw = packed >> 1; // arithmetic shift keeps sign

                    t.TryFormat(output.AsSpan(o), out int w, default, CultureInfo.InvariantCulture);
                    o += w;
                    output[o++] = (byte)',';
                    o += FormatRaw(output, o, raw);
                    output[o++] = (byte)',';
                    output[o++] = axis == 0 ? (byte)'X' : (byte)'Y';
                    output[o++] = (byte)'\r';
                    output[o++] = (byte)'\n';
                    rows++;
                }

                carry = avail - whole;
                if (carry > 0) Buffer.BlockCopy(input, whole, input, 0, carry);
            }

            if (o > 0) dst.Write(output, 0, o);
            return rows;
        }

        /// <summary>raw = mm x 10000 -> "1.7570" style trimmed to at least 3 decimals ("1.757").</summary>
        private static int FormatRaw(byte[] dst, int o, int raw)
        {
            int start = o;
            long v = raw;
            if (v < 0) { dst[o++] = (byte)'-'; v = -v; }
            long whole = v / 10000;
            int frac = (int)(v % 10000);
            whole.TryFormat(dst.AsSpan(o), out int w, default, CultureInfo.InvariantCulture);
            o += w;
            dst[o++] = (byte)'.';
            dst[o++] = (byte)('0' + frac / 1000);
            dst[o++] = (byte)('0' + frac / 100 % 10);
            dst[o++] = (byte)('0' + frac / 10 % 10);
            int last = frac % 10;
            if (last != 0) dst[o++] = (byte)('0' + last);
            return o - start;
        }

        private static int WriteAscii(byte[] dst, int o, string s)
        {
            for (int i = 0; i < s.Length; i++) dst[o + i] = (byte)s[i];
            return s.Length;
        }
    }
}
