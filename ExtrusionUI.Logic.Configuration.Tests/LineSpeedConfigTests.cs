using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ExtrusionUI.Logic.ModbusTCP;
using Jamplast.MachineLink;
using NModbus;
using Xunit;
using Xunit.Abstractions;

namespace ExtrusionUI.Logic.Configuration.Tests
{
    /// <summary>LineSpeed section: layering, fallback, save; and the reader service against a real local Modbus slave.</summary>
    public sealed class LineSpeedConfigTests : IDisposable
    {
        private const string Shipped = @"{
  ""MachineLink"": { ""Enabled"": true, ""Host"": ""192.168.3.5"" },
  ""LineSpeed"": {
    ""_comment"": ""shipped"",
    ""Enabled"": true,
    ""CurrentLengthRegister"": 2402,
    ""SetLengthRegister"": 2404,
    ""WheelLengthRegister"": 2400,
    ""HighWordFirst"": false,
    ""FloatValues"": false,
    ""MetresPerCount"": 1.0,
    ""ReadInterval"": ""00:00:00.250"",
    ""SpeedWindow"": ""00:00:10.000"",
    ""StopTimeout"": ""00:00:05.000"",
    ""MaxLineSpeed"": 1500,
    ""SpacingWarningMm"": 1.0
  }
}";

        private readonly ITestOutputHelper _out;
        private readonly string _dir, _shippedPath, _sitePath;
        private readonly List<string> _log = new List<string>();

        public LineSpeedConfigTests(ITestOutputHelper output)
        {
            _out = output;
            _dir = Path.Combine(Path.GetTempPath(), "ExtrusionUI.ConfigTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_dir, "app"));
            _shippedPath = Path.Combine(_dir, "app", "appsettings.json");
            _sitePath = Path.Combine(_dir, "site", "ExtrusionUI", "appsettings.json");
            File.WriteAllText(_shippedPath, Shipped);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private AppConfigService Create(params string[] args)
            => new AppConfigService(new ConfigPaths(_shippedPath, _sitePath), args, m => { lock (_log) _log.Add(m); });

        private void WriteSite(string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_sitePath));
            File.WriteAllText(_sitePath, json);
        }

        [Fact]
        public void ShippedDefaults_Load_AndSiteFileIsNotSeededWithLineSpeed()
        {
            var config = Create();
            LineSpeedOptions o = config.LineSpeed;
            Assert.True(o.Enabled);
            Assert.Equal(2402, o.CurrentLengthRegister);
            Assert.Equal(2400, o.BlockStart);
            Assert.Equal(6, o.BlockCount);
            Assert.Equal(TimeSpan.FromMilliseconds(250), o.ReadInterval);
            Assert.Equal(TimeSpan.FromSeconds(10), o.SpeedWindow);
            Assert.Equal(1.0, o.SpacingWarningMm);
            JsonObject site = (JsonObject)JsonNode.Parse(File.ReadAllText(_sitePath));
            Assert.False(site.ContainsKey("LineSpeed"));      // shipped defaults stay in charge until a site saves
        }

        [Fact]
        public void MissingShippedSection_UsesFallback()
        {
            File.WriteAllText(_shippedPath, @"{ ""MachineLink"": { ""Host"": ""1.2.3.4"" } }");
            LineSpeedOptions o = Create().LineSpeed;
            LineSpeedOptions f = ConfigFallbacks.LineSpeed();
            Assert.Equal(f.CurrentLengthRegister, o.CurrentLengthRegister);
            Assert.Equal(f.ReadInterval, o.ReadInterval);
            f.Validate();
        }

        [Fact]
        public void SiteOverrides_InvalidKeyFallsBackPerKey()
        {
            WriteSite(@"{ ""LineSpeed"": { ""HighWordFirst"": true, ""MetresPerCount"": 0.1, ""ReadInterval"": ""00:00:00.010"", ""CurrentLengthRegister"": ""abc"" } }");
            var config = Create();
            LineSpeedOptions o = config.LineSpeed;
            Assert.True(o.HighWordFirst);
            Assert.Equal(0.1, o.MetresPerCount, 9);
            Assert.Equal(TimeSpan.FromMilliseconds(250), o.ReadInterval);   // 10 ms is out of range: shipped value kept
            Assert.Equal(2402, o.CurrentLengthRegister);
            Assert.Contains(_log, l => l.Contains("LineSpeed:ReadInterval"));
            Assert.Contains(_log, l => l.Contains("LineSpeed:CurrentLengthRegister"));
        }

        [Fact]
        public void Save_WritesSection_PreservesOthers_RaisesChanged_AndReloads()
        {
            WriteSite(@"{ ""Other"": { ""Keep"": 1 }, ""MachineLink"": { ""Host"": ""10.0.0.9"" } }");
            var config = Create();
            int raised = 0;
            config.LineSpeedChanged += (s, e) => raised++;
            LineSpeedOptions o = config.LineSpeed;
            o.HighWordFirst = true;
            o.SpeedWindow = TimeSpan.FromSeconds(20);
            o.SpacingWarningMm = 0.5;
            o.WheelLengthRegister = -1;
            ConfigSaveResult r = config.SaveLineSpeed(o);
            Assert.True(r.Success, r.Error);
            Assert.Equal(1, raised);

            JsonObject site = (JsonObject)JsonNode.Parse(File.ReadAllText(_sitePath));
            Assert.Equal(1, (int)site["Other"]["Keep"]);
            Assert.Equal("10.0.0.9", (string)site["MachineLink"]["Host"]);
            JsonObject ls = (JsonObject)site["LineSpeed"];
            Assert.True((bool)ls["HighWordFirst"]);
            Assert.Equal("00:00:20.000", (string)ls["SpeedWindow"]);
            Assert.Equal(0.5, (double)ls["SpacingWarningMm"]);
            Assert.Equal(-1, (int)ls["WheelLengthRegister"]);
            Assert.True(ls.ContainsKey("Enabled"));                // main key always written
            Assert.False(ls.ContainsKey("MaxLineSpeed"));          // unchanged, not a main key

            LineSpeedOptions reloaded = Create().LineSpeed;
            Assert.True(reloaded.HighWordFirst);
            Assert.Equal(TimeSpan.FromSeconds(20), reloaded.SpeedWindow);
            Assert.Equal(-1, reloaded.WheelLengthRegister);
            Assert.Equal(2402, reloaded.BlockStart);
            Assert.Equal(4, reloaded.BlockCount);
            Assert.Equal("10.0.0.9", Create().SavedMachineLink.Host);
        }

        [Fact]
        public void Save_Invalid_IsRejected()
        {
            var config = Create();
            LineSpeedOptions o = config.LineSpeed;
            o.CurrentLengthRegister = 100;
            o.SetLengthRegister = 2404;          // > 125 registers apart: not one read
            ConfigSaveResult r = config.SaveLineSpeed(o);
            Assert.False(r.Success);
            Assert.Contains("125", r.Error);
            o = config.LineSpeed;
            o.MetresPerCount = 0;
            Assert.False(config.SaveLineSpeed(o).Success);
        }

        // ------------------------------------------------------------------ reader service, end to end

        [Fact]
        public async Task Service_ReadsLocalSlave_ComputesSpeed_AndHandlesReset()
        {
            using (var slave = new Slave())
            {
                slave.Set32(2400, 1);       // wheel 1 m
                slave.Set32(2404, 1500);    // target
                slave.Set32(2402, 0);
                slave.Set(10, 3);
                WriteSite(@"{ ""LineSpeed"": { ""ReadInterval"": ""00:00:00.100"", ""SpeedWindow"": ""00:00:03.000"" } }");
                var config = Create("--plc", "127.0.0.1:" + slave.Port);
                await using var link = new MachineLink(config.MachineLink);
                using var svc = LineSpeedService.ForLink(link, config);
                await link.StartAsync();
                svc.Start();

                // 300 m/min = 5 m/s in 1 m steps.
                var sw = Stopwatch.StartNew();
                using var cts = new CancellationTokenSource();
                double length = 0;
                int resetRequested = 0;
                Task counter = Task.Run(async () =>
                {
                    double last = 0;
                    while (!cts.IsCancellationRequested)
                    {
                        await Task.Delay(5);
                        double t = sw.Elapsed.TotalSeconds;
                        if (Interlocked.Exchange(ref resetRequested, 0) == 1) length = 0;
                        length += 5.0 * (t - last);
                        last = t;
                        slave.Set32(2402, (int)Math.Floor(length));
                    }
                });

                LineSpeedSnapshot s = await WaitFor(svc, x => x.HasSpeed && !x.Estimate.LowConfidence && x.Estimate.ChangesInWindow > 8, 8000);
                _out.WriteLine($"speed {s.Estimate.MetresPerMinute:0.0} ± {s.Estimate.Uncertainty:0.0}, changes {s.Changes}, reads {s.Reads}, last {s.LastReadMs:0.0} ms");
                Assert.Equal(LineSpeedState.Ok, s.State);
                Assert.Equal(1500, s.SetLength);
                Assert.Equal(1, s.WheelLength);
                await Task.Delay(2500);
                s = svc.Snapshot;
                Assert.InRange(s.Estimate.MetresPerMinute, 285, 315);

                // End of spool: the PLC zeroes the counter while running. Speed is held, then measured again.
                Interlocked.Exchange(ref resetRequested, 1);
                await Task.Delay(400);
                s = svc.Snapshot;
                Assert.True(s.Restarts >= 1);
                Assert.True(s.HasSpeed);
                Assert.InRange(s.Estimate.MetresPerMinute, 270, 330);

                cts.Cancel();
                await counter;
                // Stopped: counter frozen for longer than the stop timeout.
                s = await WaitFor(svc, x => x.Estimate.Stopped, 8000);
                Assert.Equal(0, s.Estimate.MetresPerMinute);
                Assert.Equal(0, s.ReadErrors);
            }
        }

        [Fact]
        public async Task Service_NoLink_And_Disabled_States()
        {
            var config = Create("--plc", "127.0.0.1:1");    // nothing listens on port 1
            await using var link = new MachineLink(config.MachineLink);
            using var svc = LineSpeedService.ForLink(link, config);
            svc.Start();
            LineSpeedSnapshot s = await WaitFor(svc, x => x.State == LineSpeedState.NoLink, 3000);
            Assert.False(s.HasSpeed);

            LineSpeedOptions o = config.LineSpeed;
            o.Enabled = false;
            Assert.True(config.SaveLineSpeed(o).Success);
            s = await WaitFor(svc, x => x.State == LineSpeedState.Disabled, 3000);
            Assert.False(s.HasSpeed);
        }

        /// <summary>
        /// The library performs every ReadHoldingRegistersAsync on a new dedicated thread. Measures what that costs per
        /// read (wall and CPU) so the default interval can be judged.
        /// </summary>
        [Fact]
        public async Task ReadCost_PerRequest_IsSmall()
        {
            using (var slave = new Slave())
            {
                var config = Create("--plc", "127.0.0.1:" + slave.Port);
                await using var link = new MachineLink(config.MachineLink);
                await link.StartAsync();
                for (int i = 0; i < 100 && link.ConnectionState != ConnectionState.Connected; i++) await Task.Delay(50);
                Assert.Equal(ConnectionState.Connected, link.ConnectionState);
                for (int i = 0; i < 50; i++) await link.ReadHoldingRegistersAsync(2400, 6, null, default);

                var proc = Process.GetCurrentProcess();
                TimeSpan cpu0 = proc.TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                const int n = 1000;
                for (int i = 0; i < n; i++) await link.ReadHoldingRegistersAsync(2400, 6, null, default);
                sw.Stop();
                proc.Refresh();
                double cpuUs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds * 1000 / n;
                double wallUs = sw.Elapsed.TotalMilliseconds * 1000 / n;
                _out.WriteLine($"per read: wall {wallUs:0} us, process CPU {cpuUs:0} us (includes the in-process slave)");
                // At 4 reads/s even 2 ms of CPU per read would be 0.8 % of one core.
                Assert.True(cpuUs < 2000, cpuUs.ToString());
            }
        }

        private static async Task<LineSpeedSnapshot> WaitFor(ILineSpeedService svc, Func<LineSpeedSnapshot, bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                LineSpeedSnapshot s = svc.Snapshot;
                if (cond(s)) return s;
                await Task.Delay(50);
            }
            LineSpeedSnapshot last = svc.Snapshot;
            throw new Xunit.Sdk.XunitException($"timed out: state {last.State}, speed {last.Estimate.MetresPerMinute}, stopped {last.Estimate.Stopped}, reads {last.Reads}, errors {last.ReadErrors} ({last.LastError})");
        }

        private sealed class Slave : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly IModbusSlaveNetwork _network;
            private readonly IModbusSlave _slave;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();

            public Slave()
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                var factory = new ModbusFactory();
                _network = factory.CreateSlaveNetwork(_listener);
                _slave = factory.CreateSlave(1);
                _network.AddSlave(_slave);
                _ = _network.ListenAsync(_cts.Token);
            }

            public int Port { get; }

            public void Set(ushort address, ushort value) => _slave.DataStore.HoldingRegisters.WritePoints(address, new[] { value });

            /// <summary>DINT, low word first (Delta).</summary>
            public void Set32(ushort address, int value)
                => _slave.DataStore.HoldingRegisters.WritePoints(address, new[] { (ushort)(value & 0xFFFF), (ushort)((uint)value >> 16) });

            public void Dispose()
            {
                _cts.Cancel();
                try { _network.Dispose(); } catch { }
                try { _listener.Stop(); } catch { }
            }
        }
    }
}
