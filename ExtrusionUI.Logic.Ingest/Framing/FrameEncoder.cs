using System;
using System.Buffers.Text;
using System.Text;

namespace ExtrusionUI.Logic.Ingest.Framing
{
    /// <summary>
    /// Builds wire frames "&lt;id&gt;;&lt;cmd&gt;;&lt;value&gt;;&lt;cs&gt;;\r\n". Byte-identical to
    /// perf/ExtrusionUI.Perf.Common/Frame.cs and to the legacy send path
    /// (SerialCommand.AssembleCommand + SerialService.GetCheckSum + ";" + SerialPort.WriteLine).
    /// </summary>
    public static class FrameEncoder
    {
        /// <summary>Upper bound for one data frame ("3;d1;-2147483648;127;\r\n" is 24 bytes).</summary>
        public const int MaxDiameterFrameBytes = 48;

        public static readonly byte[] PrefixX = Encoding.ASCII.GetBytes("3;d1;");
        public static readonly byte[] PrefixY = Encoding.ASCII.GetBytes("3;d2;");

        /// <summary>
        /// Writes "&lt;prefix&gt;&lt;value&gt;;&lt;cs&gt;;\r\n" into <paramref name="dst"/>. Allocation free.
        /// <paramref name="idCmdPrefix"/> is "&lt;id&gt;;&lt;cmd&gt;;". Returns bytes written.
        /// corruptChecksum writes a checksum that is still &lt; 128 but wrong (receiver must reject it).
        /// </summary>
        public static int WriteInt(Span<byte> dst, ReadOnlySpan<byte> idCmdPrefix, int value, bool corruptChecksum = false)
        {
            idCmdPrefix.CopyTo(dst);
            int p = idCmdPrefix.Length;
            Utf8Formatter.TryFormat(value, dst.Slice(p), out int w);
            p += w;
            dst[p++] = (byte)';';

            int cs = FrameParser.Checksum(dst.Slice(0, p));
            if (corruptChecksum)
                cs ^= 0x5A; // flips bits 1,3,4,6 only: stays < 128 and always differs

            Utf8Formatter.TryFormat(cs, dst.Slice(p), out w);
            p += w;
            dst[p++] = (byte)';';
            dst[p++] = (byte)'\r';
            dst[p++] = (byte)'\n';
            return p;
        }

        /// <summary>
        /// Builds "&lt;id&gt;;&lt;cmd&gt;;&lt;value&gt;;&lt;cs&gt;;\r\n" (empty value gives "&lt;id&gt;;&lt;cmd&gt;;;&lt;cs&gt;;\r\n").
        /// Not hot path. Checksum is the XOR of the UTF-16 chars like legacy GetCheckSum; non-ASCII chars are
        /// sent as '?' by the ASCII encoder, exactly as legacy SerialPort.WriteLine would.
        /// </summary>
        public static byte[] Build(string deviceId, string command, string value)
        {
            string body = deviceId + ";" + command + ";" + value + ";";
            int cs = 0;
            foreach (char c in body)
                cs ^= c;
            return Encoding.ASCII.GetBytes(body + cs.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";\r\n");
        }
    }
}
