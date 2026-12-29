using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using ExtrusionUI.Infrastructure.Capture;

// Compressed soak: simulated clock, real CaptureStore, concurrent "UI" reader at 20 fps.
internal static class Program
{
    private static int Main(string[] args)
    {
        double hours = 24;
        int rate = 4000;            // samples/s per axis
        int pixels = 1920;
        string dir = Path.Combine(Path.GetTempPath(), "extrusionui-capturesoak");
        bool export = true, keep = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-hours": hours = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "-rate": rate = int.Parse(args[++i]); break;
                case "-dir": dir = args[++i]; break;
                case "-noexport": export = false; break;
                case "-keep": keep = true; break;
            }
        }

        Directory.CreateDirectory(dir);
        string spool = Path.Combine(dir, "soak.bin");
        string csv = Path.Combine(dir, "soak.csv");
        long perAxis = (long)(hours * 3600 * rate);
        double dt = 1.0 / 86400.0 / rate;                   // OADate step per sample
        double t0 = new DateTime(2026, 1, 1, 6, 0, 0).ToOADate();
        Console.WriteLine($"capture soak: {hours} h simulated, {rate} Hz x 2 axes = {perAxis * 2:N0} samples -> {spool}");
        Console.WriteLine("sim_h,wall_s,Msamples_per_s,private_mb,managed_mb,gen2,envelope_mb,levels,rt_render_us_avg,rt_render_us_max,hist_render_us_avg,hist_render_us_max,hist_points,spool_mb");

        var proc = Process.GetCurrentProcess();
        var store = new CaptureStore(spool);
        var stop = new ManualResetEventSlim();
        double simNow = t0;                                  // published by writer, read by reader (torn reads harmless)

        // Reader: mimic PrepareFrame for both plots every 50 ms.
        long rtN = 0, rtTicks = 0, rtMax = 0, hiN = 0, hiTicks = 0, hiMax = 0; int lastHistPts = 0;
        var reader = new Thread(() =>
        {
            var x = new double[pixels * 2 + 4]; var y = new double[pixels * 2 + 4];
            var sw = new Stopwatch();
            while (!stop.Wait(50))
            {
                double now = Volatile.Read(ref simNow);
                for (int a = 0; a < 2; a++)
                {
                    sw.Restart();
                    store.Realtime(a).Decimate(now - 5.0 / 86400, now, pixels, x, y);
                    long e = sw.ElapsedTicks; Interlocked.Add(ref rtTicks, e); Interlocked.Increment(ref rtN);
                    if (e > Volatile.Read(ref rtMax)) Volatile.Write(ref rtMax, e);

                    sw.Restart();
                    int n = store.Envelope(a).Decimate(t0, now, pixels, x, y);
                    e = sw.ElapsedTicks; Interlocked.Add(ref hiTicks, e); Interlocked.Increment(ref hiN);
                    if (e > Volatile.Read(ref hiMax)) Volatile.Write(ref hiMax, e);
                    lastHistPts = n;
                }
            }
        }) { IsBackground = true, Name = "reader" };
        reader.Start();

        var wall = Stopwatch.StartNew();
        long reportEvery = (long)rate * 3600;                // one simulated hour
        double lastWall = 0; long lastCount = 0;
        uint rng = 12345;
        for (long i = 0; i < perAxis; i++)
        {
            double t = t0 + i * dt;
            // 1.75 mm +/- noise, excursion every 20 s
            rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
            double noise = ((rng & 0xFFFF) / 65535.0 - 0.5) * 0.01;
            double exc = (i % (rate * 20L)) < rate / 10 ? 0.1 : 0.0;
            store.Add(0, t, 1.75 + noise + exc);
            store.Add(1, t, 1.75 - noise + exc);
            if ((i & 1023) == 0) Volatile.Write(ref simNow, t);

            if ((i + 1) % reportEvery == 0 || i + 1 == perAxis)
            {
                double w = wall.Elapsed.TotalSeconds;
                long cnt = store.SampleCount;
                proc.Refresh();
                long n1 = Interlocked.Exchange(ref rtN, 0), t1 = Interlocked.Exchange(ref rtTicks, 0), m1 = Interlocked.Exchange(ref rtMax, 0);
                long n2 = Interlocked.Exchange(ref hiN, 0), t2 = Interlocked.Exchange(ref hiTicks, 0), m2 = Interlocked.Exchange(ref hiMax, 0);
                double us = 1e6 / Stopwatch.Frequency;
                Console.WriteLine(string.Join(",",
                    ((i + 1) / (double)rate / 3600).ToString("0.00"),
                    w.ToString("0.0"),
                    ((cnt - lastCount) / (w - lastWall) / 1e6).ToString("0.00"),
                    proc.PrivateMemorySize64 / (1 << 20),
                    GC.GetTotalMemory(false) / (1 << 20),
                    GC.CollectionCount(2),
                    (store.Envelope(0).BytesUsed + store.Envelope(1).BytesUsed) / (1 << 20),
                    store.Envelope(0).LevelCount,
                    n1 == 0 ? 0 : (t1 * us / n1).ToString("0"),
                    (m1 * us).ToString("0"),
                    n2 == 0 ? 0 : (t2 * us / n2).ToString("0"),
                    (m2 * us).ToString("0"),
                    lastHistPts,
                    new FileInfo(spool).Length / (1 << 20)));
                lastWall = w; lastCount = cnt;
            }
        }
        stop.Set(); reader.Join();
        store.Complete();
        Console.WriteLine($"ingest done: {store.SampleCount:N0} samples in {wall.Elapsed.TotalSeconds:0.0} s, spool {new FileInfo(spool).Length / 1e9:0.00} GB, error={store.SpoolError ?? "none"}");

        if (export)
        {
            var sw = Stopwatch.StartNew();
            long rows = CaptureStore.ExportCsv(spool, csv);
            Console.WriteLine($"csv export: {rows:N0} rows, {new FileInfo(csv).Length / 1e9:0.00} GB in {sw.Elapsed.TotalSeconds:0.0} s ({rows / sw.Elapsed.TotalSeconds / 1e6:0.0} M rows/s)");
            if (rows != store.SampleCount) { Console.WriteLine("FAIL: row count mismatch"); return 1; }
        }
        if (!keep) { try { File.Delete(spool); File.Delete(csv); } catch { } }
        GC.KeepAlive(store);
        return 0;
    }
}
