using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using ExtrusionUI.Logic.ModbusTCP;
using Jamplast.MachineLink;
using Jamplast.MachineLink.Transport;
using Xunit;

namespace ExtrusionUI.Logic.Configuration.Tests
{
    /// <summary>
    /// The adapter that drives capture start/stop from the PLC run status, against a scripted fake PLC transport:
    /// connection loss must not stop a capture, a reconnect with the machine still running must not raise anything,
    /// a reconnect with the machine stopped must raise the stop, and an odd first reading must not be acted on.
    /// </summary>
    public sealed class MachineLinkModbusTCPServiceTests
    {
        /// <summary>Scripted PLC: status register value, up/down, optional placeholder values for the first reads of a connection.</summary>
        private sealed class FakePlc : IMachineTransportFactory
        {
            public volatile int Status;
            public volatile bool Down;
            public int Connections;
            public readonly ConcurrentQueue<ushort> FirstReads = new ConcurrentQueue<ushort>();   // consumed by the next connection
            private volatile Transport _current;

            public IMachineTransport Create(MachineLinkOptions options) => _current = new Transport(this);

            /// <summary>Breaks the open connection (the next read fails) and refuses new ones.</summary>
            public void Unplug() { Down = true; }
            public void Plug() { Down = false; }

            private sealed class Transport : IMachineTransport
            {
                private readonly FakePlc _plc;
                private readonly Queue<ushort> _first = new Queue<ushort>();
                public Transport(FakePlc plc) { _plc = plc; }

                public void Connect(CancellationToken cancellationToken)
                {
                    if (_plc.Down) throw new SocketException((int)SocketError.ConnectionRefused);
                    Interlocked.Increment(ref _plc.Connections);
                    while (_plc.FirstReads.TryDequeue(out ushort v)) _first.Enqueue(v);
                }

                public void ReadHoldingRegisters(byte unitId, ushort startAddress, Span<ushort> destination)
                {
                    if (_plc.Down) throw new IOException("connection reset (fake)");
                    destination[0] = _first.Count > 0 ? _first.Dequeue() : (ushort)_plc.Status;
                }

                public void Dispose() { }
            }
        }

        private sealed class Harness : IDisposable
        {
            public readonly FakePlc Plc = new FakePlc();
            public readonly ConcurrentQueue<ushort> Raised = new ConcurrentQueue<ushort>();
            public readonly ConcurrentQueue<string> Log = new ConcurrentQueue<string>();
            public readonly MachineLinkModbusTCPService Service;

            public Harness(int status)
            {
                Plc.Status = status;
                var options = new MachineLinkOptions
                {
                    Host = "fake", Port = 502, UnitId = 1, RunStatusRegister = 10,
                    PollInterval = TimeSpan.FromMilliseconds(20),
                    ReconnectDelayInitial = TimeSpan.FromMilliseconds(20),
                    ReconnectDelayMax = TimeSpan.FromMilliseconds(50),
                };
                Service = new MachineLinkModbusTCPService(null, options, Plc, m => Log.Enqueue(m));
                Service.RunStatusChanged += (s, e) => Raised.Enqueue((ushort)s);
            }

            public ushort[] Events => Raised.ToArray();
            public string AllLog => string.Join("\n", Log);

            public void Dispose() => Service.Dispose();
        }

        private static void WaitFor(Func<bool> condition, int timeoutMs = 5000, string what = "condition")
        {
            var sw = Stopwatch.StartNew();
            while (!condition())
            {
                if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what);
                Thread.Sleep(10);
            }
        }

        private static void WaitConnected(Harness h) => WaitFor(() => h.Service.Link.ConnectionState == ConnectionState.Connected, what: "connected");

        private static void WaitDisconnected(Harness h) => WaitFor(() => h.Service.Link.ConnectionState != ConnectionState.Connected, what: "disconnected");

        [Fact]
        public void RunningAtStartup_RaisedOnce()
        {
            using (var h = new Harness(3))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial running raised");
                Thread.Sleep(300);
                Assert.Equal(new ushort[] { 3 }, h.Events);
                Assert.Contains("plc fake:502: connected", h.AllLog);
                Assert.Contains("run status 3 (running)", h.AllLog);
            }
        }

        [Fact]
        public void ChangesOnAnEstablishedConnection_RaisedInOrder()
        {
            using (var h = new Harness(0))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial");
                h.Plc.Status = 3;
                WaitFor(() => h.Raised.Count == 2, what: "start");
                h.Plc.Status = 0;
                WaitFor(() => h.Raised.Count == 3, what: "stop");
                h.Plc.Status = 3;   // quick restart right after the stop
                WaitFor(() => h.Raised.Count == 4, what: "restart");
                Assert.Equal(new ushort[] { 0, 3, 0, 3 }, h.Events);
            }
        }

        [Fact]
        public void Reconnect_MachineStillRunning_NothingRaised()
        {
            using (var h = new Harness(3))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial");
                int connections = h.Plc.Connections;

                h.Plc.Unplug();
                WaitDisconnected(h);
                Thread.Sleep(200);           // a few failed reconnect attempts
                h.Plc.Plug();
                WaitFor(() => h.Plc.Connections > connections, what: "reconnect");
                WaitConnected(h);
                Thread.Sleep(600);           // past the confirmation delay

                Assert.Equal(new ushort[] { 3 }, h.Events);   // no stop, no second start: the spool goes on
                string log = h.AllLog;
                Assert.Contains("disconnected: ConnectionLost", log);
                Assert.Contains("same as before the outage", log);
                Assert.Contains("unchanged: capture state kept", log);
            }
        }

        [Fact]
        public void Reconnect_MachineStoppedDuringOutage_StopRaised()
        {
            using (var h = new Harness(3))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial");

                h.Plc.Unplug();
                WaitDisconnected(h);
                h.Plc.Status = 0;            // stopped while we could not see it
                Thread.Sleep(150);
                h.Plc.Plug();
                WaitFor(() => h.Raised.Count == 2, what: "stop after reconnect");

                Assert.Equal(new ushort[] { 3, 0 }, h.Events);
                Assert.Contains("run status 0 (stopped), was 3 (running) (confirmed after connect)", h.AllLog);
            }
        }

        [Fact]
        public void Reconnect_PlaceholderFirstReading_NotActedOn()
        {
            using (var h = new Harness(3))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial");

                h.Plc.Unplug();
                WaitDisconnected(h);
                h.Plc.FirstReads.Enqueue(0);   // booting PLC / gateway answers 0 once, then the real (running) value
                h.Plc.Plug();
                WaitConnected(h);
                Thread.Sleep(700);

                Assert.Equal(new ushort[] { 3 }, h.Events);
            }
        }

        [Fact]
        public void Startup_PlaceholderFirstReading_NotActedOn()
        {
            using (var h = new Harness(0))
            {
                h.Plc.FirstReads.Enqueue(3);   // bogus "running" on the very first read must not open a spool
                h.Service.Start();
                WaitFor(() => h.Raised.Count >= 1, what: "first value");
                Thread.Sleep(300);
                Assert.Equal(new ushort[] { 0 }, h.Events);
            }
        }

        [Fact]
        public void Reconnect_DropDuringConfirmation_NothingRaised()
        {
            using (var h = new Harness(3))
            {
                h.Service.Start();
                WaitFor(() => h.Raised.Count == 1, what: "initial");

                h.Plc.Unplug();
                WaitDisconnected(h);
                h.Plc.Status = 0;
                h.Plc.Plug();
                WaitConnected(h);
                h.Plc.Unplug();                 // gone again before the reading was confirmed
                h.Plc.Status = 3;
                Thread.Sleep(600);
                Assert.Equal(new ushort[] { 3 }, h.Events);

                h.Plc.Plug();                   // back, running: still nothing
                WaitConnected(h);
                Thread.Sleep(600);
                Assert.Equal(new ushort[] { 3 }, h.Events);
            }
        }

        [Fact]
        public void UnreachablePlc_FailuresAreRateLimited()
        {
            using (var h = new Harness(3))
            {
                h.Plc.Unplug();
                h.Service.Start();
                Thread.Sleep(1000);             // ~20+ failed attempts at 20-50 ms backoff
                string[] lines = h.Log.Where(l => l.Contains("unavailable")).ToArray();
                Assert.Single(lines);
                Assert.Contains("Refused", lines[0]);
                Assert.Empty(h.Events);

                h.Plc.Plug();
                WaitFor(() => h.Raised.Count == 1, what: "running after first connect");
                Assert.Contains(h.Log, l => l.Contains("connected after") && l.Contains("failed attempt"));
            }
        }
    }
}
