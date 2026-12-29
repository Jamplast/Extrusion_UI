using ExtrusionUI.Infrastructure;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ExtrusionUI.Logic.Filament
{
    public interface IFilamentService
    {
        //string Description { get; set; }
        //string ActualDiameter { get; set; }
        //string NominalDiameter { get; set; }
        //string UpperLimit { get; set; }
        //string LowerLimit { get; set; }
        //string HighestValue { get; set; }
        //string LowestValue { get; set; }
        //string SpoolNumber { get; set; }
        //string SpoolRPM { get; set; }
        ConcurrentDictionary<string, string> FilamentServiceVariables { get; }

        event EventHandler DiameterChanged;
        event EventHandler PropertyChanged;
        event EventHandler StopWatchedTimeChanged;

        bool CaptureStarted { get; set; }

        /// <summary>Current (or last finished) capture's data store; null on --legacy-plot or before the first capture.</summary>
        ExtrusionUI.Infrastructure.Capture.CaptureStore Capture { get; }

        /// <summary>
        /// 0 in spec, 1 caution (at/over upper or lower limit), 2 out of spec (at/over OOS limit), from every sample of the
        /// last second (ingest engine path). Drives the X/Y diameter text colour.
        /// </summary>
        int XSpecLevel { get; }
        int YSpecLevel { get; }

        /// <summary>0 ok, 2 ovality |X-Y| at/over the ovality limit within the last second (any sample pair).</summary>
        int OvalitySpecLevel { get; }

        /// <summary>
        /// Diameter samples received per axis since start (ingest consumer thread increments; monotonic). Feed for the
        /// sample-rate meter. Counted whether or not a capture is running.
        /// </summary>
        long XSampleCount { get; }
        long YSampleCount { get; }

        /// <summary>
        /// True when axis 0 (X) / 1 (Y) has had no sample for about 1 s, or none yet. The scanner has been seen to stop
        /// sending one axis while the other continues; anything per-axis can use this to show "no data" instead of
        /// stale values. Cheap; safe from any thread.
        /// </summary>
        bool IsAxisStale(int axis);

        /// <summary>Laser signal thresholds in use (a copy).</summary>
        ExtrusionUI.Infrastructure.Capture.LaserSignalOptions LaserSignal { get; }

        /// <summary>Applies new laser signal thresholds (any thread; takes effect within one batch).</summary>
        void ApplyLaserSignal(ExtrusionUI.Infrastructure.Capture.LaserSignalOptions options);

        /// <summary>
        /// Stopwatch.GetTimestamp() of the last valid sample (plausible and not frozen) of axis 0 (X) / 1 (Y); 0 = none yet.
        /// The display shows "NO SIGNAL" when it is older than LaserSignal.StaleAfter.
        /// </summary>
        long LastValidSampleQpc(int axis);

        /// <summary>Stopwatch timestamp of the last implausible sample (zero, negative, out of band) of the axis; 0 = none.</summary>
        long LastInvalidSampleQpc(int axis);

        /// <summary>Implausible samples of the axis since start (not displayed, not stored, not in QC).</summary>
        long InvalidSampleCount(int axis);

        /// <summary>True while the axis repeats the same raw value beyond LaserSignal.StuckSamples (frozen sensor).</summary>
        bool IsAxisStuck(int axis);

        /// <summary>QC metrics of the current (or last finished) spool, refreshed at most 50x/s while capturing.</summary>
        ExtrusionUI.Infrastructure.Capture.SpoolQcSnapshot QcSnapshot { get; }
        bool IsSimulationModeActive { get; set; }

        void SaveHistoricalData(HashSet<DataListXY> dataPoints);
        void SaveXmlData();

        Stopwatch DurationClock { get; }

        string RemainingTime { get; }

    }
}
