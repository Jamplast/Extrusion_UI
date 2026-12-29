using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ExtrusionUI.Logic.ModbusTCP;
using Jamplast.MachineLink;
using NModbus;
using Xunit;

namespace ExtrusionUI.Logic.Configuration.Tests
{
    /// <summary>"Test connection" against a real NModbus TCP slave on 127.0.0.1.</summary>
    public sealed class MachineLinkTesterTests
    {
        [Fact]
        public async Task Success_ReadsRunStatusRegister()
        {
            using (var server = new LocalModbusSlave())
            {
                server.Set(12, 3);
                var options = new MachineLinkOptions { Host = "127.0.0.1", Port = server.Port, UnitId = 1, RunStatusRegister = 12 };

                MachineLinkTestResult r = await new MachineLinkTester().TestAsync(options, TimeSpan.FromSeconds(5));

                Assert.True(r.Success, r.Message);
                Assert.Equal((ushort)3, r.Raw);
                Assert.True(r.IsRunning);
                Assert.True(r.Elapsed < TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task WorksEvenWhenOptionsAreDisabled()
        {
            using (var server = new LocalModbusSlave())
            {
                server.Set(10, 1);
                var options = new MachineLinkOptions { Enabled = false, Host = "127.0.0.1", Port = server.Port };
                MachineLinkTestResult r = await new MachineLinkTester().TestAsync(options, TimeSpan.FromSeconds(5));
                Assert.True(r.Success, r.Message);
                Assert.False(r.IsRunning);
            }
        }

        [Fact]
        public async Task ClosedPort_FailsQuicklyWithReason()
        {
            int port;
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();

            var options = new MachineLinkOptions { Host = "127.0.0.1", Port = port };
            MachineLinkTestResult r = await new MachineLinkTester().TestAsync(options, TimeSpan.FromSeconds(5));

            Assert.False(r.Success);
            Assert.False(string.IsNullOrWhiteSpace(r.Message));
            Assert.True(r.Elapsed < TimeSpan.FromSeconds(5), r.Elapsed.ToString());
        }

        [Fact]
        public async Task SilentPeer_TimesOut()
        {
            // Accepts TCP but never answers Modbus: the request timeout (or the test timeout) ends it.
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var options = new MachineLinkOptions { Host = "127.0.0.1", Port = port, RequestTimeout = TimeSpan.FromSeconds(10) };
                MachineLinkTestResult r = await new MachineLinkTester().TestAsync(options, TimeSpan.FromSeconds(1.5));
                Assert.False(r.Success);
                Assert.Contains("Timed out", r.Message);
                Assert.True(r.Elapsed < TimeSpan.FromSeconds(3), r.Elapsed.ToString());
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task InvalidOptions_FailWithoutConnecting()
        {
            var options = new MachineLinkOptions { Host = "", Port = 502 };
            MachineLinkTestResult r = await new MachineLinkTester().TestAsync(options, TimeSpan.FromSeconds(1));
            Assert.False(r.Success);
            Assert.Contains("Host", r.Message);
        }

        private sealed class LocalModbusSlave : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly IModbusSlaveNetwork _network;
            private readonly IModbusSlave _slave;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();

            public LocalModbusSlave()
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

            public void Dispose()
            {
                _cts.Cancel();
                try { _network.Dispose(); } catch { }
                try { _listener.Stop(); } catch { }
            }
        }
    }
}
