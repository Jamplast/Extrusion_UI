using System;
using System.IO;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>Where the configuration layers live. Tests pass temp folders; the app uses <see cref="Default"/>.</summary>
    public sealed class ConfigPaths
    {
        public const string FileName = "appsettings.json";
        public const string SiteFolderName = "ExtrusionUI";

        public ConfigPaths(string shippedFile, string siteFile, bool grantUsersModifyOnCreate = false)
        {
            ShippedFile = shippedFile ?? throw new ArgumentNullException(nameof(shippedFile));
            SiteFile = siteFile ?? throw new ArgumentNullException(nameof(siteFile));
            GrantUsersModifyOnCreate = grantUsersModifyOnCreate;
        }

        /// <summary>Shipped defaults next to the exe (copied to the output by the Startup project). Never written.</summary>
        public string ShippedFile { get; }

        /// <summary>Site file, written by the Config screen. Created on first run with the main fields.</summary>
        public string SiteFile { get; }

        /// <summary>
        /// When the app creates the site folder it lets every local user modify it (ProgramData subfolders are otherwise
        /// writable only by the account that created them, so a second operator account could not save).
        /// </summary>
        public bool GrantUsersModifyOnCreate { get; }

        /// <summary>appsettings.json beside the exe and %ProgramData%\ExtrusionUI\appsettings.json.</summary>
        public static ConfigPaths Default() => new ConfigPaths(
            Path.Combine(AppContext.BaseDirectory, FileName),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), SiteFolderName, FileName),
            grantUsersModifyOnCreate: true);
    }
}
