using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Xml.Linq;
using ExtrusionUI.Logic.FileOperations;
using ExtrusionUI.Logic.SerialCommunications;

namespace ExtrusionUI.PerfHarness
{
    /// <summary>
    /// The real, private SerialService.LineSplitter, called through a bound delegate
    /// (reflection only at construction, so per-call cost is a normal delegate call).
    /// </summary>
    internal sealed class LegacyLineSplitter
    {
        private readonly Func<object, byte[], int, byte[]> _fn;
        private readonly object _instance;
        private readonly FieldInfo _leftover;

        public LegacyLineSplitter()
        {
            Type t = typeof(SerialService).GetNestedType("LineSplitter", BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException("SerialService.LineSplitter not found - legacy code changed?");
            _instance = Activator.CreateInstance(t, nonPublic: true);
            MethodInfo mi = t.GetMethod("OnIncomingBinaryBlock", BindingFlags.Public | BindingFlags.Instance)
                            ?? throw new InvalidOperationException("LineSplitter.OnIncomingBinaryBlock not found");
            _fn = mi.CreateDelegate<Func<object, byte[], int, byte[]>>(_instance);
            _leftover = t.GetField("leftover", BindingFlags.Public | BindingFlags.Instance);
        }

        public byte[] OnIncomingBinaryBlock(object sender, byte[] buffer, int count) => _fn(sender, buffer, count);

        public int LeftoverBytes => (_leftover?.GetValue(_instance) as byte[])?.Length ?? 0;
    }

    /// <summary>
    /// IFileService rooted in the run's output folder so the harness never touches the user's
    /// %AppData%\ExtrusionUI\spooldata (persistence.xml, log.txt, spool CSVs).
    /// Same behavior as FileService otherwise (synchronous AppendAllText under a lock).
    /// </summary>
    internal sealed class SandboxFileService : IFileService
    {
        private long _logLines;
        public string EnvironmentDirectory { get; }
        public long LogLines => Interlocked.Read(ref _logLines);

        public SandboxFileService(string directory)
        {
            EnvironmentDirectory = directory;
            Directory.CreateDirectory(directory);
            string xml = Path.Combine(directory, "persistence.xml");
            if (!File.Exists(xml))
            {
                // Same seed document FileService.CheckEnvironment writes on first run.
                var doc = new XDocument(new XDeclaration("1.0", "", ""), new XElement("persistenceData",
                    new XElement("filamentData",
                        new XElement("previousBatchNumber", "0"),
                        new XElement("materialDescription", ""),
                        new XElement("filamentNominalDiameter", "1.75"),
                        new XElement("upperLimit", "1.80"),
                        new XElement("lowerLimit", "1.70"),
                        new XElement("spoolNumber", "0"),
                        new XElement("batchNumber", "0"),
                        new XElement("outOfSpecHighLimit", "0.00"),
                        new XElement("outOfSpecLowLimit", "0.00"))));
                doc.Save(xml);
            }
        }

        public string ReadFile(string filename) => File.ReadAllText(filename);
        public void WriteFile(string filename, string filedata) => File.WriteAllText(filename, filedata);
        public void AppendFile(string filename, string filedata) => File.AppendAllText(filename, filedata);

        public void AppendLog(string filedata)
        {
            lock (this)
            {
                Interlocked.Increment(ref _logLines);
                DateTime now = DateTime.Now;
                AppendFile(Path.Combine(EnvironmentDirectory, "log.txt"), now.ToString("HH:mm:ss.fff") + "-> " + filedata + "\r\n");
            }
        }
    }
}
