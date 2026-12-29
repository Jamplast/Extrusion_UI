using System;
using System.Buffers;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ExtrusionUI.Logic.Ingest.Framing
{
    /// <summary>
    /// Allocation-free parser for one wire line "&lt;id&gt;;&lt;cmd&gt;;&lt;value&gt;;&lt;cs&gt;;" (see Contracts.cs).
    /// Legacy-compatible with SerialService.OnDataReceived / ChecksumPassed / d1 / d2, except where the
    /// contract is deliberately stricter (trailing garbage after the 4th ';', unparseable checksum field,
    /// unparseable/overflowing diameter value are reported instead of silently accepted/ignored).
    /// </summary>
    public static class FrameParser
    {
        // Stack scratch for the (rare) slow path that has to strip '\0'/'\r' out of a line. Lines from
        // FrameSplitter are <= maxLineBytes (default 1024); longer direct calls rent from the pool.
        private const int StackScratchBytes = 1024;

        /// <summary>
        /// Parses one line (without the '\n'; a trailing '\r' is allowed) and dispatches exactly one callback,
        /// or none for an empty line.
        /// </summary>
        public static void Parse<TSink>(ReadOnlySpan<byte> line, long arrivalQpc, ref TSink sink) where TSink : struct, IFrameSink
        {
            int len = line.Length;
            if (len == 0)
                return;
            ref byte r0 = ref MemoryMarshal.GetReference(line);
            if (Unsafe.Add(ref r0, len - 1) == (byte)'\r')
            {
                if (--len == 0)
                    return;
            }
            // Fused single pass for the canonical frame "<id>;<cmd>;<value>;<1-3 digits>;" made only of
            // printable ASCII (that is every frame the firmware sends). Measured ~3x faster than separate
            // IndexOfAnyExceptInRange + 4x IndexOf + Checksum passes, because diameter lines are ~15 bytes:
            // below Vector128 width each of those calls runs its scalar fallback plus call/setup overhead.
            // Anything unusual bails to the general path below, which re-parses the line from scratch.
            {
                int i = 0;
                int x = 0;
                if (!ScanField(ref r0, len, ref i, ref x)) goto General;
                int s0 = i - 1;
                if (!ScanField(ref r0, len, ref i, ref x)) goto General;
                int s1 = i - 1;
                if (!ScanField(ref r0, len, ref i, ref x)) goto General;
                int s2 = i - 1;
                // Checksum field: 1..3 digits then ';' as the very last byte (no tail).
                int digits = len - 1 - i;
                if ((uint)(digits - 1) >= 3 || Unsafe.Add(ref r0, len - 1) != (byte)';') goto General;
                int cs = 0;
                for (; i < len - 1; i++)
                {
                    uint d = (uint)Unsafe.Add(ref r0, i) - '0';
                    if (d > 9) goto General;
                    cs = cs * 10 + (int)d;
                }
                if (cs != x)
                {
                    sink.OnChecksumError(line);
                    return;
                }
                Dispatch(ref r0, s0, s1, s2, line, arrivalQpc, ref sink);
                return;
            }

        General:
            // Bounds already established above; build the span without a second check.
            ReadOnlySpan<byte> body = MemoryMarshal.CreateReadOnlySpan(ref r0, len);

            // One vectorized range test catches everything that needs the legacy clean-up: '\0' and '\r'
            // (legacy removes them anywhere), other control chars (harmless, but cheaper to lump in) and
            // bytes >= 0x80 (legacy decodes them with Encoding.ASCII, i.e. as '?', which changes the XOR).
            if (body.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0)
            {
                ParseSlow(line, arrivalQpc, ref sink);
                return;
            }
            ParseClean(body, line, arrivalQpc, ref sink);
        }

        /// <summary>XOR of all bytes (the wire checksum of "&lt;id&gt;;&lt;cmd&gt;;&lt;value&gt;;").</summary>
        public static int Checksum(ReadOnlySpan<byte> bytes)
        {
            ref byte r = ref MemoryMarshal.GetReference(bytes);
            int n = bytes.Length;
            int i = 0;
            // SWAR: XOR is per-bit, so XOR-ing 8 bytes at a time and then folding the 8 lanes together gives
            // the same result as a byte loop at ~1/8 of the loads. Diameter frames hit this loop once.
            ulong acc = 0;
            for (; i + 8 <= n; i += 8)
                acc ^= Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref r, i));
            acc ^= acc >> 32;
            acc ^= acc >> 16;
            acc ^= acc >> 8;
            int x = (int)(acc & 0xFF);
            for (; i < n; i++)
                x ^= Unsafe.Add(ref r, i);
            return x;
        }

        /// <summary>
        /// Core parse. <paramref name="c"/> is the line with '\r'/'\0' removed and non-ASCII mapped to '?';
        /// <paramref name="original"/> is what callers see in OnChecksumError/OnMalformed.
        /// </summary>
        private static void ParseClean<TSink>(ReadOnlySpan<byte> c, ReadOnlySpan<byte> original, long arrivalQpc, ref TSink sink)
            where TSink : struct, IFrameSink
        {
            int n = c.Length;
            ref byte r = ref MemoryMarshal.GetReference(c);

            // Exactly 4 ';' (legacy: Split(';').Length == 5). IndexOf is vectorized for spans >= 16 bytes.
            int s0 = c.IndexOf((byte)';');
            if (s0 < 0) goto Malformed;
            int s1 = c.Slice(s0 + 1).IndexOf((byte)';');
            if (s1 < 0) goto Malformed;
            s1 += s0 + 1;
            int s2 = c.Slice(s1 + 1).IndexOf((byte)';');
            if (s2 < 0) goto Malformed;
            s2 += s1 + 1;
            int s3 = c.Slice(s2 + 1).IndexOf((byte)';');
            if (s3 < 0) goto Malformed;
            s3 += s2 + 1;

            // After the 4th ';' only whitespace (a 5th ';' or anything else => malformed). Normally empty.
            // Legacy quirk reproduced: ChecksumPassed's token counter goes 3 -> 4 at the 4th ';' and then
            // appends everything after it to the checksummed string, so tail bytes are XOR-ed in as well
            // (one trailing space fails the checksum, two cancel out). Match it exactly.
            int tailXor = 0;
            for (int i = s3 + 1; i < n; i++)
            {
                uint b = Unsafe.Add(ref r, i);
                // ' ' or '\t'..'\r' (the set Int16/Double.TryParse treat as whitespace).
                if (b != ' ' && b - '\t' > '\r' - '\t') goto Malformed;
                tailXor ^= (int)b;
            }

            // Checksum: XOR of everything up to and including the 3rd ';' vs. the decimal 4th field.
            if (!TryParseChecksumField(c.Slice(s2 + 1, s3 - s2 - 1), out int expected)
                || expected != (Checksum(MemoryMarshal.CreateReadOnlySpan(ref r, s2 + 1)) ^ tailXor))
            {
                sink.OnChecksumError(original);
                return;
            }

            Dispatch(ref r, s0, s1, s2, original, arrivalQpc, ref sink);
            return;

        Malformed:
            sink.OnMalformed(original);
        }

        /// <summary>
        /// Scans one field starting at i up to and including its ';', XOR-ing every byte into x.
        /// Returns false (caller falls back to the general path) at end of line or on any byte outside
        /// printable ASCII 0x20..0x7E. On success i is just past the ';'.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ScanField(ref byte r, int n, ref int i, ref int x)
        {
            int j = i;
            int acc = x;
            while (j < n)
            {
                uint b = Unsafe.Add(ref r, j++);
                // (b - 0x20) > 0x5E as uint is "b < 0x20 || b > 0x7E" in one compare.
                if (b - 0x20 > 0x7E - 0x20) return false;
                acc ^= (int)b;
                if (b == ';')
                {
                    i = j;
                    x = acc;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Checksum already verified. r/s0..s2 address the clean line (separator offsets).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Dispatch<TSink>(ref byte r, int s0, int s1, int s2, ReadOnlySpan<byte> original, long arrivalQpc, ref TSink sink)
            where TSink : struct, IFrameSink
        {
            int cmdLen = s1 - s0 - 1;
            ReadOnlySpan<byte> value = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref r, s1 + 1), s2 - s1 - 1);
            // "d1"/"d2" test without strings: (digit - '1') as uint <= 1 maps '1' -> axis 0, '2' -> axis 1
            // and rejects everything else in a single unsigned compare.
            if (cmdLen == 2 && Unsafe.Add(ref r, s0 + 1) == (byte)'d')
            {
                uint axis = (uint)Unsafe.Add(ref r, s0 + 2) - '1';
                if (axis <= 1)
                {
                    if (TryParseRaw(value, out int raw))
                        sink.OnDiameter((byte)axis, raw, arrivalQpc);
                    else
                        sink.OnMalformed(original);
                    return;
                }
            }
            sink.OnCommand(MemoryMarshal.CreateReadOnlySpan(ref r, s0),
                           MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref r, s0 + 1), cmdLen),
                           value, arrivalQpc);
        }

        /// <summary>
        /// Legacy clean-up path: drop every '\r' and '\0' (legacy Replace), decode bytes &gt;= 0x80 as '?'
        /// (legacy Encoding.ASCII.GetString), then run the normal parse on the cleaned copy.
        /// </summary>
        [SkipLocalsInit] // the scratch is fully overwritten before it is read; skip zeroing 1 KB of stack
        private static void ParseSlow<TSink>(ReadOnlySpan<byte> line, long arrivalQpc, ref TSink sink) where TSink : struct, IFrameSink
        {
            byte[]? rented = null;
            Span<byte> scratch = line.Length <= StackScratchBytes
                ? stackalloc byte[StackScratchBytes]
                : (rented = ArrayPool<byte>.Shared.Rent(line.Length));
            try
            {
                int n = 0;
                for (int i = 0; i < line.Length; i++)
                {
                    byte b = line[i];
                    if (b == 0 || b == (byte)'\r')
                        continue;
                    scratch[n++] = b >= 0x80 ? (byte)'?' : b;
                }
                if (n != 0) // a line of only '\r'/'\0' is an empty line: ignored, like legacy
                    ParseClean(scratch.Slice(0, n), line, arrivalQpc, ref sink);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        /// <summary>
        /// Checksum field like legacy Int16.TryParse (leading/trailing whitespace, optional sign, Int16 range).
        /// Difference: legacy turned a failed parse into 0 (so an unparseable field "matched" a zero XOR);
        /// here a failed parse is always a mismatch.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryParseChecksumField(ReadOnlySpan<byte> f, out int value)
        {
            // Fast path: 1..3 plain digits (the XOR of ASCII is 0..127).
            int n = f.Length;
            if ((uint)(n - 1) < 3)
            {
                ref byte r = ref MemoryMarshal.GetReference(f);
                int acc = 0;
                int i = 0;
                for (; i < n; i++)
                {
                    uint d = (uint)Unsafe.Add(ref r, i) - '0';
                    if (d > 9) break;
                    acc = acc * 10 + (int)d;
                }
                if (i == n)
                {
                    value = acc;
                    return true;
                }
            }
            return TryParseInt16Slow(f, out value);
        }

        private static bool TryParseInt16Slow(ReadOnlySpan<byte> f, out int value)
        {
            value = 0;
            f = TrimWhitespace(f);
            int i = 0;
            bool neg = false;
            if (f.Length != 0 && (f[0] == (byte)'-' || f[0] == (byte)'+'))
            {
                neg = f[0] == (byte)'-';
                i = 1;
            }
            if (i == f.Length)
                return false;
            int acc = 0;
            for (; i < f.Length; i++)
            {
                uint d = (uint)f[i] - '0';
                if (d > 9) return false;
                acc = acc * 10 + (int)d;
                if (acc > 32768) return false; // beyond Int16 either way; stop before int overflow
            }
            if (neg) acc = -acc;
            if (acc > short.MaxValue) return false;
            value = acc;
            return true;
        }

        /// <summary>
        /// Diameter value -&gt; raw (mm * 10000). Fast path: optional '-' then 1..9 digits (cannot overflow).
        /// Anything else (decimal point, '+', whitespace, exponent, 10 digits) goes to the slow path.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryParseRaw(ReadOnlySpan<byte> v, out int raw)
        {
            int n = v.Length;
            ref byte r = ref MemoryMarshal.GetReference(v);
            int i = 0;
            if (n != 0 && r == (byte)'-')
                i = 1;
            // (uint)(digits - 1) < 9  <=>  1 <= digits <= 9: at most 999,999,999, no overflow check needed.
            if ((uint)(n - i - 1) < 9)
            {
                int acc = 0;
                int j = i;
                for (; j < n; j++)
                {
                    uint d = (uint)Unsafe.Add(ref r, j) - '0';
                    if (d > 9) break;
                    acc = acc * 10 + (int)d;
                }
                if (j == n)
                {
                    raw = i == 0 ? acc : -acc;
                    return true;
                }
            }
            return TryParseRawSlow(v, out raw);
        }

        /// <summary>
        /// Legacy did Double.TryParse(value) and then /10000, so a decimal value is legal; it is already in raw
        /// units, so raw = round(value) ("17500.4" -&gt; 17500, midpoints away from zero). Invariant culture.
        /// Non-finite or outside Int32 =&gt; false (reported as malformed).
        /// </summary>
        private static bool TryParseRawSlow(ReadOnlySpan<byte> v, out int raw)
        {
            raw = 0;
            v = TrimWhitespace(v);
            if (v.Length == 0)
                return false;
            if (!Utf8Parser.TryParse(v, out double d, out int consumed) || consumed != v.Length)
                return false;
            double rd = Math.Round(d, MidpointRounding.AwayFromZero);
            // Written so NaN also fails.
            if (!(rd >= int.MinValue && rd <= int.MaxValue))
                return false;
            raw = (int)rd;
            return true;
        }

        private static ReadOnlySpan<byte> TrimWhitespace(ReadOnlySpan<byte> s)
        {
            int a = 0, b = s.Length;
            while (a < b && IsWhitespace(s[a])) a++;
            while (b > a && IsWhitespace(s[b - 1])) b--;
            return s.Slice(a, b - a);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWhitespace(byte b) => b == (byte)' ' || (uint)(b - '\t') <= '\r' - '\t';
    }
}
