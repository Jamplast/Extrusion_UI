using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using ExtrusionUI.Infrastructure;

[assembly: InternalsVisibleTo("ExtrusionUI.Logic.FileOperations.Tests")]

namespace ExtrusionUI.Logic.FileOperations
{
    /// <summary>
    /// Crash-safe load/save of persistence.xml.
    /// Save: write persistence.xml.tmp, flush to disk, then File.Replace it over persistence.xml keeping the previous
    /// good copy as persistence.xml.bak, so a crash or hard power-off never leaves a truncated/empty main file.
    /// Load: persistence.xml, else .bak, else a leftover .tmp; a corrupt main file is kept as
    /// persistence.corrupt-yyyyMMdd-HHmmss.xml and the main file rewritten from the good copy. If nothing is
    /// recoverable a fresh persistenceData/filamentData document is seeded (FilamentService adds its defaults).
    /// Never throws and never shows UI.
    /// </summary>
    public static class PersistenceFile
    {
        public const string FileName = "persistence.xml";
        public const string RootElement = "persistenceData";
        public const string ParentElement = "filamentData";

        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string MainPath(string directory) => Path.Combine(directory, FileName);
        public static string BackupPath(string directory) => MainPath(directory) + ".bak";
        public static string TempPath(string directory) => MainPath(directory) + ".tmp";

        /// <summary>Same text format the app has always written: declaration, CRLF, indented document.</summary>
        public static string Serialize(XDocument doc)
        {
            if (doc.Declaration == null)
                doc.Declaration = new XDeclaration("1.0", "utf-8", null);
            return doc.Declaration.ToString() + "\r\n" + doc.ToString();
        }

        public static XDocument CreateSeed()
        {
            return new XDocument(new XDeclaration("1.0", "utf-8", null),
                new XElement(RootElement, new XElement(ParentElement)));
        }

        public static XDocument Load(string directory, Action<string> log)
        {
            lock (Gate)
            {
                try { Directory.CreateDirectory(directory); }
                catch (Exception ex) { Log(log, "persistence: cannot create directory " + directory + ": " + ex.Message); }

                string main = MainPath(directory);
                string bak = BackupPath(directory);
                string tmp = TempPath(directory);

                XDocument doc = TryRead(main, out string mainError);
                if (doc != null)
                {
                    TryDelete(tmp, log); // stale temp from an interrupted save; main is good
                    return doc;
                }

                bool mainExists = File.Exists(main);
                string source = null;

                doc = TryRead(bak, out string bakError);
                if (doc != null) source = bak;
                else
                {
                    doc = TryRead(tmp, out string tmpError);
                    if (doc != null) source = tmp;
                    else if (mainExists || File.Exists(bak) || File.Exists(tmp))
                        Log(log, "persistence: no recoverable copy (main: " + mainError + "; bak: " + bakError + "; tmp: " + tmpError + ")");
                }

                if (mainExists)
                {
                    string corrupt = PreserveCorrupt(directory, main, log);
                    Log(log, "persistence: " + FileName + " unreadable (" + mainError + ")" +
                             (corrupt != null ? ", kept as " + Path.GetFileName(corrupt) : ""));
                }

                if (doc == null)
                {
                    doc = CreateSeed();
                    Log(log, "persistence: " + (mainExists ? "seeded a fresh " : "created ") + FileName);
                }
                else
                {
                    Log(log, "persistence: recovered settings from " + Path.GetFileName(source));
                }

                SaveCore(directory, Serialize(doc), log);
                return doc;
            }
        }

        /// <summary>Atomically replaces persistence.xml with <paramref name="xml"/>. Returns false (and logs) on failure;
        /// the previous file is left intact. Never throws.</summary>
        public static bool Save(string directory, string xml, Action<string> log)
        {
            lock (Gate)
            {
                return SaveCore(directory, xml, log);
            }
        }

        private static bool SaveCore(string directory, string xml, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(xml))
            {
                Log(log, "persistence: save skipped, content empty");
                return false;
            }
            try
            {
                XDocument check = XDocument.Parse(xml);
                if (check.Root == null || check.Root.Name.LocalName != RootElement)
                {
                    Log(log, "persistence: save skipped, root is not " + RootElement);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Log(log, "persistence: save skipped, content is not valid XML: " + ex.Message);
                return false;
            }

            // tmp + flush + File.Replace + .bak (shared with the site appsettings.json). A corrupt main file never
            // overwrites the last good backup.
            byte[] bytes = Utf8NoBom.GetBytes(xml);
            return DurableFile.Write(MainPath(directory), bytes, path => TryRead(path, out _) != null, log, "persistence");
        }

        /// <summary>Reads and validates a persistence file; null (with a reason) if missing, empty, NUL-filled or not a persistenceData document.</summary>
        internal static XDocument TryRead(string path, out string error)
        {
            error = null;
            try
            {
                byte[] bytes = DurableFile.TryReadBytes(path, out error);
                if (bytes == null) return null;

                XDocument doc;
                using (var ms = new MemoryStream(bytes))
                    doc = XDocument.Load(ms);

                if (doc.Root == null || doc.Root.Name.LocalName != RootElement)
                {
                    error = "root element is not " + RootElement;
                    return null;
                }
                return doc;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        // persistence.corrupt-yyyyMMdd-HHmmss.xml next to the main file.
        private static string PreserveCorrupt(string directory, string main, Action<string> log)
            => DurableFile.PreserveCorrupt(main, log, "persistence");

        private static void TryDelete(string path, Action<string> log) => DurableFile.TryDelete(path, log, "persistence");

        private static void Log(Action<string> log, string message) => DurableFile.Log(log, message);
    }
}
