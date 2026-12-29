using System;
using ExtrusionUI.Logic.Ingest.Framing;
using ExtrusionUI.Logic.Ingest.Simulation;

namespace ExtrusionUI.Perf.Common
{
    /// <summary>
    /// Thin forwarder kept so existing perf code compiles unchanged. The encoder lives in
    /// ExtrusionUI.Logic.Ingest.Framing.FrameEncoder and the SimInfo helpers in
    /// ExtrusionUI.Logic.Ingest.Simulation.SimInfo; no encoding logic is duplicated here.
    /// </summary>
    public static class Frame
    {
        public const int MaxFrameBytes = FrameEncoder.MaxDiameterFrameBytes;

        public static readonly byte[] PrefixX = FrameEncoder.PrefixX;
        public static readonly byte[] PrefixY = FrameEncoder.PrefixY;

        public static int WriteInt(Span<byte> dst, ReadOnlySpan<byte> idCmdPrefix, int value, bool corruptChecksum = false)
            => FrameEncoder.WriteInt(dst, idCmdPrefix, value, corruptChecksum);

        public static byte[] BuildText(string id, string cmd, string value) => FrameEncoder.Build(id, cmd, value);

        /// <summary>Splits a received line "id;cmd;value;cs;" into fields; null if malformed.</summary>
        public static string[]? SplitText(string line)
        {
            string[] parts = line.TrimEnd('\r', '\n', '\0').Split(';');
            return parts.Length == 5 ? parts : null;
        }

        public const string SimInfoCommand = SimInfo.SimInfoCommand;

        public static byte[] BuildSimInfo(long t0Qpc, int rateHz, int axes, long qpcFrequency)
            => SimInfo.BuildSimInfo(t0Qpc, rateHz, axes, qpcFrequency);

        public static bool TryParseSimInfo(string value, out long t0Qpc, out int rateHz, out int axes, out long qpcFrequency)
            => SimInfo.TryParseSimInfo(value, out t0Qpc, out rateHz, out axes, out qpcFrequency);
    }
}
