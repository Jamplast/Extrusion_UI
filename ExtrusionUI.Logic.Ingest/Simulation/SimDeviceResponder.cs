using System;
using System.Collections.Concurrent;
using System.Text;
using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Simulation
{
    /// <summary>
    /// Answers app commands like the firmware does, so auto-detect and settings work against a
    /// simulated device: GetHardwareID -> "&lt;id&gt;;HardwareID;&lt;id&gt;", Get&lt;Key&gt; -> "&lt;id&gt;;&lt;Key&gt;;&lt;value&gt;",
    /// Set&lt;Key&gt; -> stores and echoes "&lt;id&gt;;&lt;Key&gt;;&lt;value&gt;". Anything else gets no reply.
    /// Incoming checksums are not verified (the simulator never did).
    /// Feed() is for a single writer thread; HandleLine/settings are thread-safe.
    /// </summary>
    public sealed class SimDeviceResponder
    {
        private readonly ConcurrentDictionary<string, string> _settings = new(StringComparer.Ordinal);
        private readonly StringBuilder _line = new();

        public SimDeviceResponder(string deviceId = "3")
        {
            DeviceId = deviceId;
            SeedSettings();
        }

        public string DeviceId { get; }

        public ConcurrentDictionary<string, string> Settings => _settings;

        /// <summary>
        /// Accumulates raw bytes written by the app; for each complete line ('\n'), calls
        /// onLine(line, replyOrNull). Returns the number of complete lines handled.
        /// </summary>
        public int Feed(byte[] buffer, int offset, int count, Action<string, byte[]?> onLine)
        {
            int lines = 0;
            for (int i = offset; i < offset + count; i++)
            {
                char c = (char)buffer[i];
                if (c == '\n')
                {
                    string line = _line.ToString();
                    _line.Clear();
                    onLine(line, HandleLine(line));
                    lines++;
                }
                else _line.Append(c);
            }
            return lines;
        }

        /// <summary>Returns the reply frame for one received line (without '\n'), or null.</summary>
        public byte[]? HandleLine(string line)
        {
            string[] f = line.TrimEnd('\r', '\n', '\0').Split(';');
            if (f.Length != 5) return null;
            string cmd = f[1];

            if (cmd == "GetHardwareID")
                return FrameEncoder.Build(DeviceId, "HardwareID", DeviceId);
            if (cmd.StartsWith("Get", StringComparison.Ordinal))
            {
                string key = cmd.Substring(3);
                return FrameEncoder.Build(DeviceId, key, _settings.GetOrAdd(key, "0"));
            }
            if (cmd.StartsWith("Set", StringComparison.Ordinal))
            {
                string key = cmd.Substring(3);
                _settings[key] = f[2];
                return FrameEncoder.Build(DeviceId, key, f[2]);
            }
            return null;
        }

        private void SeedSettings()
        {
            _settings["FilamentNominalDiameter"] = "1.75";
            _settings["FilamentUpperLimit"] = "1.80";
            _settings["FilamentLowerLimit"] = "1.70";
            _settings["TraverseHomeOffset"] = "10.0";
            _settings["SpoolWidth"] = "60.0";
            _settings["TraverseLeadWidth"] = "2.0";
            _settings["TraverseRPM"] = "30";
            _settings["TraverseLeadRPM"] = "10";
            _settings["TraverseStartPosition"] = "0";
        }
    }
}
