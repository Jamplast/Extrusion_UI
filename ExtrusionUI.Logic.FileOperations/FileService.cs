using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ExtrusionUI.Logic.FileOperations
{
    public class FileService : IFileService
    {
        public string EnvironmentDirectory { get; private set; }
        public FileService()
        {
            //EnvironmentDirectory = Path.Combine(Environment.CurrentDirectory, "spooldata");

            EnvironmentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            //EnvironmentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            EnvironmentDirectory = Path.Combine(EnvironmentDirectory, "ExtrusionUI");
            EnvironmentDirectory = Path.Combine(EnvironmentDirectory, "spooldata");

            CheckEnvironment();
        }

        /// <summary>Test seam: same behaviour as the default constructor, caller-chosen folder.</summary>
        internal FileService(string environmentDirectory)
        {
            EnvironmentDirectory = environmentDirectory;
            CheckEnvironment();
        }

        public string ReadFile(string filename)
        {
            string contents = string.Empty;
            using (StreamReader fileContents = new StreamReader(filename))
            {
                contents = fileContents.ReadToEnd();
            }
            return contents;
        }

        public void WriteFile(string filename, string filedata)
        {
            File.WriteAllText(filename, filedata);
        }

        public void AppendFile(string filename, string filedata)
        {
            File.AppendAllText(filename, filedata);
        }

        public void AppendLog(string filedata)
        {
            lock (this)
            {
                DateTime dateTime = DateTime.Now;
                string datetime = string.Empty;
                datetime = dateTime.ToString();
                datetime = datetime.Substring(0, datetime.Length - 3);
                filedata = datetime + "." + dateTime.Millisecond.ToString() + "-> " + filedata + "\r\n";

                AppendFile(EnvironmentDirectory + "\\log.txt", filedata);
            }
        }

        // Only makes sure the folder exists. persistence.xml is loaded, validated and recovered in one place,
        // XmlService -> PersistenceFile.Load (crash-safe; never shows UI or shuts the app down).
        private void CheckEnvironment()
        {
            if (!Directory.Exists(EnvironmentDirectory))
                Directory.CreateDirectory(EnvironmentDirectory);
        }
    }
}
