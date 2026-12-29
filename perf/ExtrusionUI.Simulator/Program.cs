using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Perf.Common;

namespace ExtrusionUI.Simulator
{
    /// <summary>
    /// External diameter generator. Speaks the firmware protocol so the app (or the perf harness)
    /// cannot tell it from a real dual-axis laser.
    /// </summary>
    internal static class Program
    {
        private const string Help =
@"ExtrusionUI.Simulator - external dual-axis laser simulator

Transport (pick one):
  --tcp 5555                 listen on 127.0.0.1:<port>, serve one client at a time
  --serial COM7              write to a COM port (com0com pair, USB-UART loopback, ...)
     --baud 230400           ignored by native USB CDC, used by UART bridges / com0com
  --null                     discard output (measures the generator itself)

Rate:
  --rate 4000                samples per second per axis
  --axes 2                   1 = d1 only, 2 = d1 + d2
  --batch-us 1000            write all due frames every N us (firmware batching)
                             0 = one write per frame, spin-paced (burns one core)
  --duration 8m              0/inf = until Ctrl+C. Accepts 90s, 8m, 2h
  --bad-checksum-every 0     corrupt every Nth frame (0 = off)

Device emulation (answers app commands):
  --device-id 3              id returned to GetHardwareID (1 spooler, 2 buffer, 3 laser)

" + FaultPlan.Help + Args.ProfileHelp;

        private static readonly object WriteLock = new object();
        private static FaultPlan _fault = new FaultPlan();

        private static int Main(string[] argv)
        {
            Args args;
            try
            {
                args = new Args(argv);
                _fault = FaultPlan.Parse(k => args.Has(k) ? args.Str(k, "") : null);
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); Console.Error.WriteLine(Help); return 2; }
            if (args.Has("help") || argv.Length == 0) { Console.WriteLine(Help); return 0; }

            int rate = args.Int("rate", 4000);
            int axes = args.Int("axes", 2);
            int batchUs = args.Int("batch-us", 1000);
            TimeSpan duration = args.Duration("duration", Timeout.InfiniteTimeSpan);
            int badEvery = args.Int("bad-checksum-every", 0);
            string deviceId = args.Str("device-id", "3");
            DiameterProfile profile = args.Profile();
            int seed = args.Int("seed", 12345);


            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            if (duration != Timeout.InfiniteTimeSpan) cts.CancelAfter(duration);

            Console.WriteLine($"rate={rate}/s/axis axes={axes} batch-us={batchUs} duration={(duration == Timeout.InfiniteTimeSpan ? "inf" : duration.ToString())}");
            Console.WriteLine($"profile: {profile}");
            Console.WriteLine($"fault: {_fault}");

            try
            {
                if (args.Has("tcp")) return RunTcp(args.Int("tcp", 5555), rate, axes, batchUs, badEvery, deviceId, profile, seed, cts.Token);
                if (args.Has("serial")) return RunSerial(args.Str("serial", ""), args.Int("baud", 230400), rate, axes, batchUs, badEvery, deviceId, profile, seed, cts.Token);
                if (args.Has("null")) { RunSession(Stream.Null, rate, axes, batchUs, badEvery, deviceId, profile, seed, cts.Token, readCommands: false); return 0; }
            }
            catch (OperationCanceledException) { return 0; }

            Console.Error.WriteLine("No transport given.");
            Console.Error.WriteLine(Help);
            return 2;
        }

        private static int RunTcp(int port, int rate, int axes, int batchUs, int badEvery, string deviceId, DiameterProfile profile, int seed, CancellationToken ct)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            Console.WriteLine($"listening on 127.0.0.1:{port}");
            using var reg = ct.Register(() => listener.Stop());
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = listener.AcceptTcpClient(); }
                    catch (SocketException) when (ct.IsCancellationRequested) { break; }
                    using (client)
                    {
                        client.NoDelay = true; // each write leaves immediately, like a USB packet
                        client.SendBufferSize = 1 << 20;
                        Console.WriteLine($"client connected {client.Client.RemoteEndPoint}");
                        using NetworkStream ns = client.GetStream();
                        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        try { RunSession(ns, rate, axes, batchUs, badEvery, deviceId, profile, seed, sessionCts.Token, readCommands: true); }
                        catch (IOException e) { Console.WriteLine($"client gone: {e.Message}"); }
                    }
                }
            }
            finally { listener.Stop(); }
            return 0;
        }

        private static int RunSerial(string portName, int baud, int rate, int axes, int batchUs, int badEvery, string deviceId, DiameterProfile profile, int seed, CancellationToken ct)
        {
            using var port = new SerialPort(portName, baud, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                DtrEnable = true,
                WriteBufferSize = 1 << 20,
                WriteTimeout = 2000,
            };
            port.Open();
            Console.WriteLine($"opened {portName} @ {baud}");
            RunSession(port.BaseStream, rate, axes, batchUs, badEvery, deviceId, profile, seed, ct, readCommands: true);
            return 0;
        }

        private static void RunSession(Stream stream, int rate, int axes, int batchUs, int badEvery, string deviceId,
            DiameterProfile profile, int seed, CancellationToken ct, bool readCommands)
        {
            // Session-scoped token: cancelled when this session ends for any reason (client gone, IOException),
            // so the stats/command threads stop with it instead of outliving a disposed caller token.
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ct = session.Token;
            FaultFrameSource? fsrc = _fault.Enabled ? new FaultFrameSource(rate, axes, new DiameterGenerator(profile, seed), _fault, badEvery) : null;
            var src = new PacedFrameSource(rate, axes, new DiameterGenerator(profile, seed), badEvery);
            long bytes = 0;
            long writes = 0;
            long maxWriteTicks = 0;

            void Write(byte[] buf, int n)
            {
                long t = Stopwatch.GetTimestamp();
                lock (WriteLock) stream.Write(buf, 0, n);
                long dt = Stopwatch.GetTimestamp() - t;
                if (dt > maxWriteTicks) maxWriteTicks = dt;
                bytes += n;
                writes++;
            }

            Thread? reader = null;
            if (readCommands)
            {
                reader = new Thread(() => CommandLoop(stream, deviceId, ct)) { IsBackground = true, Name = "sim-commands" };
                reader.Start();
            }

            var stats = new Thread(() =>
            {
                long lastBytes = 0, lastFrames = 0;
                var sw = Stopwatch.StartNew();
                while (!ct.WaitHandle.WaitOne(5000))
                {
                    long b = Interlocked.Read(ref bytes), f = fsrc != null ? fsrc.FramesWritten : src.FramesWritten;
                    double secs = 5.0;
                    long now = Stopwatch.GetTimestamp();
                    string faultInfo = fsrc == null ? "" :
                        $" fault={(fsrc.FaultActive ? "ACTIVE" : "idle")} suppressed={fsrc.FramesSuppressed:N0} injected={fsrc.FramesInjected:N0}";
                    Console.WriteLine(
                        $"[{sw.Elapsed:hh\\:mm\\:ss}] samples/axis={(fsrc != null ? fsrc.SamplesCompleted : src.SamplesCompleted):N0} frames/s={(f - lastFrames) / secs:N0} " +
                        $"KB/s={(b - lastBytes) / 1024.0 / secs:N1} behind={(fsrc != null ? fsrc.Behind(now) : src.Behind(now)):N0} " +
                        $"maxWrite={maxWriteTicks * 1000.0 / Stopwatch.Frequency:0.00}ms bad={(fsrc != null ? fsrc.BadFramesWritten : src.BadFramesWritten):N0}" + faultInfo);
                    lastBytes = b; lastFrames = f;
                    maxWriteTicks = 0;
                }
            }) { IsBackground = true, Name = "sim-stats" };
            stats.Start();

            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            try
            {
                if (fsrc != null) FaultFramePump.Run(fsrc, Write, batchUs, ct);
                else FramePump.Run(src, Write, batchUs, ct);
            }
            finally
            {
                session.Cancel();
                stats.Join(1000);
            }
            Console.WriteLine(fsrc != null
                ? $"done: samples/axis={fsrc.SamplesCompleted:N0} frames={fsrc.FramesWritten:N0} suppressed={fsrc.FramesSuppressed:N0} injected={fsrc.FramesInjected:N0} bytes={bytes:N0} writes={writes:N0}"
                : $"done: samples/axis={src.SamplesCompleted:N0} frames={src.FramesWritten:N0} bytes={bytes:N0} writes={writes:N0}");
        }

        /// <summary>Answers GetHardwareID / Get* / Set* like the firmware so auto-detect and settings work.</summary>
        private static void CommandLoop(Stream stream, string deviceId, CancellationToken ct)
        {
            var sb = new StringBuilder();
            byte[] buf = new byte[4096];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = stream.Read(buf, 0, buf.Length);
                    if (n <= 0) return;
                    for (int i = 0; i < n; i++)
                    {
                        char c = (char)buf[i];
                        if (c == '\n')
                        {
                            HandleCommand(stream, sb.ToString(), deviceId);
                            sb.Clear();
                        }
                        else sb.Append(c);
                    }
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static void HandleCommand(Stream stream, string line, string deviceId)
        {
            // Responder logic (GetHardwareID / Get* / Set*, seeded settings) lives in the app library
            // so InProcByteSource answers exactly the same way. One responder per process keeps the
            // old behavior of settings shared across TCP sessions.
            if (Frame.SplitText(line) == null) return;
            byte[]? reply = Responder(deviceId).HandleLine(line);

            Console.WriteLine($"<- {line.Trim()}" + (reply != null ? $"  -> {Encoding.ASCII.GetString(reply).Trim()}" : ""));
            if (reply != null)
                lock (WriteLock) stream.Write(reply, 0, reply.Length);
        }

        private static SimDeviceResponder? _responder;
        private static SimDeviceResponder Responder(string deviceId) => _responder ??= new SimDeviceResponder(deviceId);
    }
}
