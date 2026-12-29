# Phase 0 baseline: legacy pipeline (2026-12-15)

Code under test: branch `45mm_Extruder_net8_upgrade` @ `c3844d5`, unmodified. Runtime .NET 8.0.30, workstation concurrent GC.
Machine: i7-11850H (8C/16T), 64 GB, Windows 11 (10.0.26300).
Signal: 1.75 mm nominal, noise σ 4 µm, 10 µm sine; frames `3;d1;<raw>;<cs>;\r\n` (~16.8 B each).
Tools and method: see [README.md](README.md). End-to-end runs use the simulator over TCP loopback, so generator CPU is not counted.

## End-to-end (harness, real legacy code)

| Run | Throughput (arrived ÷ sent) | Result | Peak splitter backlog | CPU (1 core = 100%) | Alloc | GC pause | Gen2 GCs |
|---|---|---|---|---|---|---|---|
| 250 Hz/axis, 1 ms batches | 50% | lag > 30 s after 57 s | 251 KB | 12% | 77 MB/s | 1.6 s | 1,115 |
| 500 Hz/axis, 1 ms batches | 50% | lag > 30 s after 56 s | 497 KB | 26% | 291 MB/s | 3.5 s | 3,755 |
| 1 kHz/axis, 1 ms batches | 31% | lag > 30 s after 41 s | 1.0 MB | 47% | 687 MB/s | 3.5 s | 5,047 |
| 2 kHz/axis, 1 ms batches | 15% | lag > 30 s after 32 s | 2.0 MB | 67% | 1.2 GB/s | 3.4 s | 5,825 |
| **4 kHz/axis, 1 ms batches** | **3.7%** | **lag > 120 s after 2:01** | 15.9 MB | 106% (reader thread 73%) | 3.2 GB/s | 7.5 s | 13,681 |
| 4 kHz/axis, 1 write per frame | 7.8% | lag > 120 s after 2:07 | 15.8 MB | 95% | 3.4 GB/s | 8.0 s | 9,347 |

At 4 kHz the display p50 latency was 31 s, and p99 reached 120 s (the cut-off). UI thread load stayed low (3–5%). The UI is not the bottleneck today, because the pipeline in front of it is starved.

## Root causes, measured

### 1. LineSplitter returns one line per read, so the backlog can never drain
The app calls the splitter once per `BeginRead` completion, and each call returns one line. Reads only complete when new bytes arrive, so lines are drained at the *arrival-event* rate, not the line rate.
- Whenever a read carries more than one line, the rest are queued for good. X and Y frames sent in one firmware write is enough to cause this, which is why throughput is **exactly 50% at 250–500 Hz**.
- After a hiccup such as a GC pause, the app **can never catch up**. It needs more reads than there are arrival events.

### 2. Each splitter call copies the whole backlog twice
`ConcatArray` and `newLeftover` allocate and copy the entire backlog on every call. Past 85 KB those arrays land on the large object heap, which forces a Gen2 GC.

| Backlog | Cost per 8 lines (BenchmarkDotNet) | Allocated per 8 lines |
|---|---|---|
| 0 | 0.88 µs | 1.9 KB |
| 64 KB | 101 µs | 1.1 MB |
| 1 MB | 3.5 ms | 17 MB (Gen2) |
| 4 MB | 22.4 ms | 69 MB (Gen2) |

Cost grows 25,000× with backlog. That feedback loop is why lag grows faster the further behind the app falls. `Buffer.BlockCopy` versus `Array.Copy` makes no measurable difference here; the problem is *what* is copied, not *how*.

### 3. The real-time graph rescans and re-copies its 5 s window on every sample
`ZedGraphUserControl.AddDataPointX` on the real-time model walks the window backwards and copies it into two new `ResizableArray`s, then rebuilds the `FilteredPointList` and curve.

| Window | Cost per sample | Allocated per sample |
|---|---|---|
| 4,000 pts (1 s @ 4 kHz) | 50 µs | 135 KB |
| 20,000 pts (5 s @ 4 kHz) | **304 µs** | **1.0 MB** |

At 4 kHz × 2 axes that is about **2.4 cores and 8 GB/s of allocation** for the real-time graph alone. The budget is 125 µs per sample on one thread. **So fixing the splitter alone will not make legacy real time; plotting is the next wall.**

### 4. Other per-sample costs (flat in N, acceptable but add up)
| Operation | Cost | Alloc |
|---|---|---|
| `OnDataReceived` d1 frame (strings, split, checksum, parse, format) | 0.87 µs | 920 B |
| other commands (reflection dispatch) | 1.16 µs | 1.5 KB |
| historical `AddDataPointX` | 14 µs | 3.7 KB |
| historical refresh (AxisChange + Draw), any N | ~9 ms | 2.4 MB |

The historical draw is already decimated by `FilteredPointList`, so render cost stays flat with N. The 14 µs add is the real cost: 112 ms per second at 8 kHz.

### 5. Stop Capture freezes the UI to write the CSV
`SaveHistoricalData` builds the whole CSV in a `StringBuilder` on the UI thread.

| Points | Time | Allocated |
|---|---|---|
| 100 k | 69 ms | 27 MB |
| 1 M | 650 ms | 275 MB |
| 4 M (≈ 8-min spool, both axes) | **2.6 s** | **1.1 GB** |

Memory also grows without bound. Each point is a `DataListXY` object plus a HashSet entry, and is stored **twice** (historical and real-time controls both keep full copies). X and Y share one HashSet, so the CSV interleaves them unlabeled.

## Correctness observations from the runs
- ZedGraph is mutated on the reader thread while the UI thread draws, giving occasional render exceptions (1 in 5 of the runs). In the app this is a red-X paint error or a swallowed AxisChange failure.
- No read-loop deaths or dispatcher crashes in these runs. The harness starts capture only after the first diameter arrives. If capture starts before any data, `UpdateHighsAndLows` throws on every sample: inside `d1`/`d2` the exception is swallowed, so highs/lows silently never update.

## What this means for the rewrite (targets for Phase 1–4)
| Metric | Legacy @ 4 kHz × 2 | Target |
|---|---|---|
| Throughput | 3.7% | 100%, flat for 24 h |
| Parse latency p99 | > 120 s (unbounded) | < 5 ms |
| Display latency p99 | > 120 s | < 50 ms (one render tick + one frame) |
| Splitter cost | O(backlog) per line | O(bytes), 0 alloc |
| Real-time plot cost per sample | 304 µs, 1 MB | < 1 µs append, render on tick |
| Allocation | 3.2 GB/s | < 1 MB/s steady state |
| Gen2 GCs | ~110/s | ~0 during capture |
| Stop Capture UI block | 2.6 s @ 4 M pts | < 50 ms (streamed during capture) |
| Memory | unbounded, 2 copies, ~65 B/pt | bounded (ring + pyramid), raw to disk |

## Open question for real hardware
The harness says legacy cannot sustain even 250 Hz with X and Y in one write. If the real app "mostly works", then either:
- the device sends far fewer frames than 4 kHz per axis, or
- reads complete per frame **and** the app shows data increasingly late.

The debug panel's `SerialBufferSize` / largest-size counters on a real machine will tell which. If they climb during a spool, it is the second case.
