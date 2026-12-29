using Prism.Commands;
using Prism.Mvvm;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ExtrusionUI.Infrastructure.UI.Controls
{
    public class ViewModelBase : BindableBase
    {
        public string ParameterName { get; set; }
        public string HardwareType { get; set; }
        public bool IsSerialCommand { get; set; }
        public string SerialCommand { get; set; }
        public bool IsXmLParameter { get; set; }
        public string XmlParameterName { get; set; }
        public string ParameterType { get; set; }
        //public string Unit { get; set; }
        public DelegateCommand<ViewModelBase> EnterCommand { get; set; }

        // Presentation/validation metadata for the settings flyout and the on-screen keypad. Plain auto-properties on
        // purpose: UI_IntelligenceService saves/sends on ANY PropertyChanged of an item, so these must never raise it.

        /// <summary>Section heading the item is grouped under in the settings flyout (e.g. "Diameter limits").</summary>
        public string Section { get; set; }
        /// <summary>Short helper text shown under the section heading (taken from the first item of the section).</summary>
        public string SectionHelp { get; set; }
        /// <summary>Tooltip for the field.</summary>
        public string HelpText { get; set; }
        /// <summary>Whether the on-screen keypad offers the +/- key.</summary>
        public bool AllowNegative { get; set; }
        /// <summary>Validates the proposed text; returns null when valid, otherwise a short error message.
        /// Invalid text is never written to Value (so it is neither saved nor sent).</summary>
        public Func<string, string> Validator { get; set; }
        /// <summary>Allowed-range hint shown by the keypad (evaluated when it opens, so it reflects the other limits).</summary>
        public Func<string> ValidationHint { get; set; }
        /// <summary>Numeric display/storage format (e.g. "0.00##"); null = text is kept as entered. Applied in the Value
        /// setter, so loading, the keypad, physical entry and device replies all store the same normalised string.</summary>
        public string DisplayFormat { get; set; }

        /// <summary>Formats a numeric string with <paramref name="format"/>; empty or non-numeric text is returned unchanged.</summary>
        public static string NormaliseNumber(string text, string format)
        {
            if (string.IsNullOrEmpty(format) || string.IsNullOrWhiteSpace(text)) return text;
            return double.TryParse(text.Trim(), out double v) && !double.IsNaN(v) && !double.IsInfinity(v)
                ? (v == 0 ? 0.0 : v).ToString(format) : text;   // no "-0.00"
        }

        private object value;
        public virtual object Value
        {
            get
            {
                return this.value;
            }
            set
            {
                this.value = DisplayFormat != null && value is string s ? NormaliseNumber(s, DisplayFormat) : value;
                RaisePropertyChanged();
            }
        }




    }
}
