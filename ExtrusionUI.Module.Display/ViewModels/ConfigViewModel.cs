using ExtrusionUI.Logic.Configuration;
using ExtrusionUI.Logic.ModbusTCP;
using ExtrusionUI.Logic.Navigation;
using ExtrusionUI.Module.Display.ViewModels.Config;
using Prism.Commands;
using Prism.Mvvm;
using Prism.Regions;
using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace ExtrusionUI.Module.Display.ViewModels
{
    /// <summary>
    /// Machine configuration flyout (SettingsRegion, so it is mutually exclusive with Settings and Diagnostics).
    /// A list of <see cref="ConfigSectionViewModel"/>; Save writes every changed section, Revert reloads them.
    /// Not kept alive: each visit starts from the saved values.
    /// </summary>
    public class ConfigViewModel : BindableBase, IRegionMemberLifetime
    {
        private readonly IAppConfigService _config;
        private readonly INavigationService _navigationService;
        private string _statusMessage;
        private bool _statusIsError;

        public ConfigViewModel(IAppConfigService config, IModbusTCPService modbus, IMachineLinkTester tester, INavigationService navigationService,
                               ILineSpeedService lineSpeed)
        {
            _config = config;
            _navigationService = navigationService;

            // Sections, top to bottom. Later rounds: Paths, Gauge, Export, Defaults, Display.
            Sections.Add(new PlcConnectionSectionViewModel(config, modbus, tester));
            Sections.Add(new LineSpeedSectionViewModel(config, lineSpeed));
            Sections.Add(new LaserSignalSectionViewModel(config));

            foreach (ConfigSectionViewModel s in Sections)
                s.StateChanged += Section_StateChanged;

            SaveCommand = new DelegateCommand(Save, CanSave);
            RevertCommand = new DelegateCommand(Revert, () => Sections.Any(s => s.IsDirty || s.HasErrors));
            BackCommand = new DelegateCommand(() => _navigationService.NavigateToRegion("SettingsRegion", "SettingsView"));
        }

        public bool KeepAlive => false;

        public ObservableCollection<ConfigSectionViewModel> Sections { get; } = new ObservableCollection<ConfigSectionViewModel>();

        public DelegateCommand SaveCommand { get; }
        public DelegateCommand RevertCommand { get; }
        public DelegateCommand BackCommand { get; }

        public string SiteFilePath => _config.Paths.SiteFile;

        public string StatusMessage { get => _statusMessage; private set => SetProperty(ref _statusMessage, value); }
        public bool StatusIsError { get => _statusIsError; private set => SetProperty(ref _statusIsError, value); }

        /// <summary>Called by the view when shown/hidden (Loaded/Unloaded).</summary>
        public void Activate()
        {
            foreach (ConfigSectionViewModel s in Sections) s.Activate();
        }

        public void Deactivate()
        {
            foreach (ConfigSectionViewModel s in Sections) s.Deactivate();
        }

        private bool CanSave() => Sections.Any(s => s.IsDirty) && !Sections.Any(s => s.HasErrors);

        private void Save()
        {
            string message = null;
            foreach (ConfigSectionViewModel s in Sections.Where(s => s.IsDirty).ToList())
            {
                ConfigSaveResult r = s.Save();
                if (!r.Success)
                {
                    SetStatus(s.Title + ": not saved. " + r.Error, true);
                    return;
                }
                message = message == null ? s.SavedMessage : message + " " + s.SavedMessage;
            }
            SetStatus(message ?? "Nothing to save.", false);
        }

        private void Revert()
        {
            foreach (ConfigSectionViewModel s in Sections) s.Load();
            SetStatus("Changes discarded.", false);
        }

        private void Section_StateChanged(object sender, EventArgs e)
        {
            SaveCommand.RaiseCanExecuteChanged();
            RevertCommand.RaiseCanExecuteChanged();
            if (StatusMessage != null && Sections.Any(s => s.IsDirty)) StatusMessage = null;   // editing again: old feedback is stale
        }

        private void SetStatus(string message, bool isError)
        {
            StatusIsError = isError;
            StatusMessage = message;
        }
    }
}
