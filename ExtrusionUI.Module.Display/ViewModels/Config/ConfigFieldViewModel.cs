using Prism.Mvvm;
using System;
using System.Collections;
using System.ComponentModel;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>
    /// One editable value on the Config screen. Holds the raw text as typed (so an invalid entry is known and blocks Save),
    /// validates it on every change (INotifyDataErrorInfo: red border + message in the view, same look as the Settings
    /// inputs) and tracks whether it differs from the saved value.
    /// </summary>
    public class ConfigFieldViewModel : BindableBase, INotifyDataErrorInfo
    {
        private static readonly string[] NoErrors = new string[0];
        private string _text = string.Empty;
        private string _error;

        public ConfigFieldViewModel(string key, string label, string unit = null, string helpText = null, Func<string, string> validator = null)
        {
            Key = key;
            Label = label;
            Unit = unit;
            HelpText = helpText;
            Validator = validator ?? (_ => null);
        }

        /// <summary>Stable id (configuration key); also the UI automation id prefix.</summary>
        public string Key { get; }
        public string Label { get; }
        public string Unit { get; }
        public string HelpText { get; }

        /// <summary>null when valid, else a short message. Also used by the on-screen keypad before it commits.</summary>
        public Func<string, string> Validator { get; private set; }

        /// <summary>Allowed-range text for the keypad.</summary>
        public Func<string> Hint { get; set; }

        /// <summary>Width of the value box (wider for host names).</summary>
        public double BoxWidth { get; set; } = 104;

        /// <summary>Keypad address mode (several dots, letters from a physical keyboard).</summary>
        public bool IsAddress { get; set; }

        public string AutomationId => "Config_" + Key;

        public string Text
        {
            get => _text;
            set
            {
                if (SetProperty(ref _text, value ?? string.Empty))
                {
                    Revalidate();
                    OnTextChanged();
                    RaisePropertyChanged(nameof(IsDirty));
                    Changed?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        /// <summary>The value as last loaded/saved.</summary>
        public string SavedText { get; private set; } = string.Empty;

        public bool IsDirty => !string.Equals((Text ?? string.Empty).Trim(), SavedText, StringComparison.Ordinal);

        public string Error => _error;

        /// <summary>Raised after Text, IsDirty or the error changed.</summary>
        public event EventHandler Changed;

        /// <summary>Sets the saved value and the text (not dirty afterwards).</summary>
        public void Load(string text)
        {
            SavedText = (text ?? string.Empty).Trim();
            if (_text == SavedText)
            {
                Revalidate();
                RaisePropertyChanged(nameof(IsDirty));
                Changed?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Text = SavedText;
            }
        }

        public void SetValidator(Func<string, string> validator)
        {
            Validator = validator ?? (_ => null);
            Revalidate();
        }

        /// <summary>Re-runs the validator (e.g. after a field it depends on changed).</summary>
        public void Revalidate()
        {
            string error;
            try { error = Validator(_text ?? string.Empty); }
            catch (Exception ex) { error = ex.Message; }
            if (error == _error) return;
            _error = error;
            RaisePropertyChanged(nameof(Error));
            RaisePropertyChanged(nameof(HasErrors));
            ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(nameof(Text)));
            Changed?.Invoke(this, EventArgs.Empty);
        }

        protected virtual void OnTextChanged() { }

        // INotifyDataErrorInfo
        public bool HasErrors => _error != null;
        public event EventHandler<DataErrorsChangedEventArgs> ErrorsChanged;
        public IEnumerable GetErrors(string propertyName)
            => _error != null && (string.IsNullOrEmpty(propertyName) || propertyName == nameof(Text)) ? new[] { _error } : NoErrors;
    }

    /// <summary>On/off value (stored as "True"/"False" in <see cref="ConfigFieldViewModel.Text"/>).</summary>
    public class ConfigToggleFieldViewModel : ConfigFieldViewModel
    {
        public ConfigToggleFieldViewModel(string key, string label, string helpText = null)
            : base(key, label, null, helpText)
        {
        }

        public bool IsOn
        {
            get => string.Equals(Text, bool.TrueString, StringComparison.OrdinalIgnoreCase);
            set => Text = value ? bool.TrueString : bool.FalseString;
        }

        protected override void OnTextChanged() => RaisePropertyChanged(nameof(IsOn));
    }
}
