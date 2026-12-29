using ExtrusionUI.Logic.Configuration;
using Prism.Mvvm;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace ExtrusionUI.Module.Display.ViewModels.Config
{
    /// <summary>
    /// One section of the Config screen (PLC connection now; Paths, Gauge, Export, Defaults, Display later). A section
    /// owns its fields, loads them from <see cref="IAppConfigService"/> and saves them back. The screen renders
    /// <see cref="Fields"/> / <see cref="AdvancedFields"/> generically; a section with extra UI (status, test button) gets
    /// its own DataTemplate in ConfigView.xaml that includes the generic field lists.
    /// </summary>
    public abstract class ConfigSectionViewModel : BindableBase
    {
        private string _sectionError;

        protected ConfigSectionViewModel(string key, string title, string help)
        {
            Key = key;
            Title = title;
            Help = help;
        }

        public string Key { get; }
        public string Title { get; }
        public string Help { get; }
        public string AutomationId => "ConfigSection_" + Key;

        public ObservableCollection<ConfigFieldViewModel> Fields { get; } = new ObservableCollection<ConfigFieldViewModel>();
        public ObservableCollection<ConfigFieldViewModel> AdvancedFields { get; } = new ObservableCollection<ConfigFieldViewModel>();
        public bool HasAdvanced => AdvancedFields.Count > 0;

        public bool IsDirty => Fields.Concat(AdvancedFields).Any(f => f.IsDirty);
        public bool HasErrors => Fields.Concat(AdvancedFields).Any(f => f.HasErrors) || SectionError != null;

        /// <summary>A cross-field problem (e.g. from MachineLinkOptions.Validate) shown under the section.</summary>
        public string SectionError
        {
            get => _sectionError;
            protected set
            {
                if (SetProperty(ref _sectionError, value)) OnStateChanged();
            }
        }

        /// <summary>Dirty/error state changed (the screen re-evaluates Save/Revert).</summary>
        public event EventHandler StateChanged;

        protected T Add<T>(T field, bool advanced = false) where T : ConfigFieldViewModel
        {
            (advanced ? AdvancedFields : Fields).Add(field);
            field.Changed += (s, e) => OnFieldChanged((ConfigFieldViewModel)s);
            return field;
        }

        protected virtual void OnFieldChanged(ConfigFieldViewModel field)
        {
            if (_sectionError != null) SectionError = null;   // re-checked on save
            OnStateChanged();
        }

        protected void OnStateChanged()
        {
            RaisePropertyChanged(nameof(IsDirty));
            RaisePropertyChanged(nameof(HasErrors));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Loads the saved values into the fields (also Revert).</summary>
        public abstract void Load();

        /// <summary>Saves the fields (called only when dirty and without field errors). Never throws.</summary>
        public abstract ConfigSaveResult Save();

        /// <summary>Message shown after a successful save of this section.</summary>
        public virtual string SavedMessage => "Saved.";

        /// <summary>Screen shown: start live updates.</summary>
        public virtual void Activate() { }

        /// <summary>Screen hidden: stop live updates, cancel background work.</summary>
        public virtual void Deactivate() { }
    }
}
