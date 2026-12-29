using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using ExtrusionUI.Infrastructure;

namespace ExtrusionUI.Logic.Configuration
{
    public enum JsonFileState
    {
        /// <summary>The main file was read.</summary>
        Loaded,
        /// <summary>No main, .bak or .tmp file exists (first run).</summary>
        Missing,
        /// <summary>The main file was unreadable; a good .bak/.tmp copy was restored over it (corrupt copy kept aside).</summary>
        Recovered,
        /// <summary>Files exist but none is readable (corrupt copy kept aside); the caller starts from scratch.</summary>
        Unrecoverable,
    }

    /// <summary>
    /// Crash-safe JSON settings file, the JSON sibling of PersistenceFile: same tmp + flush + File.Replace + .bak save
    /// (<see cref="DurableFile"/>) and the same recovery on load (main, else .bak, else a leftover .tmp; a corrupt main
    /// is kept as NAME.corrupt-yyyyMMdd-HHmmss.json). The document is edited as a JsonObject so keys and sections this
    /// version does not know are preserved. Comments and trailing commas are accepted on load (dropped on save).
    /// Property names match case-insensitively, like Microsoft.Extensions.Configuration. Never throws.
    /// </summary>
    public static class JsonConfigFile
    {
        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal static readonly JsonNodeOptions NodeOptions = new JsonNodeOptions { PropertyNameCaseInsensitive = true };
        private static readonly JsonDocumentOptions DocumentOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        // Relaxed escaping keeps the file readable for technicians (">" instead of "\u003E"); it is never embedded in HTML.
        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static JsonObject NewObject() => new JsonObject(NodeOptions);

        /// <summary>Reads <paramref name="path"/> without recovery or writes (used for the read-only shipped file).</summary>
        public static JsonObject TryRead(string path, out string error)
        {
            byte[] bytes = DurableFile.TryReadBytes(path, out error);
            return bytes == null ? null : TryParse(bytes, out error);
        }

        /// <summary>Loads with recovery. Returns the document (an empty object when Missing/Unrecoverable).</summary>
        public static JsonObject Load(string path, Action<string> log, out JsonFileState state)
        {
            lock (Gate)
            {
                string tag = "config: " + Path.GetFileName(path);
                string bak = DurableFile.BackupPath(path);
                string tmp = DurableFile.TempPath(path);

                JsonObject doc = TryRead(path, out string mainError);
                if (doc != null)
                {
                    DurableFile.TryDelete(tmp, log, tag);   // stale temp from an interrupted save; main is good
                    state = JsonFileState.Loaded;
                    return doc;
                }

                bool mainExists = File.Exists(path);
                bool anyExists = mainExists || File.Exists(bak) || File.Exists(tmp);
                if (!anyExists)
                {
                    state = JsonFileState.Missing;
                    return NewObject();
                }

                string source = null;
                string bakError = null, tmpError = null;
                doc = TryRead(bak, out bakError);
                if (doc != null) source = bak;
                else
                {
                    doc = TryRead(tmp, out tmpError);
                    if (doc != null) source = tmp;
                }

                if (mainExists)
                {
                    string corrupt = DurableFile.PreserveCorrupt(path, log, tag);
                    DurableFile.Log(log, tag + " unreadable (" + mainError + ")" + (corrupt != null ? ", kept as " + Path.GetFileName(corrupt) : ""));
                }

                if (doc == null)
                {
                    DurableFile.Log(log, tag + ": no recoverable copy (main: " + mainError + "; bak: " + bakError + "; tmp: " + tmpError + ")");
                    state = JsonFileState.Unrecoverable;
                    return NewObject();
                }

                DurableFile.Log(log, tag + ": recovered from " + Path.GetFileName(source));
                WriteCore(path, doc, log, grantUsersModifyOnCreate: false);
                state = JsonFileState.Recovered;
                return doc;
            }
        }

        /// <summary>Atomically writes <paramref name="doc"/> to <paramref name="path"/>. Returns false (and logs) on failure.</summary>
        public static bool Save(string path, JsonObject doc, Action<string> log, bool grantUsersModifyOnCreate = false)
        {
            lock (Gate)
                return WriteCore(path, doc, log, grantUsersModifyOnCreate);
        }

        /// <summary>
        /// Load (with recovery), apply <paramref name="edit"/>, save atomically. Everything <paramref name="edit"/> does not
        /// touch is written back unchanged.
        /// </summary>
        public static bool Update(string path, Action<JsonObject> edit, Action<string> log, out string error, bool grantUsersModifyOnCreate = false)
        {
            lock (Gate)
            {
                error = null;
                // A file that exists but is locked (antivirus, editor, backup) must not be mistaken for a corrupt one:
                // that would drop the keys this version does not know. Refuse the save instead.
                if (File.Exists(path) && !CanOpen(path, out string ioError))
                {
                    error = "The settings file is in use by another program (" + ioError + "). Try again.";
                    DurableFile.Log(log, "config: " + Path.GetFileName(path) + ": save refused, file in use: " + ioError);
                    return false;
                }
                JsonObject doc = Load(path, log, out _);
                try
                {
                    edit(doc);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
                if (!WriteCore(path, doc, log, grantUsersModifyOnCreate))
                {
                    error = "Could not write " + path + " (see log).";
                    return false;
                }
                return true;
            }
        }

        public static string Serialize(JsonObject doc) => doc.ToJsonString(WriteOptions).Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";

        private static bool WriteCore(string path, JsonObject doc, Action<string> log, bool grantUsersModifyOnCreate)
        {
            string tag = "config: " + Path.GetFileName(path);
            if (doc == null)
            {
                DurableFile.Log(log, tag + ": save skipped, no document");
                return false;
            }
            string text = Serialize(doc);
            if (TryParse(Utf8NoBom.GetBytes(text), out string selfCheck) == null)
            {
                DurableFile.Log(log, tag + ": save skipped, content does not re-parse: " + selfCheck);
                return false;
            }

            EnsureDirectory(path, log, tag, grantUsersModifyOnCreate);
            return DurableFile.Write(path, Utf8NoBom.GetBytes(text), p => TryRead(p, out _) != null, log, tag);
        }

        private static bool CanOpen(string path, out string error)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                    error = null;
                    return true;
                }
                catch (FileNotFoundException)
                {
                    error = null;
                    return true;   // gone meanwhile: Load treats it as missing
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 5)
                {
                    System.Threading.Thread.Sleep(50 * attempt);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        private static JsonObject TryParse(byte[] bytes, out string error)
        {
            error = null;
            try
            {
                ReadOnlySpan<byte> span = bytes;
                if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span.Slice(3);
                JsonNode node = JsonNode.Parse(Encoding.UTF8.GetString(span), NodeOptions, DocumentOptions);
                if (node is JsonObject obj) return obj;
                error = "root is not a JSON object";
                return null;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static void EnsureDirectory(string path, Action<string> log, string tag, bool grantUsersModify)
        {
            string dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || Directory.Exists(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                if (grantUsersModify && RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) GrantUsersModify(dir);
            }
            catch (Exception ex)
            {
                DurableFile.Log(log, tag + ": cannot prepare folder " + dir + ": " + ex.Message);
            }
        }

#pragma warning disable CA1416 // Windows only (guarded by the caller)
        private static void GrantUsersModify(string dir)
        {
            var info = new DirectoryInfo(dir);
            DirectorySecurity security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(security);
        }
#pragma warning restore CA1416
    }
}
