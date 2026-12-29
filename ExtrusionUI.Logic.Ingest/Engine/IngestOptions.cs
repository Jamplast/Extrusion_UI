using System;
using System.Threading;

namespace ExtrusionUI.Logic.Ingest.Engine
{
    /// <summary>Tuning knobs for <see cref="IngestEngine"/>. Read once at construction.</summary>
    public sealed class IngestOptions
    {
        /// <summary>Samples (16 B each). Rounded up to a power of two. 1M = 64 s at 8000 samples/s.</summary>
        public int RingCapacity { get; set; } = 1 << 20;
        public int SplitterCapacity { get; set; } = 256 * 1024;
        public int MaxLineBytes { get; set; } = 1024;
        public ThreadPriority ReaderPriority { get; set; } = ThreadPriority.AboveNormal;
        public int ReconnectInitialDelayMs { get; set; } = 250;
        public int ReconnectMaxDelayMs { get; set; } = 5000;
        /// <summary>Max samples handed to IIngestConsumer.OnDiameterBatch per call.</summary>
        public int ConsumerBatchSize { get; set; } = 4096;
        /// <summary>Frames queued for the writer (incl. while disconnected); oldest dropped beyond this.</summary>
        public int MaxPendingSends { get; set; } = 256;
        /// <summary>Non-diameter frames waiting for the consumer; newest dropped beyond this.</summary>
        public int MaxPendingCommands { get; set; } = 4096;
        /// <summary>How long Stop() waits for each thread to exit.</summary>
        public int StopJoinTimeoutMs { get; set; } = 2000;
        /// <summary>Diagnostics sink. The engine rate-limits its own messages (max 1/s per category). Called on engine threads.</summary>
        public Action<string>? Log { get; set; }
        /// <summary>Prefix for thread names.</summary>
        public string Name { get; set; } = "ingest";
    }
}
