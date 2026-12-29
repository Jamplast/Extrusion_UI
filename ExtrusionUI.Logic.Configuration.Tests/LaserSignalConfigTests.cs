using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using ExtrusionUI.Infrastructure.Capture;
using Xunit;

namespace ExtrusionUI.Logic.Configuration.Tests
{
    /// <summary>LaserSignal section: shipped defaults, built-in fallback, site override with per-key fallback, save.</summary>
    public sealed class LaserSignalConfigTests : IDisposable
    {
        private const string Shipped = @"{
  ""MachineLink"": { ""Enabled"": true, ""Host"": ""192.168.3.5"" },
  ""LaserSignal"": {
    ""_comment"": ""shipped"",
    ""MaxPairAge"": ""00:00:00.040"",
    ""StaleAfter"": ""00:00:00.300"",
    ""GapThreshold"": ""00:00:00.120"",
    ""StuckDetection"": true,
    ""StuckSamples"": 800,
    ""PlausibleMinFactor"": 0.25,
    ""PlausibleMaxFactor"": 2.5,
    ""PlausibleMinMm"": 0.2,
    ""PlausibleMaxMm"": 8.0
  }
}";

        private readonly string _dir, _shippedPath, _sitePath;
        private readonly List<string> _log = new List<string>();

        public LaserSignalConfigTests()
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

        private AppConfigService Create() => new AppConfigService(new ConfigPaths(_shippedPath, _sitePath), Array.Empty<string>(), m => { lock (_log) _log.Add(m); });

        [Fact]
        public void Shipped_values_are_bound()
        {
            var o = Create().LaserSignal;
            Assert.Equal(TimeSpan.FromMilliseconds(40), o.MaxPairAge);
            Assert.Equal(TimeSpan.FromMilliseconds(300), o.StaleAfter);
            Assert.Equal(TimeSpan.FromMilliseconds(120), o.GapThreshold);
            Assert.Equal(800, o.StuckSamples);
            Assert.Equal(0.25, o.PlausibleMinFactor);
            Assert.Equal(8.0, o.PlausibleMaxMm);
        }

        [Fact]
        public void Missing_section_uses_the_fallback()
        {
            File.WriteAllText(_shippedPath, @"{ ""MachineLink"": { ""Enabled"": false } }");
            var o = Create().LaserSignal;
            var f = ConfigFallbacks.LaserSignal();
            Assert.Equal(f.MaxPairAge, o.MaxPairAge);
            Assert.Equal(TimeSpan.FromMilliseconds(50), o.MaxPairAge);
            Assert.Equal(TimeSpan.FromMilliseconds(250), o.StaleAfter);
            Assert.Equal(400, o.StuckSamples);
            f.Validate();
        }

        [Fact]
        public void Site_override_with_an_invalid_key_keeps_the_lower_layer_for_that_key()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_sitePath));
            File.WriteAllText(_sitePath, @"{ ""MachineLink"": { ""Enabled"": false }, ""LaserSignal"": { ""StuckDetection"": false, ""StaleAfter"": ""00:00:00.001"" } }");
            var o = Create().LaserSignal;
            Assert.False(o.StuckDetection);
            Assert.Equal(0, o.EffectiveStuckSamples);
            Assert.Equal(TimeSpan.FromMilliseconds(300), o.StaleAfter);      // invalid site value ignored: shipped value
            lock (_log) Assert.Contains(_log, l => l.Contains("LaserSignal:StaleAfter") && l.Contains("ignored"));
        }

        [Fact]
        public void Save_writes_the_site_file_and_raises_the_event()
        {
            var cfg = Create();
            int raised = 0;
            cfg.LaserSignalChanged += (s, e) => raised++;
            var o = cfg.LaserSignal;
            o.StuckSamples = 2000;
            o.GapThreshold = TimeSpan.FromMilliseconds(250);
            Assert.True(cfg.SaveLaserSignal(o).Success);
            Assert.Equal(1, raised);
            Assert.Equal(2000, cfg.LaserSignal.StuckSamples);
            var doc = JsonNode.Parse(File.ReadAllText(_sitePath));
            Assert.Equal(2000, (int)doc["LaserSignal"]["StuckSamples"]);
            Assert.Equal("00:00:00.250", (string)doc["LaserSignal"]["GapThreshold"]);
            Assert.Equal(2000, Create().LaserSignal.StuckSamples);           // reload

            o.PlausibleMinFactor = 2;                                         // invalid: refused, nothing written
            Assert.False(cfg.SaveLaserSignal(o).Success);
            Assert.Equal(1, raised);
        }
    }
}
