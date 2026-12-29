using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Jamplast.MachineLink;
using Microsoft.Extensions.Configuration;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// The "MachineLink" configuration section: layered binding with per-key fallback, and writing options back into a
    /// JSON document. Same key names and formats as <see cref="MachineLinkOptions"/> / Microsoft.Extensions.Configuration
    /// binding (times as "hh:mm:ss.fff"), so another app can read the same section with services.Configure&lt;MachineLinkOptions&gt;.
    /// </summary>
    public static class MachineLinkConfig
    {
        public const string SectionName = MachineLinkOptions.SectionName;

        /// <summary>Written to the site file on first run and on every save, so a technician can find them.</summary>
        public static readonly IReadOnlyList<string> MainKeys = new[]
        {
            nameof(MachineLinkOptions.Enabled), nameof(MachineLinkOptions.Host), nameof(MachineLinkOptions.Port),
            nameof(MachineLinkOptions.UnitId), nameof(MachineLinkOptions.RunStatusRegister), nameof(MachineLinkOptions.PollInterval),
        };

        private static readonly PropertyInfo[] Properties = typeof(MachineLinkOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .ToArray();

        /// <summary>
        /// Applies one layer's MachineLink section on top of <paramref name="start"/>. The whole section is tried first; if
        /// it does not bind or fails <see cref="MachineLinkOptions.Validate"/>, each key is applied on its own and an invalid
        /// key is logged and skipped (the value from the lower layer stays). The result is always valid if
        /// <paramref name="start"/> is.
        /// </summary>
        public static MachineLinkOptions BindLayer(MachineLinkOptions start, IConfiguration section, string layerName, Action<string> log)
        {
            List<IConfigurationSection> keys = section == null
                ? new List<IConfigurationSection>()
                : section.GetChildren().Where(c => c.Value != null).ToList();
            if (keys.Count == 0) return start.Clone();

            MachineLinkOptions whole = start.Clone();
            try
            {
                section.Bind(whole);
                whole.Validate();
                return whole;
            }
            catch (Exception)
            {
                // Fall through: find the offending key(s).
            }

            MachineLinkOptions result = start.Clone();
            foreach (IConfigurationSection key in keys)
            {
                MachineLinkOptions candidate = result.Clone();
                try
                {
                    IConfiguration single = new ConfigurationBuilder()
                        .AddInMemoryCollection(new[] { new KeyValuePair<string, string>(key.Key, key.Value) })
                        .Build();
                    single.Bind(candidate);
                    candidate.Validate();
                    result = candidate;
                }
                catch (Exception ex)
                {
                    Log(log, "config: " + layerName + " " + SectionName + ":" + key.Key + " = \"" + key.Value + "\" ignored ("
                             + Reason(ex) + "); using " + FormatValue(result, key.Key));
                }
            }

            try
            {
                result.Validate();
            }
            catch (Exception ex)
            {
                Log(log, "config: " + layerName + " " + SectionName + " invalid as a whole (" + Reason(ex) + "); layer ignored");
                return start.Clone();
            }
            return result;
        }

        /// <summary>
        /// Writes <paramref name="options"/> into the MachineLink section of <paramref name="doc"/>: the main keys always, any
        /// other key that already exists in the file or differs from <paramref name="defaults"/>. Unknown keys and other
        /// sections are left untouched.
        /// </summary>
        public static void WriteTo(JsonObject doc, MachineLinkOptions options, MachineLinkOptions defaults)
        {
            if (!(doc[SectionName] is JsonObject section))
            {
                section = JsonConfigFile.NewObject();
                doc[SectionName] = section;
            }

            foreach (PropertyInfo p in Properties)
            {
                object value = p.GetValue(options);
                bool main = MainKeys.Contains(p.Name);
                bool exists = section.ContainsKey(p.Name);
                bool differs = defaults == null || !Equals(value, p.GetValue(defaults));
                if (main || exists || differs)
                    section[p.Name] = ToJson(value);
            }
        }

        /// <summary>The first-run site document: a hint and the main MachineLink keys.</summary>
        public static JsonObject CreateSiteDocument(MachineLinkOptions values)
        {
            JsonObject doc = JsonConfigFile.NewObject();
            doc["_comment"] = "ExtrusionUI site settings. Values here override the defaults shipped next to the program (appsettings.json). "
                              + "Change them in Settings > Machine configuration, or edit this file with the app closed. "
                              + "Any MachineLink option can be added (see the shipped file); times are hh:mm:ss.fff.";
            JsonObject section = JsonConfigFile.NewObject();
            foreach (string key in MainKeys)
                section[key] = ToJson(typeof(MachineLinkOptions).GetProperty(key).GetValue(values));
            doc[SectionName] = section;
            return doc;
        }

        /// <summary>"hh:mm:ss.fff" (binder/TimeSpan.Parse compatible); "d.hh:mm:ss.fffffff" past a day.</summary>
        public static string FormatTimeSpan(TimeSpan t)
            => t.Days != 0 || t < TimeSpan.Zero ? t.ToString("c", CultureInfo.InvariantCulture) : t.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

        public static string Describe(MachineLinkOptions o)
            => o.Enabled ? o.Host + ":" + o.Port + ", unit " + o.UnitId + ", register " + o.RunStatusRegister + ", poll " + o.PollInterval.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"
                         : "disabled";

        private static JsonNode ToJson(object value)
        {
            switch (value)
            {
                case null: return null;
                case bool b: return JsonValue.Create(b);
                case string s: return JsonValue.Create(s);
                case int i: return JsonValue.Create(i);
                case byte by: return JsonValue.Create((int)by);
                case ushort us: return JsonValue.Create((int)us);
                case TimeSpan t: return JsonValue.Create(FormatTimeSpan(t));
                default: return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
        }

        private static string FormatValue(MachineLinkOptions o, string key)
        {
            PropertyInfo p = typeof(MachineLinkOptions).GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (p == null) return "(unknown key)";
            object v = p.GetValue(o);
            return v is TimeSpan t ? FormatTimeSpan(t) : "\"" + Convert.ToString(v, CultureInfo.InvariantCulture) + "\"";
        }

        private static string Reason(Exception ex)
        {
            // The binder wraps the conversion error; the inner message is the useful one.
            string msg = ex.InnerException != null && ex is InvalidOperationException ? ex.Message + " " + ex.InnerException.Message : ex.Message;
            return msg.Replace("\r", " ").Replace("\n", " ");
        }

        private static void Log(Action<string> log, string message)
        {
            if (log == null) return;
            try { log(message); } catch { }
        }
    }
}
