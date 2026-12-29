using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ExtrusionUI.Logic.Configuration;
using Jamplast.MachineLink;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ExtrusionUI.Logic.Configuration.Tests
{
    /// <summary>Layering, first run, preservation, fallback and atomic save. Temp folders only (never ProgramData).</summary>
    public sealed class AppConfigServiceTests : IDisposable
    {
        private const string Shipped = @"{
  ""MachineLink"": {
    ""Enabled"": true,
    ""Host"": ""192.168.3.5"",
    ""Port"": 502,
    ""UnitId"": 1,
    ""RunStatusRegister"": 10,
    ""PollInterval"": ""00:00:00.100"",
    ""ConnectTimeout"": ""00:00:03.000""
  }
}";

        private readonly string _dir;
        private readonly string _shippedPath;
        private readonly string _sitePath;
        private readonly List<string> _log = new List<string>();

        public AppConfigServiceTests()
        {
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

        private JsonObject ReadSite() => (JsonObject)JsonNode.Parse(File.ReadAllText(_sitePath));

        // ---------------------------------------------------------------- layering

        [Fact]
        public void Precedence_ShippedThenSiteThenCommandLine()
        {
            WriteSite(@"{ ""MachineLink"": { ""Host"": ""10.0.0.20"", ""UnitId"": 7 } }");

            var config = Create("--plc", "127.0.0.1:1502");

            Assert.Equal("192.168.3.5", config.DefaultMachineLink.Host);
            Assert.Equal("10.0.0.20", config.SavedMachineLink.Host);
            Assert.Equal(502, config.SavedMachineLink.Port);
            Assert.Equal(7, config.SavedMachineLink.UnitId);

            MachineLinkOptions effective = config.MachineLink;
            Assert.Equal("127.0.0.1", effective.Host);
            Assert.Equal(1502, effective.Port);
            Assert.Equal(7, effective.UnitId);                       // from the site layer
            Assert.Equal(TimeSpan.FromMilliseconds(100), effective.PollInterval);   // from the shipped layer
            Assert.Equal("--plc 127.0.0.1:1502", config.MachineLinkOverride);

            // The merged IConfiguration follows the same order.
            Assert.Equal("127.0.0.1", config.Configuration["MachineLink:Host"]);
            Assert.Equal("7", config.Configuration["MachineLink:UnitId"]);
            Assert.Equal("00:00:03.000", config.Configuration["MachineLink:ConnectTimeout"]);
        }

        [Fact]
        public void SiteOverridesShipped_WithoutCommandLine()
        {
            WriteSite(@"{ ""MachineLink"": { ""Host"": ""plc-line2"", ""Port"": 5020, ""Enabled"": false } }");
            var config = Create();
            Assert.Null(config.MachineLinkOverride);
            Assert.Equal("plc-line2", config.MachineLink.Host);
            Assert.Equal(5020, config.MachineLink.Port);
            Assert.False(config.MachineLink.Enabled);
        }

        [Fact]
        public void CommandLineOff_DisablesForTheSessionOnly()
        {
            var config = Create("--plc", "off");
            Assert.False(config.MachineLink.Enabled);
            Assert.True(config.SavedMachineLink.Enabled);
            Assert.True(ReadSite()["MachineLink"]["Enabled"].GetValue<bool>());
        }

        [Fact]
        public void CommandLineParser_HandlesHostPortAndOff()
        {
            var keys = CommandLineOverrides.ParseMachineLink(new[] { "--source", "tcp:127.0.0.1:5555", "--plc", "10.1.2.3" }, out string d);
            Assert.Equal("10.1.2.3", keys["Host"]);
            Assert.False(keys.ContainsKey("Port"));
            Assert.Equal("--plc 10.1.2.3", d);

            keys = CommandLineOverrides.ParseMachineLink(new[] { "--PLC", "plc:600" }, out _);
            Assert.Equal("plc", keys["Host"]);
            Assert.Equal("600", keys["Port"]);

            keys = CommandLineOverrides.ParseMachineLink(new[] { "--plc", "OFF" }, out _);
            Assert.Equal("false", keys["Enabled"]);
            Assert.False(keys.ContainsKey("Host"));

            keys = CommandLineOverrides.ParseMachineLink(new string[0], out d);
            Assert.Empty(keys);
            Assert.Null(d);
        }

        [Fact]
        public void CommandLineParser_TraverseSettingsOffByDefault()
        {
            Assert.False(CommandLineOverrides.ParseTraverseSettings(null));
            Assert.False(CommandLineOverrides.ParseTraverseSettings(new[] { "--source", "tcp:127.0.0.1:5555", "--plc", "off" }));
            Assert.True(CommandLineOverrides.ParseTraverseSettings(new[] { "--source", "tcp:127.0.0.1:5555", "--Traverse-Settings" }));
        }

        // ---------------------------------------------------------------- first run

        [Fact]
        public void FirstRun_CreatesSiteFileWithMainFields()
        {
            Assert.False(File.Exists(_sitePath));

            var config = Create();

            Assert.True(File.Exists(_sitePath));
            JsonObject section = (JsonObject)ReadSite()["MachineLink"];
            Assert.Equal(MachineLinkConfig.MainKeys.OrderBy(k => k), section.Select(kv => kv.Key).OrderBy(k => k));
            Assert.Equal("192.168.3.5", section["Host"].GetValue<string>());
            Assert.Equal(502, section["Port"].GetValue<int>());
            Assert.Equal(1, section["UnitId"].GetValue<int>());
            Assert.Equal(10, section["RunStatusRegister"].GetValue<int>());
            Assert.Equal("00:00:00.100", section["PollInterval"].GetValue<string>());
            Assert.True(section["Enabled"].GetValue<bool>());
            Assert.Contains(_log, m => m.Contains("created site file"));

            // A second start reads it back unchanged.
            string before = File.ReadAllText(_sitePath);
            var again = Create();
            Assert.Equal(before, File.ReadAllText(_sitePath));
            Assert.Equal("192.168.3.5", again.SavedMachineLink.Host);
        }

        [Fact]
        public void ShippedFileMissing_UsesFallbackAndLogs()
        {
            File.Delete(_shippedPath);
            var config = Create();
            Assert.False(config.MachineLink.Enabled);
            Assert.Equal("", config.MachineLink.Host);
            Assert.Contains(_log, m => m.Contains("shipped defaults") && m.Contains("ConfigFallbacks"));
        }

        // ---------------------------------------------------------------- fallback on invalid values

        [Fact]
        public void InvalidSiteValues_AreLoggedAndFallBackPerKey()
        {
            WriteSite(@"{ ""MachineLink"": {
                ""Host"": ""10.0.0.9"",
                ""Port"": ""abc"",
                ""UnitId"": 300,
                ""PollInterval"": ""00:00:00"",
                ""RunStatusRegister"": 12
            } }");

            var config = Create();
            MachineLinkOptions o = config.SavedMachineLink;

            Assert.Equal("10.0.0.9", o.Host);       // valid keys still apply
            Assert.Equal(12, o.RunStatusRegister);
            Assert.Equal(502, o.Port);              // invalid keys keep the shipped value
            Assert.Equal(1, o.UnitId);
            Assert.Equal(TimeSpan.FromMilliseconds(100), o.PollInterval);
            Assert.Contains(_log, m => m.Contains("MachineLink:Port") && m.Contains("ignored"));
            Assert.Contains(_log, m => m.Contains("MachineLink:UnitId") && m.Contains("ignored"));
            Assert.Contains(_log, m => m.Contains("MachineLink:PollInterval") && m.Contains("ignored"));
            o.Validate();
        }

        [Fact]
        public void EmptyHostWhileEnabled_FallsBack()
        {
            WriteSite(@"{ ""MachineLink"": { ""Host"": """" } }");
            var config = Create();
            Assert.Equal("192.168.3.5", config.MachineLink.Host);
            Assert.Contains(_log, m => m.Contains("MachineLink:Host"));
        }

        [Fact]
        public void BlankCommandLineValue_IsIgnored()
        {
            var config = Create("--plc", " ");
            Assert.Null(config.MachineLinkOverride);
            Assert.Equal("192.168.3.5", config.MachineLink.Host);
        }

        [Fact]
        public void BindLayer_InvalidKey_KeepsLowerLayerValue()
        {
            var start = new MachineLinkOptions { Host = "10.0.0.1", Port = 502 };
            var layer = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new[]
                {
                    new KeyValuePair<string, string>("Host", ""),
                    new KeyValuePair<string, string>("Port", "70000"),
                    new KeyValuePair<string, string>("UnitId", "3"),
                })
                .Build();
            var log = new List<string>();
            MachineLinkOptions o = MachineLinkConfig.BindLayer(start, layer, "test", log.Add);
            Assert.Equal("10.0.0.1", o.Host);
            Assert.Equal(502, o.Port);
            Assert.Equal(3, o.UnitId);
            Assert.Equal(2, log.Count);
        }

        [Fact]
        public void LockedFile_SaveIsRefused_UnknownKeysNotLost()
        {
            WriteSite(@"{ ""Other"": { ""X"": 1 }, ""MachineLink"": { ""Host"": ""10.0.0.5"" } }");
            var config = Create();
            MachineLinkOptions o = config.SavedMachineLink;
            o.Host = "10.0.0.6";
            using (new FileStream(_sitePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.False(config.SaveMachineLink(o).Success);
            Assert.Equal(1, ReadSite()["Other"]["X"].GetValue<int>());
            Assert.True(config.SaveMachineLink(o).Success);
            Assert.Equal(1, ReadSite()["Other"]["X"].GetValue<int>());
            Assert.Equal("10.0.0.6", ReadSite()["MachineLink"]["Host"].GetValue<string>());
        }

        [Fact]
        public void CorruptSiteFile_RecoversFromBackup()
        {
            WriteSite(@"{ ""MachineLink"": { ""Host"": ""10.0.0.1"" } }");
            File.WriteAllText(_sitePath + ".bak", @"{ ""MachineLink"": { ""Host"": ""10.0.0.2"" } }");
            File.WriteAllBytes(_sitePath, new byte[64]);   // power cut: NUL-filled

            var config = Create();

            Assert.Equal("10.0.0.2", config.SavedMachineLink.Host);
            Assert.Equal("10.0.0.2", ReadSite()["MachineLink"]["Host"].GetValue<string>());
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_sitePath), "appsettings.corrupt-*.json"));
            Assert.Contains(_log, m => m.Contains("recovered from appsettings.json.bak"));
        }

        [Fact]
        public void CorruptSiteFile_WithoutBackup_StartsWithDefaultsAndKeepsCopy()
        {
            WriteSite("{ \"MachineLink\": { \"Host\": ");   // truncated
            var config = Create();
            Assert.Equal("192.168.3.5", config.MachineLink.Host);
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_sitePath), "appsettings.corrupt-*.json"));
            Assert.Equal("192.168.3.5", ReadSite()["MachineLink"]["Host"].GetValue<string>());   // re-created
        }

        // ---------------------------------------------------------------- save

        [Fact]
        public void Save_PreservesUnknownKeysSectionsAndCase()
        {
            WriteSite(@"{
  // technician note
  ""Paths"": { ""Export"": ""D:\\exports"", ""Nested"": { ""A"": [1, 2, 3] } },
  ""machinelink"": { ""host"": ""10.0.0.5"", ""Custom"": ""keep me"", ""KeepAliveTime"": ""00:00:07.000"" },
  ""TopLevel"": 42,
}");
            var config = Create();
            Assert.Equal("10.0.0.5", config.SavedMachineLink.Host);
            Assert.Equal(TimeSpan.FromSeconds(7), config.SavedMachineLink.KeepAliveTime);

            MachineLinkOptions o = config.SavedMachineLink;
            o.Host = "10.0.0.6";
            o.MinRunTime = TimeSpan.FromSeconds(2.5);
            Assert.True(config.SaveMachineLink(o).Success);

            JsonObject doc = ReadSite();
            Assert.Equal(@"D:\exports", doc["Paths"]["Export"].GetValue<string>());
            Assert.Equal(3, doc["Paths"]["Nested"]["A"].AsArray().Count);
            Assert.Equal(42, doc["TopLevel"].GetValue<int>());

            JsonObject section = (JsonObject)doc["machinelink"];
            Assert.NotNull(section);
            Assert.Null(doc["MachineLink"]);                      // same section, not a second one
            Assert.Equal("keep me", section["Custom"].GetValue<string>());
            var hostKeys = section.Where(kv => string.Equals(kv.Key, "host", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Single(hostKeys);                               // existing key updated, not duplicated
            Assert.Equal("10.0.0.6", hostKeys[0].Value.GetValue<string>());
            Assert.Equal("00:00:07.000", section["KeepAliveTime"].GetValue<string>());
            Assert.Equal("00:00:02.500", section["MinRunTime"].GetValue<string>());   // differs from shipped -> written
            Assert.Null(section["RequestTimeout"]);                // unchanged, not in the file -> not added

            // Round trip through a fresh service.
            var again = Create();
            Assert.Equal("10.0.0.6", again.SavedMachineLink.Host);
            Assert.Equal(TimeSpan.FromSeconds(2.5), again.SavedMachineLink.MinRunTime);
        }

        [Fact]
        public void Save_IsAtomic_KeepsBackupAndRaisesChanged()
        {
            var config = Create("--plc", "127.0.0.1");
            string first = File.ReadAllText(_sitePath);
            int changed = 0;
            config.MachineLinkChanged += (s, e) => changed++;

            MachineLinkOptions o = config.SavedMachineLink;
            o.Port = 1502;
            Assert.True(config.SaveMachineLink(o).Success);

            Assert.Equal(1, changed);
            Assert.Equal(first, File.ReadAllText(_sitePath + ".bak"));   // previous good copy
            Assert.False(File.Exists(_sitePath + ".tmp"));
            Assert.Equal(1502, ReadSite()["MachineLink"]["Port"].GetValue<int>());
            Assert.Equal(1502, config.SavedMachineLink.Port);
            Assert.Equal("127.0.0.1", config.MachineLink.Host);          // CLI still wins after a save
            Assert.Equal(1502, config.MachineLink.Port);
        }

        [Fact]
        public void Save_InvalidOptions_IsRejectedAndFileUntouched()
        {
            var config = Create();
            string before = File.ReadAllText(_sitePath);
            int changed = 0;
            config.MachineLinkChanged += (s, e) => changed++;

            MachineLinkOptions o = config.SavedMachineLink;
            o.Host = "";
            ConfigSaveResult r = config.SaveMachineLink(o);

            Assert.False(r.Success);
            Assert.Contains("Host", r.Error);
            Assert.Equal(before, File.ReadAllText(_sitePath));
            Assert.Equal(0, changed);
            Assert.Equal("192.168.3.5", config.SavedMachineLink.Host);
        }

        [Fact]
        public void Save_WhenFileIsLocked_FailsAndLeavesPreviousFile()
        {
            var config = Create();
            string before = File.ReadAllText(_sitePath);
            MachineLinkOptions o = config.SavedMachineLink;
            o.Host = "10.9.9.9";

            ConfigSaveResult r;
            using (new FileStream(_sitePath, FileMode.Open, FileAccess.Read, FileShare.None))
                r = config.SaveMachineLink(o);

            Assert.False(r.Success);
            Assert.Equal(before, File.ReadAllText(_sitePath));
            Assert.False(File.Exists(_sitePath + ".tmp"));
            Assert.Equal("192.168.3.5", config.SavedMachineLink.Host);   // in-memory state unchanged too
        }

        [Fact]
        public void InterruptedSave_LeftoverTmpIsIgnoredWhenMainIsGood()
        {
            var config = Create();
            File.WriteAllText(_sitePath + ".tmp", "{ \"MachineLink\": { \"Host\": \"half");   // crash mid-write
            var again = Create();
            Assert.Equal("192.168.3.5", again.SavedMachineLink.Host);
            Assert.False(File.Exists(_sitePath + ".tmp"));
        }

        [Fact]
        public void InterruptedSave_MainMissing_RecoversFromTmp()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_sitePath));
            File.WriteAllText(_sitePath + ".tmp", @"{ ""MachineLink"": { ""Host"": ""10.0.0.77"" } }");
            var config = Create();
            Assert.Equal("10.0.0.77", config.SavedMachineLink.Host);
            Assert.True(File.Exists(_sitePath));
        }

        [Fact]
        public void SavedFile_IsValidJsonWithCrLf()
        {
            Create();
            string text = File.ReadAllText(_sitePath, Encoding.UTF8);
            using (JsonDocument.Parse(text)) { }
            Assert.Contains("\r\n", text);
            Assert.DoesNotContain("\r\r", text);
        }
    }
}
