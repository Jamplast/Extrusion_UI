using ExtrusionUI.Infrastructure;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ExtrusionUI.Logic.FileOperations
{
    public interface ICsvService
    {
        void SaveSettings(HashSet<DataListXY> dataList, string spoolNumber, string description);

        /// <summary>Path for a new captures raw binary spool file (in the spool data directory).</summary>
        string NewCaptureSpoolPath(string spoolNumber);

        /// <summary>
        /// Streams a capture spool file to the spool CSV (same file name pattern as SaveSettings). Returns the CSV path or null.
        /// With <paramref name="qc"/>, also writes the QC summary sidecar "&lt;csv name&gt;.qc.csv" (one header row, one value row).
        /// </summary>
        string SaveSpool(string spoolPath, string spoolNumber, string description, bool deleteSpoolFile = true, DateTime? fileDate = null,
                         ExtrusionUI.Infrastructure.Capture.SpoolQcSnapshot qc = null, DateTime? qcStart = null, TimeSpan? qcDuration = null);

        /// <summary>Exports capture spool files left by a close or crash mid-capture (skips files still open for writing). Returns CSVs written.</summary>
        int RecoverOrphanSpools();
    }
}
