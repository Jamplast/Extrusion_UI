using System;
using System.IO;
using System.Threading;

namespace ExtrusionUI.Infrastructure
{
    /// <summary>
    /// Crash-safe file replace shared by persistence.xml and the site appsettings.json.
    /// Write: FILE.tmp, flushed to disk, then File.Replace over FILE keeping the previous good copy as FILE.bak, so a crash
    /// or hard power-off never leaves a truncated/empty main file. Read helpers reject missing, empty and NUL-filled files
    /// (what NTFS leaves behind after a power cut mid-write). Never throws; failures are reported through the log callback.
    /// </summary>
    public static class DurableFile
    {
        private const int WriteAttempts = 5;

        public static string BackupPath(string mainPath) => mainPath + ".bak";
        public static string TempPath(string mainPath) => mainPath + ".tmp";

        /// <summary>
        /// Atomically replaces <paramref name="mainPath"/> with <paramref name="bytes"/>. The current main file becomes the
        /// .bak only if <paramref name="isGoodCopy"/> accepts it (a corrupt main never overwrites the last good backup).
        /// Retries short sharing violations (antivirus, backup, indexer). Returns false and logs on failure; the previous
        /// file is then left intact.
        /// </summary>
        public static bool Write(string mainPath, byte[] bytes, Func<string, bool> isGoodCopy, Action<string> log, string tag)
        {
            string bak = BackupPath(mainPath);
            string tmp = TempPath(mainPath);

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    string dir = Path.GetDirectoryName(mainPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    if (File.Exists(mainPath))
                    {
                        string backup = isGoodCopy == null || isGoodCopy(mainPath) ? bak : null;
                        File.Replace(tmp, mainPath, backup, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmp, mainPath);
                    }
                    return true;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < WriteAttempts)
                {
                    Thread.Sleep(50 * attempt);
                }
                catch (Exception ex)
                {
                    Log(log, tag + ": save failed after " + attempt + " attempt(s): " + ex.GetType().Name + ": " + ex.Message);
                    TryDelete(tmp, null, tag);
                    return false;
                }
            }
        }

        /// <summary>All bytes of <paramref name="path"/>, or null with a reason when missing, empty, all NUL or unreadable.</summary>
        public static byte[] TryReadBytes(string path, out string error)
        {
            error = null;
            try
            {
                if (!File.Exists(path)) { error = "missing"; return null; }
                byte[] bytes;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream())
                {
                    fs.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                if (bytes.Length == 0) { error = "empty file"; return null; }
                if (Array.TrueForAll(bytes, b => b == 0)) { error = "file is all NUL bytes"; return null; }
                return bytes;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        /// <summary>Moves an unreadable main file aside as NAME.corrupt-yyyyMMdd-HHmmss.EXT; returns the new path or null.</summary>
        public static string PreserveCorrupt(string mainPath, Action<string> log, string tag)
        {
            try
            {
                string dir = Path.GetDirectoryName(mainPath) ?? "";
                string name = Path.GetFileNameWithoutExtension(mainPath);
                string ext = Path.GetExtension(mainPath);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string target = Path.Combine(dir, name + ".corrupt-" + stamp + ext);
                for (int n = 1; File.Exists(target); n++)
                    target = Path.Combine(dir, name + ".corrupt-" + stamp + "_" + n + ext);
                File.Move(mainPath, target);
                return target;
            }
            catch (Exception ex)
            {
                Log(log, tag + ": could not keep corrupt copy: " + ex.Message);
                return null;
            }
        }

        public static void TryDelete(string path, Action<string> log, string tag)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Log(log, tag + ": could not delete " + Path.GetFileName(path) + ": " + ex.Message); }
        }

        public static void Log(Action<string> log, string message)
        {
            if (log == null) return;
            try { log(message); } catch { /* logging must never break load/save */ }
        }
    }
}
