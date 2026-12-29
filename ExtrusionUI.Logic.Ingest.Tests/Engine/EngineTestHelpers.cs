using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Framing;

namespace ExtrusionUI.Logic.Ingest.Tests.Engine
{
    /// <summary>
    /// Scripted IByteSource. Steps are consumed by Read in order; more can be added while running.
    /// When no step is queued, Read blocks until one arrives or the source is closed (returns 0).
    /// </summary>
    internal sealed class ScriptedSource : IByteSource
    {
        private abstract record Step;
        private sealed record DataStep(byte[] Bytes) : Step;
        private sealed record DisconnectStep : Step;
        private sealed record ThrowStep(Exception Ex) : Step;

        private readonly object _lock = new();
        private readonly Queue<Step> _steps = new();
        private byte[]? _partial;
        private int _partialOffset;
        private volatile bool _open;

        public string Name => "scripted";
        public bool IsOpen => _open;
        public int OpenCount;
        public int CloseCount;
        /// <summary>While reset, Open() throws IOException (simulates an unplugged device).</summary>
        public readonly ManualResetEventSlim AllowOpen = new(true);
        public readonly ConcurrentQueue<byte[]> Written = new();
        /// <summary>Number of upcoming Write calls that throw TimeoutException.</summary>
        public int WriteTimeouts;
        public int MaxChunk = int.MaxValue;

        public void Data(byte[] bytes) { lock (_lock) { _steps.Enqueue(new DataStep(bytes)); Monitor.PulseAll(_lock); } }
        public void Disconnect() { lock (_lock) { _steps.Enqueue(new DisconnectStep()); Monitor.PulseAll(_lock); } }
        public void Throw(Exception e) { lock (_lock) { _steps.Enqueue(new ThrowStep(e)); Monitor.PulseAll(_lock); } }

        public void Open()
        {
            if (!AllowOpen.IsSet) throw new IOException("device not present");
            Interlocked.Increment(ref OpenCount);
            lock (_lock) { _open = true; }
        }

        public void Close()
        {
            lock (_lock)
            {
                if (_open) Interlocked.Increment(ref CloseCount);
                _open = false;
                Monitor.PulseAll(_lock);
            }
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (_lock)
            {
                while (true)
                {
                    if (!_open) return 0;
                    if (_partial != null)
                    {
                        int n = Math.Min(Math.Min(count, MaxChunk), _partial.Length - _partialOffset);
                        Buffer.BlockCopy(_partial, _partialOffset, buffer, offset, n);
                        _partialOffset += n;
                        if (_partialOffset == _partial.Length) _partial = null;
                        return n;
                    }
                    if (_steps.Count == 0) { Monitor.Wait(_lock); continue; }
                    Step s = _steps.Dequeue();
                    switch (s)
                    {
                        case DataStep d:
                            _partial = d.Bytes;
                            _partialOffset = 0;
                            continue;
                        case DisconnectStep:
                            return 0;
                        case ThrowStep t:
                            throw t.Ex;
                    }
                }
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            if (!_open) throw new InvalidOperationException("closed");
            if (Interlocked.Decrement(ref WriteTimeouts) >= 0) throw new TimeoutException("write timed out");
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Written.Enqueue(copy);
        }

        public long TransportBacklogBytes => -1;
        public void Dispose() => Close();
    }

    internal sealed class CollectingConsumer : IIngestConsumer
    {
        private readonly object _lock = new();
        public readonly List<DiameterSample> Samples = new();
        public readonly ConcurrentQueue<DeviceCommand> Commands = new();
        public int Batches;
        /// <summary>Called inside OnDiameterBatch before recording (sleep/throw injection).</summary>
        public Action<int>? OnBatch;

        public int Count { get { lock (_lock) return Samples.Count; } }

        public DiameterSample[] Snapshot() { lock (_lock) return Samples.ToArray(); }

        public void OnDiameterBatch(ReadOnlySpan<DiameterSample> samples)
        {
            int b = Interlocked.Increment(ref Batches);
            OnBatch?.Invoke(b);
            lock (_lock)
                foreach (var s in samples) Samples.Add(s);
        }

        public void OnCommand(in DeviceCommand command) => Commands.Enqueue(command);
    }

    internal static class TestFrames
    {
        /// <summary>Frames X0,Y0,X1,Y1,... with raw = startRaw + index (index counts frames).</summary>
        public static byte[] Diameters(int frames, int startRaw = 10000)
        {
            var buf = new byte[frames * FrameEncoder.MaxDiameterFrameBytes];
            int p = 0;
            for (int i = 0; i < frames; i++)
                p += FrameEncoder.WriteInt(buf.AsSpan(p), (i & 1) == 0 ? FrameEncoder.PrefixX : FrameEncoder.PrefixY, startRaw + i);
            Array.Resize(ref buf, p);
            return buf;
        }

        public static bool WaitUntil(Func<bool> cond, int timeoutMs = 5000)
        {
            var sw = Stopwatch.StartNew();
            while (!cond())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) return false;
                Thread.Sleep(2);
            }
            return true;
        }
    }
}
