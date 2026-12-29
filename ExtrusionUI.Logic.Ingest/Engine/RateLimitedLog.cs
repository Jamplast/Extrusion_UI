using System;
using System.Diagnostics;
using System.Threading;

namespace ExtrusionUI.Logic.Ingest.Engine
{
    internal enum LogCategory
    {
        Connection,
        RingFull,
        Checksum,
        Malformed,
        Reader,
        Consumer,
        Writer,
        CommandQueueFull,
        Count, // sentinel
    }

    /// <summary>
    /// At most one message per category per interval; the rest are counted and reported as
    /// "(+N suppressed)" with the next message that gets through. Thread-safe, allocation free when
    /// a message is suppressed (callers check <see cref="ShouldLog"/> before formatting).
    /// </summary>
    internal sealed class RateLimitedLog
    {
        private readonly Action<string>? _sink;
        private readonly string _prefix;
        private readonly long _intervalTicks;
        private readonly long[] _lastQpc = new long[(int)LogCategory.Count];
        private readonly long[] _suppressed = new long[(int)LogCategory.Count];

        public RateLimitedLog(Action<string>? sink, string prefix, TimeSpan interval)
        {
            _sink = sink;
            _prefix = prefix;
            _intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
            // Start "long ago" so the first message of each category always passes.
            for (int i = 0; i < _lastQpc.Length; i++) _lastQpc[i] = long.MinValue / 2;
        }

        public bool Enabled => _sink != null;

        /// <summary>True if a message in this category may be emitted now (and claims the slot).</summary>
        public bool ShouldLog(LogCategory c)
        {
            if (_sink == null) return false;
            int i = (int)c;
            long now = Stopwatch.GetTimestamp();
            long last = Volatile.Read(ref _lastQpc[i]);
            // CAS so that two threads racing in the same instant emit only one message.
            if (now - last >= _intervalTicks && Interlocked.CompareExchange(ref _lastQpc[i], now, last) == last)
                return true;
            Interlocked.Increment(ref _suppressed[i]);
            return false;
        }

        /// <summary>Emit unconditionally (call after ShouldLog returned true, or for rare events).</summary>
        public void Write(LogCategory c, string message)
        {
            if (_sink == null) return;
            long sup = Interlocked.Exchange(ref _suppressed[(int)c], 0);
            string text = sup > 0 ? $"[{_prefix}] {message} (+{sup} suppressed)" : $"[{_prefix}] {message}";
            try { _sink(text); }
            catch { /* a broken log sink must never take an engine thread down */ }
        }

        public void TryWrite(LogCategory c, string message)
        {
            if (ShouldLog(c)) Write(c, message);
        }
    }
}
