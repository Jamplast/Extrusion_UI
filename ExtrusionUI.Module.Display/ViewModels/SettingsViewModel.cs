using ExtrusionUI.Core;
using ExtrusionUI.Infrastructure.UI.Controls;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.FileOperations;
using ExtrusionUI.Logic.Navigation;
using ExtrusionUI.Logic.UI_Intelligence;
using Prism.Commands;
using Prism.Events;
using Prism.Mvvm;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;


namespace ExtrusionUI.Module.Display.ViewModels
{
    public class SettingsViewModel : BindableBase
    {
        IFilamentService _filamentService;
        IFileService _fileService;
        INavigationService _navigationService;
        IUI_IntelligenceService _iui_IntelligenceService;
        private DelegateCommand openSpoolDataFolder;
        private DelegateCommand closeSettingsView;
        public ObservableCollection<ViewModelBase> settingItems;

        /// <summary>Traverse items; empty unless started with --traverse-settings (then the Traverse tab is shown).</summary>
        public ObservableCollection<ViewModelBase> Traverse
        {
            get
            {
                return _iui_IntelligenceService.GetSettings().TryGetValue(StaticStrings.TRAVERSE, out var items)
                    ? items : new ObservableCollection<ViewModelBase>();
            }
        }

        /// <summary>--traverse-settings: tabbed layout (Production | Traverse). Off: Production content only, no tab strip.</summary>
        public bool ShowTraverseTab => FeatureSwitches.TraverseSettings;

        public bool ShowProductionOnly => !FeatureSwitches.TraverseSettings;

        public ObservableCollection<ViewModelBase> Production
        {
            get { return (ObservableCollection<ViewModelBase>)_iui_IntelligenceService.GetSettings()["Production"]; }
        }

        public ObservableCollection<ViewModelBase> Debug
        {
            get { return (ObservableCollection<ViewModelBase>)_iui_IntelligenceService.GetSettings()["Debug"]; }
        }
        public DelegateCommand CloseSettingsView
        {
            get { return closeSettingsView; }
            set { SetProperty(ref closeSettingsView, value); }
        }

        public DelegateCommand OpenSpoolDataFolder
        {
            get { return openSpoolDataFolder; }
            set { SetProperty(ref openSpoolDataFolder, value); }
        }

        

        public string VersionNumber
        {
            get
            {
                // Entry assembly (ExtrusionUI.Startup carries the app version); this module has none of its own.
                System.Reflection.Assembly assembly = System.Reflection.Assembly.GetEntryAssembly() ?? System.Reflection.Assembly.GetExecutingAssembly();
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(assembly.Location);
                return fvi.ProductVersion?.Split('+')[0] ?? fvi.FileVersion;
            }
        }

        /// <summary>"Machine configuration ›": opens the Config flyout (same region) once the access gate allows it.</summary>
        public DelegateCommand OpenMachineConfig { get; }

        /// <summary>"Diagnostics ›": closes this flyout and shows DiameterView's diagnostics flyout (its back arrow returns here).</summary>
        public DelegateCommand OpenDiagnostics { get; }

        private readonly IConfigAccessGate _configAccessGate;
        private readonly IEventAggregator _eventAggregator;

        public SettingsViewModel(IFilamentService filamentService, INavigationService navigationService, IFileService fileService, IUI_IntelligenceService iui_IntelligenceService, IConfigAccessGate configAccessGate, IEventAggregator eventAggregator)
        {
            _filamentService = filamentService;
            _fileService = fileService;
            _navigationService = navigationService;
            _iui_IntelligenceService = iui_IntelligenceService;
            _configAccessGate = configAccessGate;
            _eventAggregator = eventAggregator;
            _filamentService.PropertyChanged += _filamentService_PropertyChanged;

            CloseSettingsView = new DelegateCommand(CloseView_Click);
            OpenSpoolDataFolder = new DelegateCommand(OpenSpoolDataFolder_Click);
            OpenMachineConfig = new DelegateCommand(OpenMachineConfig_Click);
            OpenDiagnostics = new DelegateCommand(() => _eventAggregator.GetEvent<OpenDiagnosticsEvent>().Publish());

        }

        private async void OpenMachineConfig_Click()
        {
            try
            {
                if (_configAccessGate != null && !await _configAccessGate.RequestAccessAsync()) return;
                _navigationService.NavigateToRegion("SettingsRegion", "ConfigView");
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Open machine configuration failed: " + ex.Message); }
        }

        private void CloseView_Click()
        {
            
        }

        private void OpenSpoolDataFolder_Click()
        {
            // .NET 8 needs UseShellExecute=true to open a folder (otherwise Win32Exception "Access is denied" -> crash).
            try { Process.Start(new ProcessStartInfo { FileName = _fileService.EnvironmentDirectory, UseShellExecute = true, Verb = "open" }); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Open folder failed: " + ex.Message); }
        }
        private void _filamentService_PropertyChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged("SpoolNumber");
        }

        public void CloseSettings()
        {
            _navigationService.ClearRegion("SettingsRegion");
        }
    }

    /// <summary>Settings flyout -> DiameterView: close Settings and show the diagnostics flyout.</summary>
    public sealed class OpenDiagnosticsEvent : PubSubEvent { }
}
