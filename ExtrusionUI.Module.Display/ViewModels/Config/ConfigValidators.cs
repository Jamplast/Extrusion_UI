using System;
using System.Globalization;
using System.Linq;
using System.Net;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>Validators for Config screen fields: null = valid, else a short message (shown under the box and in the keypad).</summary>
    public static class ConfigValidators
    {
        public static Func<string, string> WholeNumber(long min, long max)
            => text =>
            {
                string t = (text ?? string.Empty).Trim();
                if (t.Length == 0) return "Enter a value";
                if (!long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out long v)) return "Whole numbers only";
                if (v < min || v > max) return $"Must be {min} to {max}";
                return null;
            };

        public static Func<string, string> Number(double min, double max)
            => text =>
            {
                string t = (text ?? string.Empty).Trim();
                if (t.Length == 0) return "Enter a value";
                if (!TryNumber(t, out double v)) return "Numbers only";
                if (v < min || v > max) return $"Must be {min.ToString(CultureInfo.CurrentCulture)} to {max.ToString(CultureInfo.CurrentCulture)}";
                return null;
            };

        /// <summary>IPv4 address or host name; empty is allowed only when <paramref name="required"/> returns false.</summary>
        public static Func<string, string> Host(Func<bool> required)
            => text =>
            {
                string t = (text ?? string.Empty).Trim();
                if (t.Length == 0) return required() ? "Enter the PLC IP address or host name" : null;
                if (t.Length > 253) return "Too long";
                if (t.Any(char.IsWhiteSpace)) return "No spaces";
                if (t.All(c => char.IsDigit(c) || c == '.'))
                {
                    string[] parts = t.Split('.');
                    bool ok = parts.Length == 4 && parts.All(p => p.Length > 0 && p.Length <= 3 && int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out int b) && b <= 255);
                    return ok ? null : "Not a valid IP address (e.g. 192.168.3.5)";
                }
                if (IPAddress.TryParse(t, out IPAddress ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return null;
                if (!t.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '.')) return "Letters, digits, '-' and '.' only";
                if (t.StartsWith("-") || t.StartsWith(".") || t.EndsWith("-") || t.Contains("..")) return "Not a valid host name";
                return null;
            };

        public static bool TryNumber(string text, out double value)
            => double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out value)
               && !double.IsNaN(value) && !double.IsInfinity(value);
    }
}
