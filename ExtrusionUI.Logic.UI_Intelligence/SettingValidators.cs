using ExtrusionUI.Infrastructure.UI.Controls;
using System;
using System.Globalization;

namespace ExtrusionUI.Logic.UI_Intelligence
{
    /// <summary>
    /// Validators/hints for the settings flyout. Each returns null when the text is acceptable, otherwise a short message.
    /// Parsing matches the rest of the app (double.TryParse, current culture). Cross-field rules compare against the
    /// other item's current Value and are skipped while that value is unset/0, so a fresh setup can be entered in any order.
    /// </summary>
    internal static class SettingValidators
    {
        private const NumberStyles Num = NumberStyles.Float;

        internal static bool TryNum(string s, out double v)
            => double.TryParse((s ?? string.Empty).Trim(), Num, CultureInfo.CurrentCulture, out v)
               && !double.IsNaN(v) && !double.IsInfinity(v);

        /// <summary>The other item's value when it is a positive number, otherwise NaN ("not set").</summary>
        private static double Ref(ViewModelBase item)
            => TryNum(item?.Value?.ToString(), out double v) && v > 0 ? v : double.NaN;

        private static string Fmt(double v) => v.ToString("0.00##", CultureInfo.CurrentCulture);

        internal static Func<string, string> Number(bool allowEmpty, bool allowNegative = false, bool mustBePositive = false)
            => text =>
            {
                if (string.IsNullOrWhiteSpace(text)) return allowEmpty ? null : "Enter a value";
                if (!TryNum(text, out double v)) return "Numbers only";
                if (!allowNegative && v < 0) return "Must not be negative";
                if (mustBePositive && v <= 0) return "Must be greater than 0";
                return null;
            };

        internal static Func<string, string> WholeNumber()
            => text =>
            {
                if (string.IsNullOrWhiteSpace(text)) return "Enter a value";
                return int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out _) ? null : "Whole numbers only";
            };

        /// <summary>Number &gt; 0 that must be above <paramref name="lowerBound"/> (when set).</summary>
        internal static Func<string, string> Above(ViewModelBase lowerBound, bool allowEmpty)
            => text =>
            {
                string e = Number(allowEmpty, mustBePositive: !allowEmpty)(text);
                if (e != null || string.IsNullOrWhiteSpace(text)) return e;
                TryNum(text, out double v);
                if (allowEmpty && v == 0) return null;          // 0 = not used (falls back to the limit)
                double r = Ref(lowerBound);
                return !double.IsNaN(r) && v <= r ? $"Must be greater than {lowerBound.ParameterName} ({Fmt(r)})" : null;
            };

        /// <summary>Number &gt; 0 that must be below <paramref name="upperBound"/> (when set).</summary>
        internal static Func<string, string> Below(ViewModelBase upperBound, bool allowEmpty)
            => text =>
            {
                string e = Number(allowEmpty, mustBePositive: !allowEmpty)(text);
                if (e != null || string.IsNullOrWhiteSpace(text)) return e;
                TryNum(text, out double v);
                if (allowEmpty && v == 0) return null;
                double r = Ref(upperBound);
                return !double.IsNaN(r) && v >= r ? $"Must be less than {upperBound.ParameterName} ({Fmt(r)})" : null;
            };

        internal static Func<string> AboveHint(ViewModelBase lowerBound, string unit, bool allowEmpty)
            => () =>
            {
                double r = Ref(lowerBound);
                string s = double.IsNaN(r) ? "Greater than 0" : $"Greater than {Fmt(r)} {unit}";
                return allowEmpty ? s + " (empty = off)" : s;
            };

        internal static Func<string> BelowHint(ViewModelBase upperBound, string unit, bool allowEmpty)
            => () =>
            {
                double r = Ref(upperBound);
                string s = double.IsNaN(r) ? "Greater than 0" : $"Less than {Fmt(r)} {unit}";
                return allowEmpty ? s + " (empty = off)" : s;
            };
    }
}
