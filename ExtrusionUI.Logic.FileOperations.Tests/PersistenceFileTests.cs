using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ExtrusionUI.Logic.FileOperations;
using Xunit;

namespace ExtrusionUI.Logic.FileOperations.Tests
{
    public sealed class PersistenceFileTests : IDisposable
    {
        private readonly string _dir;
        private readonly List<string> _log = new List<string>();

        private string Main => PersistenceFile.MainPath(_dir);
        private string Bak => PersistenceFile.BackupPath(_dir);
        private string Tmp => PersistenceFile.TempPath(_dir);

        public PersistenceFileTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "ExtrusionUI.PersistenceTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.GetFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        private static string Doc(string spoolNumber) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<persistenceData>\r\n  <filamentData>\r\n" +
            "    <SpoolNumber>" + spoolNumber + "</SpoolNumber>\r\n  </filamentData>\r\n</persistenceData>";

        private static string Spool(XDocument d) =>
            d.Root.Element("filamentData")?.Element("SpoolNumber")?.Value;

        private void Log(string s) { lock (_log) _log.Add(s); }

        private string[] CorruptCopies() => Directory.GetFiles(_dir, "persistence.corrupt-*.xml");

        private XmlService NewXmlService() => new XmlService(new FileService(_dir));

        // ---------- load ----------

        [Fact]
        public void MissingFile_SeedsFreshDocument_NoCorruptCopy()
        {
            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Equal("persistenceData", doc.Root.Name.LocalName);
            Assert.NotNull(doc.Root.Element("filamentData"));
            Assert.True(File.Exists(Main));
            Assert.NotNull(PersistenceFile.TryRead(Main, out _));
            Assert.Empty(CorruptCopies());
        }

        [Fact]
        public void ZeroByteFile_SeedsAndKeepsCorruptCopy()
        {
            File.WriteAllBytes(Main, new byte[0]);

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.NotNull(doc.Root.Element("filamentData"));
            Assert.Single(CorruptCopies());
            Assert.NotNull(PersistenceFile.TryRead(Main, out _));
        }

        [Fact]
        public void NulFilledFile_SeedsAndKeepsCorruptCopy()
        {
            File.WriteAllBytes(Main, new byte[4096]);

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.NotNull(doc.Root.Element("filamentData"));
            var copy = Assert.Single(CorruptCopies());
            Assert.Equal(4096, new FileInfo(copy).Length);
            Assert.NotNull(PersistenceFile.TryRead(Main, out _));
        }

        [Fact]
        public void TruncatedXml_IsTreatedAsCorrupt()
        {
            string full = Doc("7");
            File.WriteAllText(Main, full.Substring(0, full.Length / 2));

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Null(Spool(doc));
            Assert.Single(CorruptCopies());
        }

        [Fact]
        public void GoodMain_LoadedAsIs_StaleTmpRemoved()
        {
            File.WriteAllText(Main, Doc("5"));
            File.WriteAllText(Tmp, Doc("99"));

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Equal("5", Spool(doc));
            Assert.False(File.Exists(Tmp));
            Assert.Empty(CorruptCopies());
        }

        [Fact]
        public void CorruptMain_GoodBak_RecoversFromBak_AndRewritesMain()
        {
            File.WriteAllBytes(Main, new byte[100]);
            File.WriteAllText(Bak, Doc("12"));

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Equal("12", Spool(doc));
            Assert.Equal("12", Spool(PersistenceFile.TryRead(Main, out _)));
            Assert.Single(CorruptCopies());
            Assert.Contains(_log, l => l.Contains("recovered") && l.Contains(".bak"));
        }

        [Fact]
        public void CorruptMainAndBak_GoodTmp_RecoversFromTmp()
        {
            File.WriteAllText(Main, "<persistenceData><filamentData><Spo");
            File.WriteAllBytes(Bak, new byte[0]);
            File.WriteAllText(Tmp, Doc("21"));

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Equal("21", Spool(doc));
            Assert.Equal("21", Spool(PersistenceFile.TryRead(Main, out _)));
            Assert.Single(CorruptCopies());
        }

        [Fact]
        public void EverythingCorrupt_SeedsFresh_AndPreservesCorruptCopy()
        {
            File.WriteAllText(Main, "garbage \0\0\0");
            File.WriteAllText(Bak, "<persistenceData>");
            File.WriteAllBytes(Tmp, new byte[10]);

            var doc = PersistenceFile.Load(_dir, Log);

            Assert.Equal("persistenceData", doc.Root.Name.LocalName);
            Assert.NotNull(doc.Root.Element("filamentData"));
            Assert.Empty(doc.Root.Element("filamentData").Elements());
            var copy = Assert.Single(CorruptCopies());
            Assert.Equal("garbage \0\0\0", File.ReadAllText(copy));
            Assert.NotNull(PersistenceFile.TryRead(Main, out _));
        }

        [Fact]
        public void WrongRootElement_IsTreatedAsCorrupt()
        {
            File.WriteAllText(Main, "<?xml version=\"1.0\"?><somethingElse/>");
            File.WriteAllText(Bak, Doc("3"));

            Assert.Equal("3", Spool(PersistenceFile.Load(_dir, Log)));
        }

        // ---------- save ----------

        [Fact]
        public void Save_KeepsPreviousGoodCopyAsBak_AndLeavesNoTmp()
        {
            Assert.True(PersistenceFile.Save(_dir, Doc("1"), Log));
            Assert.False(File.Exists(Bak));
            Assert.True(PersistenceFile.Save(_dir, Doc("2"), Log));

            Assert.Equal("2", Spool(PersistenceFile.TryRead(Main, out _)));
            Assert.Equal("1", Spool(PersistenceFile.TryRead(Bak, out _)));
            Assert.False(File.Exists(Tmp));
        }

        [Fact]
        public void Save_RejectsEmptyOrInvalidContent_PreviousFileIntact()
        {
            File.WriteAllText(Main, Doc("4"));

            Assert.False(PersistenceFile.Save(_dir, "", Log));
            Assert.False(PersistenceFile.Save(_dir, "<persistenceData><filament", Log));
            Assert.False(PersistenceFile.Save(_dir, "<other/>", Log));

            Assert.Equal(Doc("4"), File.ReadAllText(Main));
            Assert.False(File.Exists(Tmp));
        }

        [Fact]
        public void Save_ReadOnlyTarget_FailsWithoutThrowing_PreviousFileIntact()
        {
            File.WriteAllText(Main, Doc("8"));
            File.SetAttributes(Main, FileAttributes.ReadOnly);
            try
            {
                Assert.False(PersistenceFile.Save(_dir, Doc("9"), Log));
                Assert.Equal(Doc("8"), File.ReadAllText(Main));
                Assert.False(File.Exists(Tmp));
                Assert.Contains(_log, l => l.Contains("save failed"));
            }
            finally
            {
                File.SetAttributes(Main, FileAttributes.Normal);
            }
        }

        [Fact]
        public void Save_TargetLockedLongerThanRetries_FailsAndPreviousFileIntact()
        {
            File.WriteAllText(Main, Doc("10"));
            using (new FileStream(Main, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(PersistenceFile.Save(_dir, Doc("11"), Log));
            }
            Assert.Equal(Doc("10"), File.ReadAllText(Main));
        }

        [Fact]
        public async Task Save_TransientSharingViolation_IsRetried()
        {
            File.WriteAllText(Main, Doc("10"));
            var locker = new FileStream(Main, FileMode.Open, FileAccess.Read, FileShare.None);
            var release = Task.Run(() => { Thread.Sleep(120); locker.Dispose(); });

            bool ok = PersistenceFile.Save(_dir, Doc("11"), Log);
            await release;

            Assert.True(ok);
            Assert.Equal("11", Spool(PersistenceFile.TryRead(Main, out _)));
        }

        [Fact]
        public void Save_FormatUnchanged_Utf8NoBom_DeclarationThenCrlf()
        {
            Assert.True(PersistenceFile.Save(_dir, Doc("6"), Log));

            byte[] bytes = File.ReadAllBytes(Main);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal(Doc("6"), Encoding.UTF8.GetString(bytes));
        }

        // ---------- XmlService end to end ----------

        [Fact]
        public void XmlService_SaveReload_RoundTrip_IncludesAddedKeys()
        {
            var svc = NewXmlService(); // missing file -> seed
            Assert.Empty(svc.XmlSettings);

            svc.XmlSettings["filamentData.SpoolNumber"] = "42";
            svc.XmlSettings["filamentData.FilamentUpperLimit"] = "1.80";
            svc.XmlSettings["otherData.Value"] = "x";        // new parent element
            svc.XmlSettings["filamentData.bad name"] = "no"; // invalid XML name: skipped
            svc.SaveSettings();

            var reloaded = NewXmlService();
            Assert.Equal("42", reloaded.XmlSettings["filamentData.SpoolNumber"]);
            Assert.Equal("1.80", reloaded.XmlSettings["filamentData.FilamentUpperLimit"]);
            Assert.Equal("x", reloaded.XmlSettings["otherData.Value"]);
            Assert.False(reloaded.XmlSettings.ContainsKey("filamentData.bad name"));

            reloaded.XmlSettings["filamentData.SpoolNumber"] = "43";
            reloaded.SaveSettings();
            Assert.Equal("43", NewXmlService().XmlSettings["filamentData.SpoolNumber"]);
            Assert.Equal("42", Spool(PersistenceFile.TryRead(Bak, out _)));
            Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<persistenceData>", File.ReadAllText(Main));
        }

        [Fact]
        public void XmlService_CorruptMainOnStartup_LoadsFromBak()
        {
            File.WriteAllBytes(Main, new byte[512]);
            File.WriteAllText(Bak, Doc("77"));

            var svc = NewXmlService();

            Assert.Equal("77", svc.XmlSettings["filamentData.SpoolNumber"]);
            Assert.Single(CorruptCopies());
            Assert.True(File.Exists(Path.Combine(_dir, "log.txt")));
        }

        [Fact]
        public void XmlService_SaveFailure_DoesNotThrow()
        {
            var svc = NewXmlService();
            svc.XmlSettings["filamentData.SpoolNumber"] = "1";
            svc.SaveSettings();
            File.SetAttributes(Main, FileAttributes.ReadOnly);
            try
            {
                svc.XmlSettings["filamentData.SpoolNumber"] = "2";
                svc.SaveSettings(); // must not throw
                Assert.Equal("1", Spool(PersistenceFile.TryRead(Main, out _)));
            }
            finally
            {
                File.SetAttributes(Main, FileAttributes.Normal);
            }
        }

        [Fact]
        public void XmlService_ConcurrentSaves_LeaveValidFile()
        {
            var svc = NewXmlService();
            svc.XmlSettings["filamentData.SpoolNumber"] = "5";
            Parallel.For(0, 40, i => svc.SaveSettings());
            Assert.Equal("5", Spool(PersistenceFile.TryRead(Main, out _)));
            Assert.False(File.Exists(Tmp));
        }
    }
}
