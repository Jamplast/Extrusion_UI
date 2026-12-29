using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ExtrusionUI.Infrastructure.Capture;
using Xunit;

namespace ExtrusionUI.Logic.FileOperations.Tests
{
    /// <summary>The .qc.csv sidecar: laser signal columns appended after the existing ones; a silent spool still gets one.</summary>
    public sealed class QcSidecarSignalTests : IDisposable
    {
        private sealed class TempFileService : IFileService
        {
            public TempFileService(string dir) { EnvironmentDirectory = dir; }
            public string EnvironmentDirectory { get; }
            public string ReadFile(string filename) => File.ReadAllText(filename);
            public void WriteFile(string filename, string filedata) => File.WriteAllText(filename, filedata);
            public void AppendFile(string filename, string filedata) => File.AppendAllText(filename, filedata);
            public void AppendLog(string filedata) { }
        }

        private static readonly string[] SignalColumns =
        {
            "x_invalid_samples", "x_stuck_s", "x_gap_count", "x_gap_total_s", "x_gap_longest_s", "x_coverage_pct",
            "y_invalid_samples", "y_stuck_s", "y_gap_count", "y_gap_total_s", "y_gap_longest_s", "y_coverage_pct",
        };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ExtrusionUI.SidecarTests", Guid.NewGuid().ToString("N"));

        public QcSidecarSignalTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private (string[] header, string[] values) Save(SpoolQcSnapshot qc, bool withSamples)
        {
            string bin = Path.Combine(_dir, "capture.bin");
            var store = new CaptureStore(bin);
            if (withSamples) for (int i = 0; i < 100; i++) { store.Add(0, 46000 + i * 1e-8, 1.75); store.Add(1, 46000 + i * 1e-8, 1.76); }
            store.Complete();
            string csv = new CsvService(new TempFileService(_dir)).SaveSpool(bin, "7", "t", qc: qc, qcStart: new DateTime(2026, 12, 28, 10, 0, 0), qcDuration: TimeSpan.FromSeconds(2));
            Assert.NotNull(csv);
            string side = Path.ChangeExtension(csv, ".qc.csv");
            Assert.True(File.Exists(side));
            string[] lines = File.ReadAllLines(side);
            return (lines[0].Split(','), lines[1].Split(','));
        }

        [Fact]
        public void Signal_columns_are_appended_after_the_histogram()
        {
            long f = Stopwatch.Frequency, t0 = 1_000_000 * f;
            var qc = new SpoolQc();
            qc.SetThresholds(1.80, 1.70, 1.82, 1.68, 0.05);
            qc.SetSignalThresholds(f / 20, f / 10);
            qc.Reset(t0);
            for (int i = 1; i <= 1000; i++) { qc.AddX(17500, t0 + i * f / 1000); qc.AddY(17600, t0 + i * f / 1000); }  // 0..1 s
            for (int i = 0; i < 5; i++) qc.AddInvalid(1);
            var (h, v) = Save(qc.Snapshot(t0 + 2 * f), withSamples: true);                                            // Y and X silent 1 s

            // Existing layout unchanged: first column spool, histogram columns hist_00..hist_63 right before the new ones.
            Assert.Equal("spool", h[0]);
            int hist63 = Array.IndexOf(h, "hist_63");
            Assert.True(hist63 > 0);
            Assert.Equal(SignalColumns, h.Skip(hist63 + 1).ToArray());
            Assert.Equal(h.Length, v.Length);
            string V(string name) => v[Array.IndexOf(h, name)];
            Assert.Equal("0", V("x_invalid_samples"));
            Assert.Equal("5", V("y_invalid_samples"));
            Assert.Equal("1", V("x_gap_count"));
            Assert.Equal("1.000", V("x_gap_longest_s"));
            Assert.Equal("49.95", V("y_coverage_pct"));
            Assert.Equal("IN SPEC", V("status"));
        }

        [Fact]
        public void Silent_spool_still_gets_a_sidecar_with_zero_coverage()
        {
            long f = Stopwatch.Frequency, t0 = 1_000_000 * f;
            var qc = new SpoolQc();
            qc.SetSignalThresholds(f / 20, f / 10);
            qc.Reset(t0);
            var (h, v) = Save(qc.Snapshot(t0 + 3 * f), withSamples: false);
            string V(string name) => v[Array.IndexOf(h, name)];
            Assert.Equal("NO DATA", V("status"));
            Assert.Equal("0.00", V("x_coverage_pct"));
            Assert.Equal("3.000", V("y_gap_total_s"));
            Assert.Equal("0", V("pairs"));
        }
    }
}
