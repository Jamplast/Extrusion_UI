using System;

namespace ExtrusionUI.Logic.SerialCommunications
{
    /// <summary>
    /// Startup switches for the serial read path (set by the bootstrapper from command-line args
    /// before any service is resolved). No data is generated inside the app: simulation is the
    /// external ExtrusionUI.Simulator process, reached over a virtual COM pair or TCP loopback.
    ///
    ///   --source tcp:HOST:PORT     read from "ExtrusionUI.Simulator --tcp PORT" instead of COM ports
    ///   --ingest-ring 8192         sample ring capacity (bigger = fewer drops, more display lag)
    ///   --legacy-ingest            original SerialPort/LineSplitter read path
    ///   --legacy-plot              original per-sample plot storage (HashSet + ResizableArray per plot)
    ///   --ui-fps 20                display tick rate (text + realtime plot); historical plot redraws once a second
    ///   --plot scottplot|zedgraph  chart library (default scottplot; --legacy-plot implies zedgraph)
    ///   --plot-host forms|wpf      ScottPlot control: forms (WindowsFormsHost, cheapest over RDP) or wpf
    /// </summary>
    public static class IngestSettings
    {
        /// <summary>Port name auto-detect lists for the TCP source.</summary>
        public const string TcpPortName = "TCP";

        public static bool UseLegacyIngest { get; set; }

        /// <summary>Plots store points themselves (legacy) instead of rendering from the shared CaptureStore.</summary>
        public static bool UseLegacyPlot { get; set; }
        public static string TcpHost { get; set; }
        public static int TcpPort { get; set; }

        /// <summary>
        /// Samples the ring may hold before new ones are dropped. Real-time first: a small ring
        /// bounds display latency (8192 samples ~ 1 s of 4 kHz x 2 at full consumer speed)
        /// instead of letting it grow without limit when plots fall behind. Drops are counted.
        /// </summary>
        public static int RingCapacity { get; set; } = 1 << 13;

        /// <summary>Display tick rate for the diameter text and realtime plot (capture-store mode).</summary>
        public static int UiFps { get; set; } = 20;

        /// <summary>Charts drawn with ScottPlot 5 (default) instead of ZedGraph. Legacy plot storage always uses ZedGraph.</summary>
        public static bool UseScottPlot { get => _scottPlot && !UseLegacyPlot; set => _scottPlot = value; }
        private static bool _scottPlot = true;

        /// <summary>ScottPlot WinForms control inside WindowsFormsHost (true, cheapest under RDP/software WPF) or the WPF control.</summary>
        public static bool ScottPlotFormsHost { get; set; } = true;

        public static bool UsesTcp => TcpHost != null;

        public static void Parse(string[] args)
        {
            if (args == null) return;
            for (int i = 0; i < args.Length; i++)
            {
                string next = i + 1 < args.Length ? args[i + 1] : null;
                switch (args[i].ToLowerInvariant())
                {
                    case "--source":
                        if (next != null && next.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
                        {
                            string[] hp = next.Substring(4).Split(':');
                            if (hp.Length == 2 && int.TryParse(hp[1], out int port)) { TcpHost = hp[0]; TcpPort = port; }
                            i++;
                        }
                        break;
                    case "--ingest-ring":
                        if (int.TryParse(next, out int ring) && ring >= 1024) { RingCapacity = ring; i++; }
                        break;
                    case "--plot":
                        if (next != null) { _scottPlot = !next.Equals("zedgraph", StringComparison.OrdinalIgnoreCase); i++; }
                        break;
                    case "--plot-host":
                        if (next != null) { ScottPlotFormsHost = !next.Equals("wpf", StringComparison.OrdinalIgnoreCase); i++; }
                        break;
                    case "--ui-fps":
                        if (int.TryParse(next, out int fps) && fps >= 1 && fps <= 120) { UiFps = fps; i++; }
                        break;
                    case "--legacy-plot":
                        UseLegacyPlot = true;
                        break;
                    case "--legacy-ingest":
                        UseLegacyIngest = true;
                        break;
                }
            }
        }

        public static string Describe() =>
            UseLegacyIngest ? "legacy ingest"
            : UsesTcp ? $"ingest engine, tcp {TcpHost}:{TcpPort}"
            : "ingest engine, serial";
    }
}
