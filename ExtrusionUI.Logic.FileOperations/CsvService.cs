using ExtrusionUI.Infrastructure;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ExtrusionUI.Logic.FileOperations
{
    public class CsvService : ICsvService
    {
        IFileService _fileService;
        List<DataListXY> DataList { get; }


        public CsvService(IFileService fileService)
        {
            _fileService = fileService;
        }

        public string NewCaptureSpoolPath(string spoolNumber) =>
            System.IO.Path.Combine(_fileService.EnvironmentDirectory,
                "capture_Spool" + spoolNumber + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".bin");

        public int RecoverOrphanSpools()
        {
            int recovered = 0;
            string[] files;
            try { files = System.IO.Directory.GetFiles(_fileService.EnvironmentDirectory, "capture_Spool*_*.bin"); }
            catch { return 0; }

            foreach (string path in files)
            {
                // A spool being written by a running capture (this or another instance) refuses a read-share-only open.
                try { using (new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read)) { } }
                catch { continue; }

                // capture_Spool{n}_{yyyyMMdd_HHmmss}.bin
                string name = System.IO.Path.GetFileNameWithoutExtension(path);
                int us = name.IndexOf('_', "capture_Spool".Length);
                if (us < 0) continue;
                string spoolNumber = name.Substring("capture_Spool".Length, us - "capture_Spool".Length);
                DateTime? started = DateTime.TryParseExact(name.Substring(us + 1), "yyyyMMdd_HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime d) ? d : (DateTime?)null;

                if (new System.IO.FileInfo(path).Length == 0) { try { System.IO.File.Delete(path); } catch { } continue; }
                _fileService.AppendLog("recovering unfinished capture " + path);
                if (SaveSpool(path, spoolNumber, "recovered", true, started) != null) recovered++;
            }
            return recovered;
        }

        public string SaveSpool(string spoolPath, string spoolNumber, string description, bool deleteSpoolFile = true, DateTime? fileDate = null,
                                ExtrusionUI.Infrastructure.Capture.SpoolQcSnapshot qc = null, DateTime? qcStart = null, TimeSpan? qcDuration = null)
        {
            DateTime d = fileDate ?? DateTime.Now;
            string fileName = d.Month.ToString("00") + "-" + d.Day.ToString("00") + "-" + d.Year.ToString("0000") +
                "_" + description + "_" + "Spool" + spoolNumber + ".csv";
            string csvPath = System.IO.Path.Combine(_fileService.EnvironmentDirectory, fileName);
            // Never overwrite an earlier CSV (same day + same spool number + same description): add the time.
            if (System.IO.File.Exists(csvPath))
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(fileName) + "_" + d.ToString("HHmmss");
                csvPath = System.IO.Path.Combine(_fileService.EnvironmentDirectory, stem + ".csv");
                for (int n = 2; System.IO.File.Exists(csvPath); n++)
                    csvPath = System.IO.Path.Combine(_fileService.EnvironmentDirectory, stem + "_" + n + ".csv");
                fileName = System.IO.Path.GetFileName(csvPath);
            }
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long rows = ExtrusionUI.Infrastructure.Capture.CaptureStore.ExportCsv(spoolPath, csvPath);
                _fileService.AppendLog("spool CSV " + fileName + ": " + rows + " rows in " + sw.ElapsedMilliseconds + " ms");
                // Also for a spool without a single valid sample (silent laser): the sidecar then records 0 % coverage.
                if (qc != null && (qc.HasData || qc.ElapsedSeconds > 0))
                    SaveQcSidecar(csvPath, spoolNumber, qc, qcStart ?? d, qcDuration);
                if (deleteSpoolFile)
                    System.IO.File.Delete(spoolPath);
                return csvPath;
            }
            catch (Exception e)
            {
                // Keep the .bin on failure so the data can be exported again.
                _fileService.AppendLog("spool CSV export failed (" + spoolPath + "): " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// "&lt;csv name&gt;.qc.csv" next to the spool CSV: one header row and one value row of the final QC snapshot
        /// (invariant culture, mm). Never overwrites (adds _2, _3 like the CSV). Failure is logged, never thrown.
        /// </summary>
        private void SaveQcSidecar(string csvPath, string spoolNumber, ExtrusionUI.Infrastructure.Capture.SpoolQcSnapshot q,
                                   DateTime start, TimeSpan? duration)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(csvPath);
                string stem = System.IO.Path.GetFileNameWithoutExtension(csvPath);
                string path = System.IO.Path.Combine(dir, stem + ".qc.csv");
                for (int n = 2; System.IO.File.Exists(path); n++)
                    path = System.IO.Path.Combine(dir, stem + "_" + n + ".qc.csv");

                var c = System.Globalization.CultureInfo.InvariantCulture;
                var h = new StringBuilder(2048);
                var v = new StringBuilder(2048);
                void Col(string name, string value) { if (h.Length > 0) { h.Append(','); v.Append(','); } h.Append(name); v.Append(value); }
                string F(double x, string f) => double.IsNaN(x) || double.IsInfinity(x) ? "" : x.ToString(f, c);
                void Stat(string axis, ExtrusionUI.Infrastructure.Capture.QcStat s)
                {
                    Col(axis + "_count", s.Count.ToString(c));
                    Col(axis + "_mean_mm", F(s.Mean, "0.00000"));
                    Col(axis + "_sigma_mm", F(s.StdDev, "0.00000"));
                    Col(axis + "_min_mm", F(s.Min, "0.0000"));
                    Col(axis + "_max_mm", F(s.Max, "0.0000"));
                }

                Col("spool", spoolNumber);
                Col("start", start.ToString("yyyy-MM-dd HH:mm:ss", c));
                Col("duration_s", duration.HasValue ? duration.Value.TotalSeconds.ToString("0.0", c) : "");
                Col("upper_mm", F(q.Upper, "0.0000"));
                Col("lower_mm", F(q.Lower, "0.0000"));
                Col("oos_high_mm", F(q.OutUpper, "0.0000"));
                Col("oos_low_mm", F(q.OutLower, "0.0000"));
                Col("ovality_limit_mm", F(q.OvalityLimit, "0.0000"));
                Col("pairs", q.Pairs.ToString(c));
                Stat("x", q.X); Stat("y", q.Y); Stat("d", q.D); Stat("o", q.O);
                Col("in_tolerance_pct", F(q.InTolerancePct, "0.000"));
                Col("oos_pct", F(q.OutOfSpecPct, "0.000"));
                Col("cp", F(q.Cp, "0.000"));
                Col("cpk", F(q.Cpk, "0.000"));
                Col("excursions", q.Excursions.ToString(c));
                Col("oos_samples", q.OutOfSpecSamples.ToString(c));
                Col("ovality_over_pct", F(q.OvalityOverPct, "0.000"));
                Col("ovality_max_mm", F(q.OvalityMax, "0.0000"));
                Col("status", q.StatusText);
                Col("hist_low_mm", F(q.HistogramLow, "0.0000"));
                Col("hist_high_mm", F(q.HistogramHigh, "0.0000"));
                Col("hist_under", q.HistogramUnder.ToString(c));
                Col("hist_over", q.HistogramOver.ToString(c));
                int[] bins = q.HistogramBins;
                for (int i = 0; i < bins.Length; i++) Col("hist_" + i.ToString("00", c), bins[i].ToString(c));
                // Laser signal quality (appended; earlier columns unchanged): implausible and frozen samples, gaps between
                // valid samples above the gap threshold, % of the spool time covered by valid samples.
                void Signal(string axis, ExtrusionUI.Infrastructure.Capture.QcSignal s)
                {
                    Col(axis + "_invalid_samples", s.Invalid.ToString(c));
                    Col(axis + "_stuck_s", F(s.StuckSeconds, "0.000"));
                    Col(axis + "_gap_count", s.GapCount.ToString(c));
                    Col(axis + "_gap_total_s", F(s.GapTotalSeconds, "0.000"));
                    Col(axis + "_gap_longest_s", F(s.GapLongestSeconds, "0.000"));
                    Col(axis + "_coverage_pct", F(s.CoveragePct, "0.00"));
                }
                Signal("x", q.XSignal); Signal("y", q.YSignal);

                h.Append("\r\n").Append(v).Append("\r\n");
                System.IO.File.WriteAllText(path, h.ToString());
                _fileService.AppendLog("spool QC " + System.IO.Path.GetFileName(path) + ": " + q.StatusText);
            }
            catch (Exception e)
            {
                _fileService.AppendLog("spool QC sidecar failed (" + csvPath + "): " + e.Message);
            }
        }

        public void SaveSettings(HashSet<DataListXY> dataList, string spoolNumber, string description)
        {
            lock (this)
            {
                StringBuilder stringBuilderCsv = new StringBuilder();
                stringBuilderCsv.Append("Timestamp, Diameter,\r\n");

                //dataList can be cleared by another thread which causes error's when casting dataList.ToList()
                //Using try catch for until another way is figured out. Maybe a concurrent queue would solve that?
                try
                {
                    foreach (DataListXY list in dataList.ToList())
                    {
                        stringBuilderCsv.Append(list.X.ToString() + "," + list.Y.ToString() + ",\r\n");
                    }

                    string csvString = stringBuilderCsv.ToString();
                    csvString = csvString.TrimEnd(','); //remove trailing comma

                    string fileName = DateTime.Now.Month.ToString("00") + "-" + DateTime.Now.Day.ToString("00") + "-" + DateTime.Now.Year.ToString("0000") +
                        "_" + description + "_" + "Spool" + spoolNumber + ".csv";

                    _fileService.WriteFile(_fileService.EnvironmentDirectory + @"\" + fileName, csvString.ToString());
                }
                catch (Exception e)
                {
                    _fileService.AppendLog(e.Message.ToString());
                }
            }
        }
    }
}
