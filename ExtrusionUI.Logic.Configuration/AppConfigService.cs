using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using ExtrusionUI.Infrastructure.Capture;
using Jamplast.MachineLink;
using Microsoft.Extensions.Configuration;

namespace ExtrusionUI.Logic.Configuration
{
    /// <inheritdoc cref="IAppConfigService"/>
    public sealed class AppConfigService : IAppConfigService
    {
        private readonly object _gate = new object();
        private readonly Action<string> _log;
        private readonly IReadOnlyDictionary<string, string> _cliMachineLink;

        private JsonObject _shippedDoc;
        private JsonObject _siteDoc;
        private MachineLinkOptions _defaults;
        private MachineLinkOptions _saved;
        private MachineLinkOptions _effective;
        private IConfigurationRoot _configuration;
        private LineSpeedOptions _lsDefaults;
        private LineSpeedOptions _lsSaved;
        private LaserSignalOptions _lsigDefaults;
        private LaserSignalOptions _lsigSaved;

        public AppConfigService(ConfigPaths paths, string[] args, Action<string> log)
        {
            Paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _log = log;
            _cliMachineLink = CommandLineOverrides.ParseMachineLink(args, out string description);
            MachineLinkOverride = description;
            Load();
        }

        public ConfigPaths Paths { get; }
        public string MachineLinkOverride { get; }

        public IConfiguration Configuration { get { lock (_gate) return _configuration; } }
        public MachineLinkOptions MachineLink { get { lock (_gate) return _effective.Clone(); } }
        public MachineLinkOptions SavedMachineLink { get { lock (_gate) return _saved.Clone(); } }
        public MachineLinkOptions DefaultMachineLink { get { lock (_gate) return _defaults.Clone(); } }

        public event EventHandler MachineLinkChanged;

        public LineSpeedOptions LineSpeed { get { lock (_gate) return _lsSaved.Clone(); } }
        public LineSpeedOptions DefaultLineSpeed { get { lock (_gate) return _lsDefaults.Clone(); } }

        public event EventHandler LineSpeedChanged;

        public ConfigSaveResult SaveLineSpeed(LineSpeedOptions options)
        {
            if (options == null) return ConfigSaveResult.Fail("No options.");
            LineSpeedOptions copy = options.Clone();
            try
            {
                copy.Validate();
            }
            catch (ArgumentException ex)
            {
                return ConfigSaveResult.Fail(ex.Message);
            }

            lock (_gate)
            {
                LineSpeedOptions defaults = _lsDefaults;
                JsonObject written = null;
                bool ok = JsonConfigFile.Update(Paths.SiteFile, doc =>
                {
                    LineSpeedConfig.WriteTo(doc, copy, defaults);
                    written = doc;
                }, _log, out string error, Paths.GrantUsersModifyOnCreate);
                if (!ok) return ConfigSaveResult.Fail(error ?? "Save failed.");

                _siteDoc = written;
                _lsSaved = copy;
                RebuildConfiguration();
                Log("config: saved " + LineSpeedConfig.SectionName + " to " + Paths.SiteFile + " (" + LineSpeedConfig.Describe(_lsSaved) + ")");
            }

            try { LineSpeedChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Log("config: LineSpeedChanged handler failed: " + ex.Message); }
            return ConfigSaveResult.Ok();
        }

        public LaserSignalOptions LaserSignal { get { lock (_gate) return _lsigSaved.Clone(); } }
        public LaserSignalOptions DefaultLaserSignal { get { lock (_gate) return _lsigDefaults.Clone(); } }

        public event EventHandler LaserSignalChanged;

        public ConfigSaveResult SaveLaserSignal(LaserSignalOptions options)
        {
            if (options == null) return ConfigSaveResult.Fail("No options.");
            LaserSignalOptions copy = options.Clone();
            try
            {
                copy.Validate();
            }
            catch (ArgumentException ex)
            {
                return ConfigSaveResult.Fail(ex.Message);
            }

            lock (_gate)
            {
                LaserSignalOptions defaults = _lsigDefaults;
                JsonObject written = null;
                bool ok = JsonConfigFile.Update(Paths.SiteFile, doc =>
                {
                    LaserSignalConfig.WriteTo(doc, copy, defaults);
                    written = doc;
                }, _log, out string error, Paths.GrantUsersModifyOnCreate);
                if (!ok) return ConfigSaveResult.Fail(error ?? "Save failed.");

                _siteDoc = written;
                _lsigSaved = copy;
                RebuildConfiguration();
                Log("config: saved " + LaserSignalConfig.SectionName + " to " + Paths.SiteFile + " (" + LaserSignalConfig.Describe(_lsigSaved) + ")");
            }

            try { LaserSignalChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Log("config: LaserSignalChanged handler failed: " + ex.Message); }
            return ConfigSaveResult.Ok();
        }

        public ConfigSaveResult SaveMachineLink(MachineLinkOptions options)
        {
            if (options == null) return ConfigSaveResult.Fail("No options.");
            MachineLinkOptions copy = options.Clone();
            try
            {
                copy.Validate();
            }
            catch (ArgumentException ex)
            {
                return ConfigSaveResult.Fail(ex.Message);
            }

            lock (_gate)
            {
                MachineLinkOptions defaults = _defaults;
                JsonObject written = null;
                bool ok = JsonConfigFile.Update(Paths.SiteFile, doc =>
                {
                    MachineLinkConfig.WriteTo(doc, copy, defaults);
                    written = doc;
                }, _log, out string error, Paths.GrantUsersModifyOnCreate);
                if (!ok) return ConfigSaveResult.Fail(error ?? "Save failed.");

                _siteDoc = written;
                _saved = copy;
                _effective = MachineLinkConfig.BindLayer(_saved, CliSection(), "command line", _log);
                RebuildConfiguration();
                Log("config: saved " + MachineLinkConfig.SectionName + " to " + Paths.SiteFile + " (" + MachineLinkConfig.Describe(_saved) + ")"
                    + (MachineLinkOverride != null ? "; " + MachineLinkOverride + " still overrides it this session" : ""));
            }

            try { MachineLinkChanged?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { Log("config: MachineLinkChanged handler failed: " + ex.Message); }
            return ConfigSaveResult.Ok();
        }

        private void Load()
        {
            // 1. Shipped defaults (read-only).
            _shippedDoc = JsonConfigFile.TryRead(Paths.ShippedFile, out string shippedError);
            if (_shippedDoc == null)
            {
                Log("config: shipped defaults " + Paths.ShippedFile + " not usable (" + shippedError + "); using built-in fallback (ConfigFallbacks: machine link disabled until a PLC host is configured)");
                _shippedDoc = JsonConfigFile.NewObject();
            }
            _defaults = MachineLinkConfig.BindLayer(ConfigFallbacks.MachineLink(), Section(_shippedDoc), "shipped", _log);

            // 2. Site file (recovered from .bak/.tmp if needed; created on first run).
            _siteDoc = JsonConfigFile.Load(Paths.SiteFile, _log, out JsonFileState state);
            if (state == JsonFileState.Missing || state == JsonFileState.Unrecoverable)
            {
                JsonObject seed = MachineLinkConfig.CreateSiteDocument(_defaults);
                if (JsonConfigFile.Save(Paths.SiteFile, seed, _log, Paths.GrantUsersModifyOnCreate))
                    Log("config: " + (state == JsonFileState.Missing ? "created" : "re-created") + " site file " + Paths.SiteFile);
                _siteDoc = seed;
            }
            _saved = MachineLinkConfig.BindLayer(_defaults, Section(_siteDoc), "site", _log);

            // 3. Command line (this session only).
            _effective = MachineLinkConfig.BindLayer(_saved, CliSection(), "command line", _log);

            // Line speed: shipped < site (no command-line layer). Not seeded into the site file: the shipped defaults
            // (register addresses still to be verified on the PLC) stay in charge until a site saves its own values.
            _lsDefaults = LineSpeedConfig.BindLayer(ConfigFallbacks.LineSpeed(), Section(_shippedDoc, LineSpeedConfig.SectionName), "shipped", _log);
            _lsSaved = LineSpeedConfig.BindLayer(_lsDefaults, Section(_siteDoc, LineSpeedConfig.SectionName), "site", _log);

            // Laser signal checks: shipped < site (no command-line layer), not seeded into the site file either.
            _lsigDefaults = LaserSignalConfig.BindLayer(ConfigFallbacks.LaserSignal(), Section(_shippedDoc, LaserSignalConfig.SectionName), "shipped", _log);
            _lsigSaved = LaserSignalConfig.BindLayer(_lsigDefaults, Section(_siteDoc, LaserSignalConfig.SectionName), "site", _log);

            RebuildConfiguration();
            Log("config: machine link " + MachineLinkConfig.Describe(_effective)
                + (MachineLinkOverride != null ? " (" + MachineLinkOverride + " overrides the site file " + MachineLinkConfig.Describe(_saved) + ")" : ""));
        }

        private IConfiguration CliSection()
        {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(_cliMachineLink.Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value)))
                .Build();
        }

        private static IConfiguration Section(JsonObject doc)
            => ToConfiguration(doc).GetSection(MachineLinkConfig.SectionName);

        private static IConfiguration Section(JsonObject doc, string name)
            => ToConfiguration(doc).GetSection(name);

        private static IConfigurationRoot ToConfiguration(JsonObject doc)
        {
            var bytes = Encoding.UTF8.GetBytes(doc?.ToJsonString() ?? "{}");
            return new ConfigurationBuilder().AddJsonStream(new MemoryStream(bytes)).Build();
        }

        private void RebuildConfiguration()
        {
            _configuration = new ConfigurationBuilder()
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(_shippedDoc.ToJsonString())))
                .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(_siteDoc.ToJsonString())))
                .AddInMemoryCollection(_cliMachineLink.Select(kv => new KeyValuePair<string, string>(MachineLinkConfig.SectionName + ":" + kv.Key, kv.Value)))
                .Build();
        }

        private void Log(string message)
        {
            if (_log == null) return;
            try { _log(message); } catch { }
        }
    }
}
