using System;
using System.Collections.Generic;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// Runtime-only overrides from the command line (top configuration layer, never saved):
    ///
    ///   --plc HOST[:PORT]   PLC endpoint for this session
    ///   --plc off           machine link disabled for this session (no capture start/stop from the machine)
    ///   --traverse-settings Settings "Traverse" tab and its serial Get/Set commands (old path; off by default)
    /// </summary>
    public static class CommandLineOverrides
    {
        /// <summary>True when <paramref name="args"/> contains --traverse-settings (case-insensitive).</summary>
        public static bool ParseTraverseSettings(string[] args)
        {
            if (args == null) return false;
            foreach (string a in args)
                if (string.Equals(a, "--traverse-settings", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>MachineLink keys set by <paramref name="args"/> (empty when none) and a readable description (null when none).</summary>
        public static IReadOnlyDictionary<string, string> ParseMachineLink(string[] args, out string description)
        {
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            description = null;
            if (args == null) return keys;

            for (int i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], "--plc", StringComparison.OrdinalIgnoreCase)) continue;
                string next = i + 1 < args.Length ? args[i + 1] : null;
                if (string.IsNullOrWhiteSpace(next)) continue;
                i++;

                keys.Clear();
                description = "--plc " + next;
                if (next.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    keys["Enabled"] = "false";
                    continue;
                }

                keys["Enabled"] = "true";
                int colon = next.LastIndexOf(':');
                if (colon > 0 && int.TryParse(next.Substring(colon + 1), out int port) && port > 0 && port <= 65535)
                {
                    keys["Host"] = next.Substring(0, colon);
                    keys["Port"] = port.ToString();
                }
                else
                {
                    keys["Host"] = next;
                }
            }
            return keys;
        }
    }
}
