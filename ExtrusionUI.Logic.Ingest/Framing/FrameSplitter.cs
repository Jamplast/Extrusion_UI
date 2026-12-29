using System;

namespace ExtrusionUI.Logic.Ingest.Framing
{
    /// <summary>
    /// Fixed-size, allocation-free '\n' line splitter. Replaces SerialService.LineSplitter, which returned
    /// one line per read and copied the whole backlog twice per call (see perf/BASELINE.md).
    ///
    /// Usage (single reader thread, not thread safe):
    ///   n = source.Read(splitter.Buffer, splitter.WriteOffset, splitter.FreeBytes);
    ///   splitter.Commit(n, Stopwatch.GetTimestamp(), ref sink);
    ///
    /// Invariants:
    ///   - Bytes [0, WriteOffset) are the unterminated tail of the stream and contain no '\n'.
    ///   - After every Commit, WriteOffset &lt;= maxLineBytes, so FreeBytes &gt;= capacity - maxLineBytes.
    ///   - The buffer never grows. A line longer than maxLineBytes is reported once via OnMalformed and
    ///     dropped; the splitter resynchronises at the next '\n'. This happens identically whether the
    ///     over-long line arrived in one read or many, so results do not depend on read fragmentation.
    /// </summary>
    public sealed class FrameSplitter
    {
        private readonly byte[] _buffer;
        private readonly int _maxLineBytes;
        private int _writeOffset;
        // True after an over-long partial line was dropped: discard input up to and including the next '\n'.
        private bool _discarding;

        public FrameSplitter(int capacity = 256 * 1024, int maxLineBytes = 1024)
        {
            if (maxLineBytes < 1)
                throw new ArgumentOutOfRangeException(nameof(maxLineBytes), "maxLineBytes must be >= 1.");
            if (capacity <= maxLineBytes)
                throw new ArgumentOutOfRangeException(nameof(capacity), "capacity must be greater than maxLineBytes.");
            _buffer = new byte[capacity];
            _maxLineBytes = maxLineBytes;
        }

        /// <summary>The transport reads directly into this array at <see cref="WriteOffset"/> (no extra copy).</summary>
        public byte[] Buffer => _buffer;

        public int WriteOffset => _writeOffset;

        public int FreeBytes => _buffer.Length - _writeOffset;

        /// <summary>Unterminated bytes currently held (0 while discarding an over-long line).</summary>
        public int PendingBytes => _writeOffset;

        public int MaxLineBytes => _maxLineBytes;

        /// <summary>
        /// Accepts <paramref name="bytesWritten"/> new bytes written at <see cref="WriteOffset"/>, hands EVERY
        /// complete line to <see cref="FrameParser.Parse{TSink}"/> (without the '\n'), then moves the trailing
        /// partial line to the front of the buffer. Returns the number of '\n'-terminated lines consumed
        /// (including empty and over-long ones). O(bytes), allocation free.
        /// </summary>
        public int Commit<TSink>(int bytesWritten, long arrivalQpc, ref TSink sink) where TSink : struct, IFrameSink
        {
            byte[] buf = _buffer;
            int pending = _writeOffset;
            // Unsigned compare rejects negative values and overruns in one branch.
            if ((uint)bytesWritten > (uint)(buf.Length - pending))
                throw new ArgumentOutOfRangeException(nameof(bytesWritten));

            int end = pending + bytesWritten;
            int start = 0;          // start of the current (not yet terminated) line
            int searchFrom = pending; // pending bytes are known to hold no '\n': only scan the new ones
            int maxLine = _maxLineBytes;
            int lines = 0;

            if (_discarding)
            {
                // pending == 0 here (dropped when discarding began), so searchFrom == 0.
                int nl = new ReadOnlySpan<byte>(buf, searchFrom, end - searchFrom).IndexOf((byte)'\n');
                if (nl < 0)
                {
                    _writeOffset = 0;
                    return 0;
                }
                start = searchFrom = searchFrom + nl + 1;
                _discarding = false;
            }

            while (true)
            {
                // Vectorized search across everything still unscanned; for typical 17-byte frames the hit
                // lands in the first vector, so this is one compare per line.
                int nl = new ReadOnlySpan<byte>(buf, searchFrom, end - searchFrom).IndexOf((byte)'\n');
                if (nl < 0)
                    break;
                int lineEnd = searchFrom + nl;
                int len = lineEnd - start;
                var line = new ReadOnlySpan<byte>(buf, start, len);
                // Complete lines longer than the limit are rejected too, so the outcome is the same as when
                // the same line arrives in pieces and trips the partial-line limit below.
                if (len <= maxLine)
                    FrameParser.Parse(line, arrivalQpc, ref sink);
                else
                    sink.OnMalformed(line);
                lines++;
                start = searchFrom = lineEnd + 1;
            }

            int remaining = end - start;
            if (remaining > maxLine)
            {
                sink.OnMalformed(new ReadOnlySpan<byte>(buf, start, remaining));
                _discarding = true;
                _writeOffset = 0;
            }
            else
            {
                // The only copy per Commit: the partial tail (<= maxLineBytes) moves to the front.
                // Span.CopyTo is memmove, so the overlapping ranges are safe.
                if (start != 0 && remaining != 0)
                    new ReadOnlySpan<byte>(buf, start, remaining).CopyTo(buf);
                _writeOffset = remaining;
            }
            return lines;
        }

        /// <summary>Drops pending bytes and any discard state (used after a reconnect).</summary>
        public void Reset()
        {
            _writeOffset = 0;
            _discarding = false;
        }
    }
}
