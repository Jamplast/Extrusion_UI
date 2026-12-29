using ExtrusionUI.Startup.Views;
using System.Windows;
using Prism.Modularity;
using Unity;
using Prism.Unity;
using Prism.Ioc;
using ExtrusionUI.Logic.Navigation;
using Prism.Regions;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.FileOperations;
//using ExtrusionUI.Logic.WebService;
using ExtrusionUI.Logic.UI_Intelligence;
using ExtrusionUI.Logic.ModbusTCP;
using ExtrusionUI.Logic.Configuration;
using ExtrusionUI.Module.Display;
using System.Diagnostics;

namespace ExtrusionUI.Startup
{
    class Bootstrapper : PrismBootstrapper
    {
        string[] startArgs;

        public Bootstrapper(string[] args)
        {
            startArgs = args;
        }

        protected override DependencyObject CreateShell()
        {
            return Container.Resolve<MainWindow>();
        }

        protected override void RegisterTypes(IContainerRegistry containerRegistry)
        {
            // File service first: the configuration logs through it.
            var fileService = new FileService();
            containerRegistry.RegisterInstance<IFileService>(fileService);

            // Layered configuration: appsettings.json beside the exe < %ProgramData%\ExtrusionUI\appsettings.json
            // < command line (--plc HOST[:PORT] | off). Invalid values are logged and fall back; never throws.
            var config = new AppConfigService(ConfigPaths.Default(), startArgs, message =>
            {
                Trace.WriteLine(message);
                try { fileService.AppendLog(message); } catch { }
            });
            containerRegistry.RegisterInstance<IAppConfigService>(config);

            // --traverse-settings: old Settings "Traverse" tab + its serial Get/Set commands (off by default; must be set
            // before UI_IntelligenceService/SettingItems are resolved).
            ExtrusionUI.Core.FeatureSwitches.TraverseSettings = CommandLineOverrides.ParseTraverseSettings(startArgs);
            if (ExtrusionUI.Core.FeatureSwitches.TraverseSettings)
            {
                try { fileService.AppendLog("Startup switch: --traverse-settings (Traverse settings tab and commands enabled)"); } catch { }
            }

            containerRegistry.RegisterSingleton<INavigationService, NavigationService>();
            containerRegistry.RegisterSingleton<ISerialService, SerialService>();
            // Machine (PLC) link via Jamplast.MachineLink, options from the configuration above (applied live on save).
            // Connection and run status changes are logged to log.txt.
            containerRegistry.RegisterInstance<IModbusTCPService>(new MachineLinkModbusTCPService(config, message =>
            {
                try { fileService.AppendLog(message); } catch { }
            }));
            containerRegistry.RegisterSingleton<IMachineLinkTester, MachineLinkTester>();
            // Line speed at the scanner from the PLC length counter (read only, same connection; started by DiameterView).
            containerRegistry.RegisterSingleton<ILineSpeedService, LineSpeedService>();
            containerRegistry.RegisterSingleton<IFilamentService, FilamentService>();
            containerRegistry.RegisterSingleton<ICsvService, CsvService>();
            containerRegistry.RegisterSingleton<IXmlService, XmlService>();
            //Container.RegisterType<IWebService, Logic.WebService.WebService>(new ContainerControlledLifetimeManager());
            containerRegistry.RegisterSingleton<IUI_IntelligenceService, UI_IntelligenceService>();

            StartFilamentService();
        }

        protected override void ConfigureModuleCatalog(IModuleCatalog moduleCatalog)
        {
            //moduleCatalog.AddModule(new ModuleInfo()
            //{
            //    ModuleName = "Module.Display",
            //    ModuleType = "ExtrusionUI.Module.Display.DisplayModule, ExtrusionUI.Module.Display",
            //    InitializationMode = InitializationMode.WhenAvailable,
            //});
            moduleCatalog.AddModule<DisplayModule>();
        }



        private void StartFilamentService()
        {
            // --source tcp:HOST:PORT, --ingest-ring N, --legacy-ingest
            IngestSettings.Parse(startArgs);

            // Exact match: the old Contains("-s") also fired on "--source" and turned on the legacy in-app simulation.
            bool simulation = startArgs != null && System.Array.IndexOf(startArgs, "-s") >= 0;
            IFilamentService filamentService = Container.Resolve<IFilamentService>();

            filamentService.IsSimulationModeActive = simulation;

            // Laser signal checks (axis dropout, implausible/frozen values): from the configuration, applied live on save.
            IAppConfigService config = Container.Resolve<IAppConfigService>();
            filamentService.ApplyLaserSignal(config.LaserSignal);
            config.LaserSignalChanged += (s, e) => filamentService.ApplyLaserSignal(config.LaserSignal);
            try { Container.Resolve<IFileService>().AppendLog("laser signal: " + LaserSignalConfig.Describe(config.LaserSignal)); } catch { }
        }

        private void StartWebService()
        {
            //IWebService filamentService = Container.Resolve<IWebService>();


        }

        //protected override IRegionBehaviorFactory ConfigureDefaultRegionBehaviors()
        //{
        //var behaviors = base.ConfigureDefaultRegionBehaviors();
        //behaviors.AddIfMissing(DependentViewRegionBehavior.BehaviorKey, typeof(DependentViewRegionBehavior));
        //return behaviors;
        //}
    }
}
