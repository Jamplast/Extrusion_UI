using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ExtrusionUI.Logic.Ingest.Engine
{
    /// <summary>
    /// Lock-free bounded single-producer / single-consumer ring.
    /// Exactly ONE thread may call the producer methods (TryWrite/TryWriteBatch) and exactly ONE
    /// thread the consumer method (ReadBatch). Count/Capacity are safe from any thread.
    /// No allocation after construction.
    /// </summary>
    /// <remarks>
    /// Positions are monotonically increasing 64-bit counters (never wrapped), slot = pos &amp; mask.
    /// At 8000 items/s a long overflows after ~36 million years, so no wrap handling is needed, and
    /// "full" vs "empty" is unambiguous (tail - head == capacity vs 0) without wasting a slot.
    /// </remarks>
    public sealed class SpscRing<T> where T : struct
    {
        private readonly T[] _buffer;
        private readonly long _mask;
        private readonly int _capacity;

        // All mutable indices live in one explicit-layout struct so we control the spacing. The CLR
        // may reorder fields of a class, but not the fields inside an explicit-layout struct.
        private SpscIndices _ix;

        /// <summary>Capacity is rounded up to the next power of two (min 2).</summary>
        public SpscRing(int capacity)
        {
            if (capacity < 1 || capacity > (1 << 30)) throw new ArgumentOutOfRangeException(nameof(capacity));
            int cap = 2;
            while (cap < capacity) cap <<= 1;
            _capacity = cap;
            _mask = cap - 1;
            _buffer = new T[cap];
        }

        public int Capacity => _capacity;

        /// <summary>Approximate number of items waiting (exact when called by producer or consumer).</summary>
        public int Count
        {
            get
            {
                // Read head first: tail only grows, so tail - head can only be over-estimated, never
                // negative; clamp anyway because the two reads are not atomic together.
                long head = Volatile.Read(ref _ix.Head);
                long tail = Volatile.Read(ref _ix.Tail);
                long n = tail - head;
                return n < 0 ? 0 : n > _capacity ? _capacity : (int)n;
            }
        }

        /// <summary>Producer only. Returns false (and writes nothing) when full. Never blocks.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryWrite(in T item)
        {
            // Tail is only ever written by this (producer) thread, so a plain read is exact.
            long tail = _ix.Tail;
            if (tail - _ix.CachedHead >= _capacity)
            {
                // Cached head says "full": refresh it from the consumer's cache line. Doing this only
                // when the cache looks full keeps the consumer's line out of the producer's cache on
                // the common path (the main point of the cached-index trick).
                _ix.CachedHead = Volatile.Read(ref _ix.Head);
                if (tail - _ix.CachedHead >= _capacity) return false;
            }

            // Skip the bounds check: index is masked, so it is always in range.
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_buffer), (nint)(tail & _mask)) = item;

            // Release store: the item write above becomes visible before the new tail.
            Volatile.Write(ref _ix.Tail, tail + 1);
            return true;
        }

        /// <summary>Producer only. Writes as many items as fit; returns how many were written.</summary>
        public int TryWriteBatch(ReadOnlySpan<T> items)
        {
            if (items.IsEmpty) return 0;
            long tail = _ix.Tail;
            long free = _capacity - (tail - _ix.CachedHead);
            if (free < items.Length)
            {
                _ix.CachedHead = Volatile.Read(ref _ix.Head);
                free = _capacity - (tail - _ix.CachedHead);
                if (free <= 0) return 0;
            }
            int n = (int)Math.Min(free, items.Length);
            int start = (int)(tail & _mask);
            int first = Math.Min(n, _capacity - start);
            items.Slice(0, first).CopyTo(new Span<T>(_buffer, start, first));
            if (first < n) items.Slice(first, n - first).CopyTo(new Span<T>(_buffer, 0, n - first));
            Volatile.Write(ref _ix.Tail, tail + n);
            return n;
        }

        /// <summary>Consumer only. Copies up to dst.Length items, oldest first; returns how many.</summary>
        public int ReadBatch(Span<T> dst)
        {
            if (dst.IsEmpty) return 0;
            // Head is only written by this (consumer) thread.
            long head = _ix.Head;
            long avail = _ix.CachedTail - head;
            if (avail < dst.Length)
            {
                // Acquire load: pairs with the producer's release store of Tail, so every slot below
                // the observed tail is fully written.
                _ix.CachedTail = Volatile.Read(ref _ix.Tail);
                avail = _ix.CachedTail - head;
                if (avail <= 0) return 0;
            }
            int n = (int)Math.Min(avail, dst.Length);
            int start = (int)(head & _mask);
            int first = Math.Min(n, _capacity - start);
            new ReadOnlySpan<T>(_buffer, start, first).CopyTo(dst);
            if (first < n) new ReadOnlySpan<T>(_buffer, 0, n - first).CopyTo(dst.Slice(first));

            // Release store: the copies above complete before the producer may reuse these slots.
            Volatile.Write(ref _ix.Head, head + n);
            return n;
        }
    }

    /// <summary>
    /// Indices of <see cref="SpscRing{T}"/>. Declared outside the generic class because the CLR
    /// refuses explicit layout on generic types (a nested type of a generic class is generic too).
    /// Producer-owned (Tail, CachedHead) and consumer-owned (Head, CachedTail) fields are 128 bytes
    /// apart and 128 bytes from either end. 128 rather than 64 because Intel's adjacent-line
    /// prefetcher pulls cache lines in pairs, which would re-create false sharing at 64.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 384)]
    internal struct SpscIndices
    {
        [FieldOffset(128)] public long Tail;        // written by producer
        [FieldOffset(136)] public long CachedHead;  // producer-private copy of Head
        [FieldOffset(256)] public long Head;        // written by consumer
        [FieldOffset(264)] public long CachedTail;  // consumer-private copy of Tail
    }
}
