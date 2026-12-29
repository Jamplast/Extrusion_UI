using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ExtrusionUI.Logic.Ingest.Engine;
using ExtrusionUI.Logic.Ingest.Framing;
using ExtrusionUI.Logic.Ingest.Simulation;
using ExtrusionUI.Logic.Ingest.Tests.Engine;
using ExtrusionUI.Logic.Ingest.Transport;
using Xunit;
using Xunit.Abstractions;

namespace ExtrusionUI.Logic.Ingest.Tests.Transport
{
    /// <summary>Counts instead of storing, so a 2 s run at 8 kHz stays cheap.</summary>
    internal sealed class CountingConsumer : IIngestConsumer
    {
        public long Samples, X, Y, OutOfRange, AxisOrderErrors;
        private int _lastAxis = 1;
        public readonly System.Collections.Concurrent.ConcurrentQueue<DeviceCommand> Commands = new();

        public void OnDiameterBatch(ReadOnlySpan<DiameterSample> s)
        {
            foreach (ref readonly var d in s)
            {
                if (d.Axis == 0) X++; else Y++;
                if (d.Axis == _lastAxis) AxisOrderErrors++;
                _lastAxis = d.Axis;
                if (d.Raw < 17000 || d.Raw > 18000) OutOfRange++;
            }
            Interlocked.Add(ref Samples, s.Length);
        }

        public void OnCommand(in DeviceCommand c) => Commands.Enqueue(c);
    }

    public class TransportTests
    {
        private readonly ITestOutputHelper _out;
        public TransportTests(ITestOutputHelper output) => _out = output;

        private IngestOptions Opts() => new IngestOptions
        {
            ReconnectInitialDelayMs = 10,
            ReconnectMaxDelayMs = 50,
            Log = s => _out.WriteLine(s),
            Name = "t",
        };

        [Fact]
        public void InProc_4kHzTwoAxes_2s_ThroughEngine_NoErrors_AndAnswersHardwareId()
        {
            var gen = new PacedFrameSource(4000, 2, new DiameterGenerator(new DiameterProfile(), 1));
            using var src = new InProcByteSource(gen, batchMicros: 1000);
            var c = new CountingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            Assert.True(TestFrames.WaitUntil(() => e.GetStats().Connected));
            var sw = Stopwatch.StartNew();
            long startSamples = Interlocked.Read(ref c.Samples);

            Assert.True(e.Send(FrameEncoder.Build("100", "GetHardwareID", "")));
            Thread.Sleep(2000);
            long samples = Interlocked.Read(ref c.Samples) - startSamples;
            double secs = sw.Elapsed.TotalSeconds;
            var st = e.GetStats();
            e.Stop();

            _out.WriteLine($"{samples} samples in {secs:0.000} s = {samples / secs:0} /s; reads={st.Reads} bytes={st.BytesRead} cs={st.ChecksumErrors} mal={st.MalformedFrames} drop={st.DroppedSamples}");
            double expected = 8000 * secs;
            Assert.InRange(samples, (long)(expected * 0.9), (long)(expected * 1.1));
            Assert.Equal(0, st.ChecksumErrors);
            Assert.Equal(0, st.MalformedFrames);
            Assert.Equal(0, st.DroppedSamples);
            Assert.Equal(0, c.OutOfRange);
            Assert.Equal(0, c.AxisOrderErrors);
            Assert.InRange(c.X - c.Y, 0, 1);

            var cmds = c.Commands.ToArray();
            Assert.Contains(cmds, x => x.Command == SimInfo.SimInfoCommand);
            Assert.Contains(cmds, x => x.ToString() == "3;HardwareID;3");
        }

        [Fact]
        public void InProc_SetThenGet_RoundTrips_AndRestartsAfterClose()
        {
            var gen = new PacedFrameSource(1000, 1, new DiameterGenerator(new DiameterProfile(), 1));
            var src = new InProcByteSource(gen, batchMicros: 1000);
            var c = new CountingConsumer();
            using var e = new IngestEngine(src, c, Opts());
            e.Start();
            e.Send(FrameEncoder.Build("100", "SetTraverseRPM", "42.5"));
            e.Send(FrameEncoder.Build("100", "GetTraverseRPM", ""));
            e.Send(FrameEncoder.Build("100", "GetFilamentUpperLimit", ""));
            Assert.True(TestFrames.WaitUntil(() => c.Commands.Count(x => x.Command != SimInfo.SimInfoCommand) >= 3));
            var replies = c.Commands.Where(x => x.Command != SimInfo.SimInfoCommand).Select(x => x.ToString()).ToArray();
            Assert.Equal(new[] { "3;TraverseRPM;42.5", "3;TraverseRPM;42.5", "3;FilamentUpperLimit;1.80" }, replies);
            e.Stop();

            // Restartable: open/read/close twice directly.
            var buf = new byte[4096];
            for (int i = 0; i < 2; i++)
            {
                src.Open();
                int n = src.Read(buf, 0, buf.Length);
                Assert.True(n > 0);
                src.Close();
                Assert.Equal(0, src.Read(buf, 0, buf.Length));
            }
        }

        [Fact]
        public void Tcp_Loopback_ReceivesFrames_SendsCommands_ReconnectsAfterServerDrop()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            try
            {
                var c = new CollectingConsumer();
                using var src = new TcpByteSource("127.0.0.1", port);
                using var e = new IngestEngine(src, c, Opts());
                e.Start();

                // Session 1: 1000 frames in odd-sized writes, then read one command, then drop the client.
                using (var client = listener.AcceptTcpClient())
                {
                    var ns = client.GetStream();
                    byte[] data = TestFrames.Diameters(1000);
                    for (int p = 0; p < data.Length; p += 333) ns.Write(data, p, Math.Min(333, data.Length - p));
                    Assert.True(TestFrames.WaitUntil(() => c.Count >= 1000), $"got {c.Count}");
                    Assert.True(src.TransportBacklogBytes >= 0);

                    e.Send(FrameEncoder.Build("100", "GetHardwareID", ""));
                    ns.ReadTimeout = 3000;
                    var line = new StringBuilder();
                    int b;
                    while ((b = ns.ReadByte()) >= 0 && b != '\n') line.Append((char)b);
                    Assert.StartsWith("100;GetHardwareID;;", line.ToString());
                }

                // Session 2: engine must reconnect on its own.
                using (var client = listener.AcceptTcpClient())
                {
                    var ns = client.GetStream();
                    byte[] data = TestFrames.Diameters(10, startRaw: 11000);
                    ns.Write(data, 0, data.Length);
                    Assert.True(TestFrames.WaitUntil(() => c.Count >= 1010), $"got {c.Count}");
                    var st = e.GetStats();
                    Assert.Equal(1, st.Reconnects);
                    Assert.Equal(0, st.ChecksumErrors + st.MalformedFrames);
                    var sw = Stopwatch.StartNew();
                    e.Stop(); // Read blocked on a live socket: Close must unblock it
                    Assert.True(sw.ElapsedMilliseconds < 1000, $"stop {sw.ElapsedMilliseconds} ms");
                }
                var all = c.Snapshot();
                Assert.Equal(Enumerable.Range(10000, 1000).Concat(Enumerable.Range(11000, 10)), all.Select(s => s.Raw));
            }
            finally { listener.Stop(); }
        }

        [Fact]
        public void Tcp_OpenFails_WhenNothingListens_WithinConnectTimeout()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            using var src = new TcpByteSource("127.0.0.1", port) { ConnectTimeoutMs = 500 }; // Windows retries refused loopback SYNs ~2 s
            Assert.ThrowsAny<Exception>(() => src.Open());
            Assert.False(src.IsOpen);
            Assert.Equal(0, src.Read(new byte[10], 0, 10));
        }

        [Fact]
        public void Serial_Construction_UsesLegacySettings_WithSaneTimeouts()
        {
            var s = new SerialByteSource("COM250");
            Assert.Equal("COM250", s.Name);
            Assert.False(s.IsOpen);
            Assert.Equal(-1, s.TransportBacklogBytes);
            Assert.Equal(0, s.Read(new byte[4], 0, 4));
            Assert.Throws<InvalidOperationException>(() => s.Write(new byte[1], 0, 1));
            using SerialPort p = s.CreatePort();
            Assert.Equal("COM250", p.PortName);
            Assert.Equal(230400, p.BaudRate);
            Assert.Equal(Handshake.None, p.Handshake);
            Assert.Equal(StopBits.One, p.StopBits);
            Assert.Equal(Parity.None, p.Parity);
            Assert.Equal(8, p.DataBits);
            Assert.True(p.DtrEnable);
            Assert.False(p.RtsEnable); // true resets the ESP32
            Assert.True(p.DiscardNull);
            Assert.Equal(200, p.ReadTimeout);
            Assert.Equal(500, p.WriteTimeout);
            Assert.True(p.ReadBufferSize >= 1 << 20);
            Assert.True(p.WriteBufferSize >= 64 * 1024);
            s.Close(); // closing a never-opened source is a no-op
        }

        [Fact]
        public void Serial_OpenNonexistentPort_Throws_EngineBacksOffAndStopsPromptly()
        {
            var s = new SerialByteSource("COM250");
            Assert.ThrowsAny<Exception>(() => s.Open());
            var e = new IngestEngine(s, new CountingConsumer(), Opts());
            e.Start();
            Thread.Sleep(100);
            Assert.False(e.GetStats().Connected);
            var sw = Stopwatch.StartNew();
            e.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000);
        }
    }
}
