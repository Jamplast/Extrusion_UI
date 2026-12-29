using System;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// The "LineSpeed" configuration section: where the PLC keeps the spool length counter and how to turn it into the
    /// line speed at the scanner. Read only (FC03) over the machine link's connection. Defaults come from the shipped
    /// appsettings.json (<see cref="ConfigFallbacks.LineSpeed"/> only if a value is missing or invalid there).
    /// </summary>
    public sealed class LineSpeedOptions
    {
        public const string SectionName = "LineSpeed";

        public bool Enabled { get; set; }

        /// <summary>Zero-based holding register of CurrentLength (%MD1201 = %MW2402/2403 on the Delta MC).</summary>
        public int CurrentLengthRegister { get; set; }

        /// <summary>SetLength (target spool length); -1 = not read.</summary>
        public int SetLengthRegister { get; set; }

        /// <summary>WheelLength (length added per wheel pulse); -1 = not read (resolution is then learned).</summary>
        public int WheelLengthRegister { get; set; }

        /// <summary>Order of the two words of a 32-bit value. Delta PLCs: low word first.</summary>
        public bool HighWordFirst { get; set; }

        /// <summary>True: the 32-bit values are REAL (float); false: DINT.</summary>
        public bool FloatValues { get; set; }

        /// <summary>Metres per counter unit (1 = the counter is in metres; 0.1 = decimetres).</summary>
        public double MetresPerCount { get; set; }

        public TimeSpan ReadInterval { get; set; }

        /// <summary>Sliding window of the speed estimate. Longer = steadier, slower to follow a speed change.</summary>
        public TimeSpan SpeedWindow { get; set; }

        /// <summary>No length change for this long (or 3 expected changes, if longer) = stopped.</summary>
        public TimeSpan StopTimeout { get; set; }

        /// <summary>A length step faster than this (m/min) is treated as a jump, not as movement.</summary>
        public double MaxLineSpeed { get; set; }

        /// <summary>Sample spacing above this (mm) is shown in orange.</summary>
        public double SpacingWarningMm { get; set; }

        public LineSpeedOptions Clone() => (LineSpeedOptions)MemberwiseClone();

        /// <summary>Throws <see cref="ArgumentException"/> with a short message when a value is out of range.</summary>
        public void Validate()
        {
            Check(CurrentLengthRegister >= 0 && CurrentLengthRegister <= 65534, "CurrentLengthRegister must be 0 to 65534.");
            Check(SetLengthRegister >= -1 && SetLengthRegister <= 65534, "SetLengthRegister must be -1 (off) or 0 to 65534.");
            Check(WheelLengthRegister >= -1 && WheelLengthRegister <= 65534, "WheelLengthRegister must be -1 (off) or 0 to 65534.");
            Check(MetresPerCount > 0 && MetresPerCount <= 1000 && !double.IsInfinity(MetresPerCount), "MetresPerCount must be above 0 and at most 1000.");
            Check(ReadInterval >= TimeSpan.FromMilliseconds(50) && ReadInterval <= TimeSpan.FromSeconds(10), "ReadInterval must be 50 ms to 10 s.");
            Check(SpeedWindow >= TimeSpan.FromSeconds(1) && SpeedWindow <= TimeSpan.FromMinutes(10), "SpeedWindow must be 1 s to 10 min.");
            Check(SpeedWindow >= ReadInterval + ReadInterval, "SpeedWindow must be at least two read intervals.");
            Check(StopTimeout >= TimeSpan.FromMilliseconds(500) && StopTimeout <= TimeSpan.FromMinutes(10), "StopTimeout must be 0.5 s to 10 min.");
            Check(MaxLineSpeed > 0 && MaxLineSpeed <= 100000, "MaxLineSpeed must be above 0 and at most 100000 m/min.");
            Check(SpacingWarningMm > 0 && SpacingWarningMm <= 100000, "SpacingWarningMm must be above 0.");
            // One request is capped at 125 registers; the block from the lowest to the highest register must fit.
            Check(BlockCount <= 125, "The length registers must lie within 125 registers of each other (one read).");
        }

        /// <summary>First register of the single read that covers every configured register.</summary>
        public int BlockStart
        {
            get
            {
                int s = CurrentLengthRegister;
                if (SetLengthRegister >= 0) s = Math.Min(s, SetLengthRegister);
                if (WheelLengthRegister >= 0) s = Math.Min(s, WheelLengthRegister);
                return s;
            }
        }

        /// <summary>Registers in that read (each value is two words).</summary>
        public int BlockCount
        {
            get
            {
                int e = CurrentLengthRegister;
                if (SetLengthRegister >= 0) e = Math.Max(e, SetLengthRegister);
                if (WheelLengthRegister >= 0) e = Math.Max(e, WheelLengthRegister);
                return e + 2 - BlockStart;
            }
        }

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new ArgumentException(message);
        }
    }
}
