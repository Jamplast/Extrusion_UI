using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace ExtrusionUI.Logic.FileOperations
{
    public class XmlService : IXmlService
    {
        IFileService _fileService;

        public Dictionary<string, string> XmlSettings { get; set; }

        private XDocument persistentXml;

        public XmlService(IFileService fileService)
        {
            _fileService = fileService;

            XmlSettings = new Dictionary<string, string>();

            BuildXmlSettings();
        }

        public void SaveSettings()
        {
            // Callers come from several threads (UI, spool stop); serialize the document mutation + write.
            lock (_saveLock)
            {
                try
                {
                    SaveSettingsCore();
                }
                catch (Exception ex)
                {
                    // Never throw into the caller (capture start/stop path); the previous file stays intact.
                    Log("persistence: SaveSettings failed: " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        private readonly object _saveLock = new object();

        private void SaveSettingsCore()
        {
            if (persistentXml == null)
                return;

            foreach (KeyValuePair<string, string> kvp in XmlSettings) //flat XML for now
            {
                if (kvp.Key.Contains(".") && kvp.Value != null)
                {
                    string parentNode = kvp.Key.Substring(0, kvp.Key.IndexOf("."));
                    string childNode = kvp.Key.Substring(parentNode.Length + 1);
                    XElement root = persistentXml.Element("persistenceData");
                    if (root == null)
                        continue;
                    // Skip keys that aren't valid XML names (XName conversion in Element() would throw and abort the whole save).
                    try
                    {
                        XmlConvert.VerifyName(parentNode);
                        XmlConvert.VerifyName(childNode);
                    }
                    catch (XmlException) { continue; }
                    XElement parent = root.Element(parentNode);
                    XElement element = parent?.Element(childNode);

                    if (element != null)
                    {
                        element.Value = kvp.Value;
                        continue;
                    }

                    // Key not in the file yet (the template only has a few legacy lower-camel elements, so no
                    // filamentData.* key ever matched and nothing was saved): add it, so it loads on the next start.
                    if (parent == null)
                    {
                        parent = new XElement(parentNode);
                        root.Add(parent);
                    }
                    parent.Add(new XElement(childNode, kvp.Value));
                }

            }
            // Atomic + durable: temp file, flush to disk, File.Replace (keeps persistence.xml.bak).
            PersistenceFile.Save(_fileService.EnvironmentDirectory, GetXmlData(), Log);

        }

        private void BuildXmlSettings()
        {
            // Single parse path: validates persistence.xml and falls back to .bak / .tmp / a fresh seed.
            persistentXml = PersistenceFile.Load(_fileService.EnvironmentDirectory, Log);

            foreach (XElement element in persistentXml.Elements())
            {
                Process(element, 0); // recurse to get all xml document elements
            }
        }

        private void Process(XElement element, int depth)
        {
            if (!element.HasElements)
            {
                // element is child with no descendants
                // ignore element
            }
            else
            {
                // element is parent with children

                depth++;

                foreach (var child in element.Elements())
                {
                    if (child.HasElements)
                    {
                        Process(child, depth);
                        continue;
                    }

                    // Children of the document root are parent sections (e.g. an empty, freshly seeded
                    // <filamentData/>), not settings; don't turn them into a "persistenceData.x" key.
                    if (element.Parent == null)
                        continue;

                    string dictKey = element.Name.LocalName + "." + child.Name.LocalName;
                    if (!XmlSettings.ContainsKey(dictKey))
                        XmlSettings.Add(dictKey, child.Value);
                    Process(child, depth);
                }

                depth--;
            }
        }

        private string GetXmlData()
        {
            return PersistenceFile.Serialize(persistentXml);
        }

        private void Log(string message)
        {
            try { _fileService.AppendLog(message); } catch { }
        }
    }
}
