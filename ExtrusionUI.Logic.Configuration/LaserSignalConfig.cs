using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using ExtrusionUI.Infrastructure.Capture;
using Microsoft.Extensions.Configuration;

namespace ExtrusionUI.Logic.Configuration
{
    /// <summary>
    /// The "LaserSignal" section: layered binding with per-key fallback (same rules as <see cref="MachineLinkConfig"/>) and
    /// writing options back into a JSON document. Times are "hh:mm:ss.fff", numbers invariant culture.
    /// </summary>
    public static class LaserSignalConfig
    {
        public const string SectionName = LaserSignalOptions.SectionName;

        /// <summary>Always written on save so a technician finds them in the site file.</summary>
        public static readonly IReadOnlyList<string> MainKeys = new[]
        {
            nameof(LaserSignalOptions.MaxPairAge), nameof(LaserSignalOptions.StaleAfter), nameof(LaserSignalOptions.GapThreshold),
            nameof(LaserSignalOptions.StuckDetection), nameof(LaserSignalOptions.StuckSamples),
        };

        private static readonly PropertyInfo[] Properties = typeof(LaserSignalOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .ToArray();

        /// <summary>
        /// Applies one layer on top of <paramref name="start"/>: whole section first; if it does not bind or validate,
        /// key by key (an invalid key is logged and the lower layer's value stays). Valid result if start is valid.
        /// </summary>
        public static LaserSignalOptions BindLayer(LaserSignalOptions start, IConfiguration section, string layerName, Action<string> log)
        {
            List<IConfigurationSection> keys = section == null
                ? new List<IConfigurationSection>()
                : section.GetChildren().Where(c => c.Value != null).ToList();
            if (keys.Count == 0) return start.Clone();

            LaserSignalOptions whole = start.Clone();
            try
            {
                section.Bind(whole);
                whole.Validate();
                return whole;
            }
            catch (Exception)
            {
            }

            LaserSignalOptions result = start.Clone();
            foreach (IConfigurationSection key in keys)
            {
                LaserSignalOptions candidate = result.Clone();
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

        /// <summary>Writes the main keys, keys already in the file and keys that differ from the defaults.</summary>
        public static void WriteTo(JsonObject doc, LaserSignalOptions options, LaserSignalOptions defaults)
        {
            if (!(doc[SectionName] is JsonObject section))
            {
                section = JsonConfigFile.NewObject();
                doc[SectionName] = section;
            }
            foreach (PropertyInfo p in Properties)
            {
                object value = p.GetValue(options);
                bool differs = defaults == null || !Equals(value, p.GetValue(defaults));
                if (MainKeys.Contains(p.Name) || section.ContainsKey(p.Name) || differs)
                    section[p.Name] = ToJson(value);
            }
        }

        public static string Describe(LaserSignalOptions o)
            => "pair age " + Ms(o.MaxPairAge) + ", no signal after " + Ms(o.StaleAfter) + ", gap over " + Ms(o.GapThreshold)
               + ", stuck " + (o.EffectiveStuckSamples > 0 ? "after " + o.StuckSamples + " identical samples" : "detection off")
               + ", plausible " + N(o.PlausibleMinFactor) + "-" + N(o.PlausibleMaxFactor) + " x nominal (else "
               + N(o.PlausibleMinMm) + "-" + N(o.PlausibleMaxMm) + " mm)";

        private static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
        private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static JsonNode ToJson(object value)
        {
            switch (value)
            {
                case null: return null;
                case bool b: return JsonValue.Create(b);
                case int i: return JsonValue.Create(i);
                case double d: return JsonValue.Create(d);
                case TimeSpan t: return JsonValue.Create(MachineLinkConfig.FormatTimeSpan(t));
                default: return JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture));
            }
        }

        private static string FormatValue(LaserSignalOptions o, string key)
        {
            PropertyInfo p = typeof(LaserSignalOptions).GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (p == null) return "(unknown key)";
            object v = p.GetValue(o);
            return v is TimeSpan t ? MachineLinkConfig.FormatTimeSpan(t) : "\"" + Convert.ToString(v, CultureInfo.InvariantCulture) + "\"";
        }

        private static string Reason(Exception ex)
        {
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
