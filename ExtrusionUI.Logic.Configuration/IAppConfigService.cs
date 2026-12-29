using System;
using Jamplast.MachineLink;
using Microsoft.Extensions.Configuration;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// Application configuration, one singleton. Layers, later wins:
    ///   1. appsettings.json next to the exe (shipped defaults; <see cref="ConfigFallbacks"/> if it is missing)
    ///   2. %ProgramData%\ExtrusionUI\appsettings.json (site file; created on first run; written by the Config screen)
    ///   3. command line (--plc HOST[:PORT]|off; this session only, never saved)
    /// Invalid values are logged and the value of the layer below is used, so the app always starts.
    /// New sections: add a typed property + Save method here (see MachineLink) and a section view model on the Config screen.
    /// </summary>
    public interface IAppConfigService
    {
        ConfigPaths Paths { get; }

        /// <summary>All layers merged (for sections that do not have a typed accessor yet). Rebuilt after each save.</summary>
        IConfiguration Configuration { get; }

        /// <summary>Effective machine link options (all layers, including the command line). A copy.</summary>
        MachineLinkOptions MachineLink { get; }

        /// <summary>Shipped + site, without the command line: what the Config screen edits and saves. A copy.</summary>
        MachineLinkOptions SavedMachineLink { get; }

        /// <summary>Shipped defaults (or the fallback). A copy.</summary>
        MachineLinkOptions DefaultMachineLink { get; }

        /// <summary>The command-line override in effect for MachineLink (e.g. "--plc 10.0.0.5:502"), or null.</summary>
        string MachineLinkOverride { get; }

        /// <summary>
        /// Validates, writes the site file atomically (other keys and sections preserved) and raises
        /// <see cref="MachineLinkChanged"/> with the new effective options. Never throws.
        /// </summary>
        ConfigSaveResult SaveMachineLink(MachineLinkOptions options);

        /// <summary>Raised after a successful save (on the saving thread).</summary>
        event EventHandler MachineLinkChanged;

        /// <summary>Effective line speed options (shipped + site; no command-line layer). A copy.</summary>
        LineSpeedOptions LineSpeed { get; }

        /// <summary>Shipped defaults (or the fallback). A copy.</summary>
        LineSpeedOptions DefaultLineSpeed { get; }

        /// <summary>Validates, writes the site file atomically and raises <see cref="LineSpeedChanged"/>. Never throws.</summary>
        ConfigSaveResult SaveLineSpeed(LineSpeedOptions options);

        /// <summary>Raised after a successful save of the LineSpeed section (on the saving thread).</summary>
        event EventHandler LineSpeedChanged;

        /// <summary>Effective laser signal options (shipped + site; no command-line layer). A copy.</summary>
        ExtrusionUI.Infrastructure.Capture.LaserSignalOptions LaserSignal { get; }

        /// <summary>Shipped defaults (or the fallback). A copy.</summary>
        ExtrusionUI.Infrastructure.Capture.LaserSignalOptions DefaultLaserSignal { get; }

        /// <summary>Validates, writes the site file atomically and raises <see cref="LaserSignalChanged"/>. Never throws.</summary>
        ConfigSaveResult SaveLaserSignal(ExtrusionUI.Infrastructure.Capture.LaserSignalOptions options);

        /// <summary>Raised after a successful save of the LaserSignal section (on the saving thread).</summary>
        event EventHandler LaserSignalChanged;
    }

    public sealed class ConfigSaveResult
    {
        private ConfigSaveResult(bool success, string error) { Success = success; Error = error; }

        public bool Success { get; }
        public string Error { get; }

        public static ConfigSaveResult Ok() => new ConfigSaveResult(true, null);
        public static ConfigSaveResult Fail(string error) => new ConfigSaveResult(false, error);
    }
}
