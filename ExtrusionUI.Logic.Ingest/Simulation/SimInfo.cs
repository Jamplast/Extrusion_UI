using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Simulation
{
    /// <summary>
    /// Info frame the simulator sends once before data so a receiver can rebuild the send schedule:
    /// sample k of each axis is due at T0 + k * QpcFrequency / RateHz (same-machine QPC).
    /// Wire: "100;SimInfo;&lt;t0&gt;_&lt;rate&gt;_&lt;axes&gt;_&lt;freq&gt;;&lt;cs&gt;;\r\n".
    /// </summary>
    public static class SimInfo
    {
        public const string SimInfoCommand = "SimInfo";
        public const string SimInfoDeviceId = "100";

        public static byte[] BuildSimInfo(long t0Qpc, int rateHz, int axes, long qpcFrequency)
            => FrameEncoder.Build(SimInfoDeviceId, SimInfoCommand, $"{t0Qpc}_{rateHz}_{axes}_{qpcFrequency}");

        public static bool TryParseSimInfo(string value, out long t0Qpc, out int rateHz, out int axes, out long qpcFrequency)
        {
            t0Qpc = 0; rateHz = 0; axes = 0; qpcFrequency = 0;
            string[] p = value.Split('_');
            return p.Length == 4
                && long.TryParse(p[0], out t0Qpc)
                && int.TryParse(p[1], out rateHz)
                && int.TryParse(p[2], out axes)
                && long.TryParse(p[3], out qpcFrequency);
        }
    }
}
