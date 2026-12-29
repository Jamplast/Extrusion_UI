using System;
using Jamplast.MachineLink;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// The ONLY built-in configuration values, used when the shipped appsettings.json is missing or a value in it is
    /// invalid (logged when that happens). Site defaults (PLC address, port, ...) belong in the shipped appsettings.json,
    /// never in code. With no PLC host known the machine link stays disabled until one is configured.
    /// </summary>
    public static class ConfigFallbacks
    {
        public static MachineLinkOptions MachineLink() => new MachineLinkOptions
        {
            Enabled = false,
            Host = "",
            // Everything else: the library's own defaults (port 502, unit 1, register 10, 100 ms poll, ...).
        };

        /// <summary>Delta DVP50MC length counter (%MD1200..1202 = %MW2400..2405), as in the shipped file.</summary>
        public static LineSpeedOptions LineSpeed() => new LineSpeedOptions
        {
            Enabled = true,
            CurrentLengthRegister = 2402,
            SetLengthRegister = 2404,
            WheelLengthRegister = 2400,
            HighWordFirst = false,
            FloatValues = false,
            MetresPerCount = 1.0,
            ReadInterval = TimeSpan.FromMilliseconds(250),
            SpeedWindow = TimeSpan.FromSeconds(10),
            StopTimeout = TimeSpan.FromSeconds(5),
            MaxLineSpeed = 1500,
            SpacingWarningMm = 1.0,
        };

        /// <summary>Laser axis dropout handling, as in the shipped file.</summary>
        public static ExtrusionUI.Infrastructure.Capture.LaserSignalOptions LaserSignal() => new ExtrusionUI.Infrastructure.Capture.LaserSignalOptions
        {
            MaxPairAge = TimeSpan.FromMilliseconds(50),
            StaleAfter = TimeSpan.FromMilliseconds(250),
            GapThreshold = TimeSpan.FromMilliseconds(100),
            StuckDetection = true,
            StuckSamples = 400,
            PlausibleMinFactor = 0.2,
            PlausibleMaxFactor = 3.0,
            PlausibleMinMm = 0.1,
            PlausibleMaxMm = 10.0,
        };
    }
}
