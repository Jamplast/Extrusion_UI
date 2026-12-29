using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ExtrusionUI.Logic.Ingest;
using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Tests.Framing
{
    /// <summary>Records every callback as a compact string: D:axis:raw:qpc, C:id|cmd|value:qpc, K:line, M:line.</summary>
    internal struct RecordingSink : IFrameSink
    {
        public readonly List<string> Events;

        public RecordingSink(List<string> events) => Events = events;

        public static RecordingSink Create() => new RecordingSink(new List<string>());

        private static string S(ReadOnlySpan<byte> b) => Encoding.Latin1.GetString(b);

        public void OnDiameter(byte axis, int raw, long arrivalQpc) => Events.Add($"D:{axis}:{raw}:{arrivalQpc}");

        public void OnCommand(ReadOnlySpan<byte> deviceId, ReadOnlySpan<byte> command, ReadOnlySpan<byte> value, long arrivalQpc)
            => Events.Add($"C:{S(deviceId)}|{S(command)}|{S(value)}:{arrivalQpc}");

        public void OnChecksumError(ReadOnlySpan<byte> line) => Events.Add("K:" + S(line));

        public void OnMalformed(ReadOnlySpan<byte> line) => Events.Add("M:" + S(line));
    }

    internal static class FramingTestHelpers
    {
        public static byte[] A(string s) => Encoding.Latin1.GetBytes(s);

        public static List<string> ParseLine(string line, long qpc = 7) => ParseLine(A(line), qpc);

        public static List<string> ParseLine(byte[] line, long qpc = 7)
        {
            var sink = RecordingSink.Create();
            FrameParser.Parse(line, qpc, ref sink);
            return sink.Events;
        }

        /// <summary>Feeds a stream through a splitter in the given chunk sizes (cycled). Qpc = 1 for all.</summary>
        public static List<string> Feed(FrameSplitter splitter, byte[] stream, Func<int> nextChunk, out int lines)
        {
            var sink = RecordingSink.Create();
            int fed = 0;
            lines = 0;
            int capacity = splitter.Buffer.Length;
            while (fed < stream.Length)
            {
                int n = Math.Min(Math.Min(nextChunk(), splitter.FreeBytes), stream.Length - fed);
                Buffer.BlockCopy(stream, fed, splitter.Buffer, splitter.WriteOffset, n);
                lines += splitter.Commit(n, 1, ref sink);
                fed += n;
                if (splitter.Buffer.Length != capacity)
                    throw new InvalidOperationException("splitter buffer changed size");
                if (splitter.FreeBytes < capacity - splitter.MaxLineBytes)
                    throw new InvalidOperationException("FreeBytes invariant violated");
            }
            return sink.Events;
        }

        public static List<string> FeedWhole(byte[] stream, int capacity = 64 * 1024, int maxLine = 1024)
            => Feed(new FrameSplitter(capacity, maxLine), stream, () => int.MaxValue, out _);

        public static string Frame(string id, string cmd, string value, string eol = "\r\n")
        {
            string body = id + ";" + cmd + ";" + value + ";";
            return body + LegacyOracle.GetCheckSum(body).ToString(CultureInfo.InvariantCulture) + ";" + eol;
        }
    }

    /// <summary>Line-for-line reimplementation of the legacy algorithms (oracle for compatibility tests).</summary>
    internal static class LegacyOracle
    {
        /// <summary>SerialCommand.AssembleCommand.</summary>
        public static string AssembleCommand(string deviceID, string command, string value)
        {
            if (deviceID != string.Empty && command != string.Empty && value != string.Empty)
                return deviceID + ";" + command + ";" + value + ";";
            if (deviceID != string.Empty && command != string.Empty)
                return deviceID + ";" + command + ";;";
            return "ERROR";
        }

        /// <summary>SerialService.GetCheckSum.</summary>
        public static int GetCheckSum(string checksumString)
        {
            int checksumValue = 0;
            for (int i = 0; i < checksumString.Length; ++i)
                checksumValue = checksumValue ^ checksumString[i];
            return checksumValue;
        }

        /// <summary>Legacy send path: AssembleCommand + checksum + ";" then SerialPort.WriteLine (ASCII, "\r\n").</summary>
        public static byte[] SendBytes(string id, string cmd, string value)
        {
            string s = AssembleCommand(id, cmd, value);
            s += GetCheckSum(s).ToString() + ";";
            return Encoding.ASCII.GetBytes(s + "\r\n");
        }

        /// <summary>SerialService.ChecksumPassed.</summary>
        public static bool ChecksumPassed(string checksum, string stringToCheck)
        {
            int tokenCount = stringToCheck.Split(';').Length;
            string checksumString = string.Empty;
            if (tokenCount == 5)
            {
                int tCount = 0;
                for (int i = 0; i < stringToCheck.Length; ++i)
                {
                    if (tCount != 3)
                        checksumString += stringToCheck[i];
                    else if (stringToCheck[i] == ';')
                        tCount++;
                    if (stringToCheck[i] == ';' && tCount < 3)
                        tCount++;
                }
            }
            checksumString = checksumString.Replace("\r", "").Replace("\0", "");
            int checksumValue = GetCheckSum(checksumString);
            short sum = -1;
            short.TryParse(checksum, out sum);
            return checksumValue == sum;
        }

        public enum Outcome { Ignored, ChecksumError, Accepted }

        /// <summary>SerialService.OnDataReceived up to dispatch. line = bytes as the legacy splitter returned them.</summary>
        public static Outcome Classify(byte[] line, out string[] fields)
        {
            string dataIn = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n');
            fields = dataIn.Replace("\r", "").Replace("\n", "").Replace("\0", "").Split(';');
            if (fields.Length != 5)
                return Outcome.Ignored;
            return ChecksumPassed(fields[3], dataIn) ? Outcome.Accepted : Outcome.ChecksumError;
        }
    }
}
