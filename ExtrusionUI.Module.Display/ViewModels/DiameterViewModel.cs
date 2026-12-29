using Prism.Commands;
using Prism.Mvvm;
using System;
using ExtrusionUI.Logic.Filament;
using ExtrusionUI.Logic.Navigation;
using ExtrusionUI.WindowForms.ZedGraphUserControl;
using System.Windows.Media;
using ExtrusionUI.Logic.SerialCommunications;
using ExtrusionUI.Core;
using ExtrusionUI.Logic.UI_Intelligence;
using System.Windows;
using ExtrusionUI.Logic.ModbusTCP;

namespace ExtrusionUI.Module.Display.ViewModels
{
    public class DiameterViewModel : BindableBase
    {

        private readonly ISerialService _serialService;
        private readonly IUI_IntelligenceService _iui_IntelligenceService;
        private readonly IModbusTCPService _modbusTCPService;
        private readonly ExtrusionUI.Logic.FileOperations.IFileService _fileService;

        public IFilamentService _filamentService { get; }
        public DelegateCommand ResetGraph { get; private set; }
        public DelegateCommand StartCapture { get; private set; }
        public DelegateCommand StopCapture { get; private set; }
        public DelegateCommand Settings { get; private set; }


        private DelegateCommand<object> _homeCommand;
        public DelegateCommand<object> HomeCommand => _homeCommand ?? (_homeCommand = new DelegateCommand<object>(ExecuteHomeCommand));

        private DelegateCommand<object> _runCommand;
        public DelegateCommand<object> RunCommand => _runCommand ?? (_runCommand = new DelegateCommand<object>(ExecuteRunCommand));

        private DelegateCommand<object> _stopCommand;
        public DelegateCommand<object> StopCommand => _stopCommand ?? (_stopCommand = new DelegateCommand<object>(ExecuteStopCommand));

        private DelegateCommand<object> _eStopCommand;
        public DelegateCommand<object> EStopCommand => _eStopCommand ?? (_eStopCommand = new DelegateCommand<object>(ExecuteEStopCommand));

        private DelegateCommand<object> _runTraverseToStart;
        public DelegateCommand<object> RunTraverseToStart => _runTraverseToStart ?? (_runTraverseToStart = new DelegateCommand<object>(ExecuteRunTraverseToStartCommand, CanExecuteRunTraverseToStartCommand));

        private int _serialBufferSize;
        public int SerialBufferSize
        {
            get { return _serialBufferSize; }
            set { SetProperty(ref _serialBufferSize, value); }
        }
        private int _serialBufferLargestSize;
        public int SerialBufferLargestSize
        {
            get { return _serialBufferLargestSize; }
            set { SetProperty(ref _serialBufferLargestSize, value); }
        }

        

        private bool startButtonMask = false;
        private void ExecuteHomeCommand(object obj)
        {
            _serialService.SendSerialData(new SerialCommand() { Command = "home", DeviceID = "1" });
        }

        private void ExecuteRunCommand(object obj)
        {
            //_serialService.SendSerialData(new SerialCommand() { Command = "run", DeviceID = "1" });
        }

        private void ExecuteStopCommand(object obj)
        {
            //_serialService.SendSerialData(new SerialCommand() { Command = "stop", DeviceID = "1" });
        }

        private void ExecuteEStopCommand(object obj)
        {
            _serialService.SendSerialData(new SerialCommand() { Command = "estop", DeviceID = "1" });
        }

        private void ExecuteRunTraverseToStartCommand(object obj)
        {
            _serialService.SendSerialData(new SerialCommand() { Command = "RunTraverseToStart", DeviceID = "1" });
        }

        private bool CanExecuteRunTraverseToStartCommand(object arg)
        {
            return _filamentService.FilamentServiceVariables[StaticStrings.TRAVERSEMOTIONSTATUS] == "Stopped";

        }

        private bool settingsOpen;
        public bool SettingsOpen
        {
            get { return settingsOpen; }
            private set { settingsOpen = value; RaisePropertyChanged(); }
        }

        public GradientStopCollection StartButtonGradientCollection
        {
            get { return GetStartButtonGradient(); }
        }

        public GradientStopCollection StopButtonGradientCollection
        {
            get { return GetStopButtonGradient(); }
        }

        private INavigationService _navigationService;

        public string Diameter
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.X_ACTUALDIAMETER]; }
        }

        public string HighestValue
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.HIGHESTVALUE]; }
        }

        public string LowestValue
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.LOWESTVALUE]; }
        }

        public string SpoolNumber
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.SPOOLNUMBER]; }
        }

        public string SpoolRPM
        {
            get { return _filamentService.FilamentServiceVariables["SpoolRPM"]; }
        }

        public string Tolerance
        {
            get { return _filamentService.FilamentServiceVariables["Tolerance"]; }
        }

        public string SpecificGravity
        {
            get { return _filamentService.FilamentServiceVariables["SpecificGravity"]; }
        }

        public bool CaptureStarted
        {
            get { return _filamentService.CaptureStarted; }
        }

        public string PullerRPM
        {
            get { return _filamentService.FilamentServiceVariables["velocity"]; }
        }

        public string FilamentLength
        {
            get { return _filamentService.FilamentServiceVariables["FilamentLength"]; }
        }

        public string SpoolWeight
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.SPOOLWEIGHT]; }
        }

        public string Feedrate
        {
            get { return _filamentService.FilamentServiceVariables["Feedrate"]; }
        }

        public string OutputRate
        {
            get { return _filamentService.FilamentServiceVariables["OutputRate"]; }
        }

        public string Duration
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.DURATION]; }
        }

        public string RemainingTime
        {
            get { return _filamentService.FilamentServiceVariables["RemainingTime"]; }
        }

        public string KeepAlive
        {
            get { return _filamentService.FilamentServiceVariables["KeepAlive"]; }
        }

        public string TraverseMotionStatus
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.TRAVERSEMOTIONSTATUS]; }
        }

        public string SpoolMotionStatus
        {
            get { return _filamentService.FilamentServiceVariables[StaticStrings.SPOOLMOTIONSTATUS]; }
        }

        

        private object settingsView;
        public object SettingsView
        {
            get { return settingsView; }
            private set { settingsView = value; RaisePropertyChanged(); }
        }

        public DiameterViewModel(IFilamentService filamentService, INavigationService navigationService, ISerialService serialService, IUI_IntelligenceService iui_IntelligenceService, IModbusTCPService modbusTCPService,
                                 ExtrusionUI.Logic.FileOperations.IFileService fileService)
        {
            _fileService = fileService;
            _filamentService = filamentService;
            _navigationService = navigationService;
            _navigationService.RegionCleared += _navigationService_RegionCleared;
            _filamentService.PropertyChanged += _filamentService_PropertyChanged;
            _filamentService.StopWatchedTimeChanged += _filamentService_StopWatchedTimeChanged;
            _serialService = serialService;
            _iui_IntelligenceService = iui_IntelligenceService;
            _modbusTCPService = modbusTCPService;
            _modbusTCPService.RunStatusChanged += _modbusTCPService_RunStatusChanged;
            _modbusTCPService.Start();

            ResetGraph = new DelegateCommand(ResetGraph_Click);
            StartCapture = new DelegateCommand(StartCapture_Click);
            StopCapture = new DelegateCommand(StopCapture_Click, CanStopCapture);
            Settings = new DelegateCommand(Settings_Click);

            StartCapture.RaiseCanExecuteChanged();
            _serialService.SerialBufferSizeChanged += _serialService_SerialBufferSizeChanged;

            // Ingest health (2 Hz): one stats snapshot + one string per tick.
            _ingestTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _ingestTimer.Tick += (_, _) => { try { UpdateIngestStatus(); } catch (Exception ex) { System.Diagnostics.Trace.WriteLine("ingest status: " + ex.Message); } };
            _ingestTimer.Start();
        }

        private readonly System.Windows.Threading.DispatcherTimer _ingestTimer;
        private readonly System.Diagnostics.Stopwatch _ingestClock = System.Diagnostics.Stopwatch.StartNew();
        private long _lastIngestSamples, _lastIngestDropped;
        private double _lastIngestSeconds;

        private string _ingestStatusText = "";
        public string IngestStatusText
        {
            get { return _ingestStatusText; }
            set { SetProperty(ref _ingestStatusText, value); }
        }

        private void UpdateIngestStatus()
        {
            var stats = _serialService.GetIngestStats();
            if (stats == null)
            {
                IngestStatusText = _serialService.IngestDescription;
                return;
            }
            var s = stats.Value;
            double now = _ingestClock.Elapsed.TotalSeconds;
            double dt = Math.Max(0.001, now - _lastIngestSeconds);
            double rate = (s.DiameterSamples - _lastIngestSamples) / dt;
            double dropRate = (s.DroppedSamples - _lastIngestDropped) / dt;
            _lastIngestSeconds = now;
            _lastIngestSamples = s.DiameterSamples;
            _lastIngestDropped = s.DroppedSamples;

            IngestStatusText =
                $"{(s.Connected ? "connected" : "DISCONNECTED")}  {rate:N0} samples/s\n" +
                $"ring {s.RingDepthNow:N0}/{s.RingCapacity:N0}\n" +
                $"dropped {s.DroppedSamples:N0} ({dropRate:N0}/s)\n" +
                $"checksum err {s.ChecksumErrors:N0}  malformed {s.MalformedFrames:N0}\n" +
                $"reconnects {s.Reconnects:N0}  handler exc {_serialService.HandlerExceptions:N0}\n" +
                UiFrameLine(dt);
        }

        private long _uiTicks, _uiRt, _uiRtPrep, _uiRtPaint, _uiHist, _uiHistN;

        /// <summary>"ui 20 fps  rt 0.4+6.1 ms (max 9)  hist 12 ms": tick rate, realtime prepare+paint avg, historical avg.</summary>
        private string UiFrameLine(double dt)
        {
            double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long t = Views.UiFrameStats.Ticks, rt = Views.UiFrameStats.RtFrames, hn = Views.UiFrameStats.HistFrames;
            long dRt = Math.Max(1, rt - _uiRt), dHn = Math.Max(1, hn - _uiHistN);
            string line = $"ui {(t - _uiTicks) / dt:N0} fps  rt {(Views.UiFrameStats.RtPrepare - _uiRtPrep) * ms / dRt:0.0}+{(Views.UiFrameStats.RtPaint - _uiRtPaint) * ms / dRt:0.0} ms" +
                          $" (max {Views.UiFrameStats.RtMax * ms:0})  hist {(Views.UiFrameStats.Hist - _uiHist) * ms / dHn:0} ms";
            _uiTicks = t; _uiRt = rt; _uiRtPrep = Views.UiFrameStats.RtPrepare; _uiRtPaint = Views.UiFrameStats.RtPaint;
            _uiHist = Views.UiFrameStats.Hist; _uiHistN = hn;
            Views.UiFrameStats.RtMax = 0;
            return line;
        }

        private void _modbusTCPService_RunStatusChanged(object sender, EventArgs e)
        {
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                UInt16 runStatus = (UInt16)sender;

                // Low byte 2..3 or >9 = running (canonical rule now lives in Jamplast.MachineLink).
                // Raised only for a changed, confirmed value: a lost/restored PLC connection with the machine still
                // running does not come here (the spool goes on). Handled in order on the UI thread, so a start that
                // follows a stop always sees the finished stop and opens a new spool.
                bool running = Jamplast.MachineLink.RunStatus.IsRunning(runStatus);
                bool wasCapturing = _filamentService.CaptureStarted;
                string spoolBefore = _filamentService.FilamentServiceVariables[StaticStrings.SPOOLNUMBER];
                if (running)
                    StartCapture_Click();
                else
                    StopCapture_Click();
                LogPlc(running
                    ? (wasCapturing ? "PLC running (status " + runStatus + "): capture already running, spool " + spoolBefore
                                    : "capture started by PLC (status " + runStatus + "), spool " + _filamentService.FilamentServiceVariables[StaticStrings.SPOOLNUMBER])
                    : (wasCapturing ? "capture stopped by PLC (status " + runStatus + "), spool " + spoolBefore
                                    : "PLC stopped (status " + runStatus + "): no capture running"));
            }));
        }

        private void LogPlc(string message)
        {
            try { _fileService?.AppendLog(message); } catch { }
        }

        private void _serialService_SerialBufferSizeChanged(object sender, EventArgs e)
        {
            SerialBufferSize = (int)sender;
            if (_filamentService.CaptureStarted)
                SerialBufferLargestSize = SerialBufferSize > SerialBufferLargestSize ? SerialBufferSize : SerialBufferLargestSize;
            else
                SerialBufferLargestSize = 0;
        }

        private void _filamentService_StopWatchedTimeChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged("Duration");
        }

        private void _navigationService_RegionCleared(object sender, EventArgs e)
        {
            if (sender.ToString() == "SettingsRegion")
            {
                SettingsOpen = false;
            }
        }

        private void _filamentService_PropertyChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged("SpoolNumber");
            RaisePropertyChanged("BatchNumber");

            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                RunTraverseToStart.RaiseCanExecuteChanged();
                StartCapture.RaiseCanExecuteChanged();
                StopCapture.RaiseCanExecuteChanged();

               
            }));

            if(_filamentService.FilamentServiceVariables[StaticStrings.SPOOLMOTIONSTATUS] == "Stopped")
            {
                
            }
            if (_filamentService.CaptureStarted && 
                (_filamentService.FilamentServiceVariables[StaticStrings.SPOOLMOTIONSTATUS] == "Stopped" ||
                _filamentService.FilamentServiceVariables[StaticStrings.SPOOLMOTIONSTATUS] == "None") 
                && _filamentService.FilamentServiceVariables[StaticStrings.LOGGERMOTIONSTATE] == "StopCapture")
            {
                //if(startButtonMask)
                //{
                //    startButtonMask = false;
                //    return;
                //}
                
                _filamentService.CaptureStarted = false;
                RaisePropertyChanged("CaptureStarted");
                RaisePropertyChanged("StartButtonGradientCollection");
                RaisePropertyChanged("StopButtonGradientCollection");
                RaisePropertyChanged("SpoolNumber");
                _filamentService.FilamentServiceVariables[StaticStrings.LOGGERMOTIONSTATE] = "StopCapture";

            }
            if(_filamentService.FilamentServiceVariables.ContainsKey(StaticStrings.LOGGERMOTIONSTATE)
                && _filamentService.FilamentServiceVariables[StaticStrings.LOGGERMOTIONSTATE] == "RunCapture" 
                )
            {
                StartCapture_Click();
            }
            if (_filamentService.FilamentServiceVariables.ContainsKey(StaticStrings.LOGGERMOTIONSTATE)
                && _filamentService.FilamentServiceVariables[StaticStrings.LOGGERMOTIONSTATE] == "StopCapture"
                && _filamentService.FilamentServiceVariables[StaticStrings.SPOOLMOTIONSTATUS] != "Stopping"
                )
            {
                StopCapture_Click();
            }
            if (_filamentService.CaptureStarted)
            {

                double HighestValue = 0;
                double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.HIGHESTVALUE], out HighestValue);

                double LowestValue = 0;
                double.TryParse(_filamentService.FilamentServiceVariables[StaticStrings.LOWESTVALUE], out LowestValue);


                


            }

        }

        private void ResetGraph_Click()
        {
            ZedGraphPlotModel.GetPlot("HistoricalModel").ZoomOutAll();
            Views.ScottDiameterChart.RequestZoomOutAll();
        }

        private void StartCapture_Click()
        {
            if (!_filamentService.CaptureStarted)
            {
                //startButtonMask = true;
                _filamentService.CaptureStarted = true;
                RaisePropertyChanged("CaptureStarted");
                RaisePropertyChanged("RealTimeModel");
                RaisePropertyChanged("StartButtonGradientCollection");
                RaisePropertyChanged("StopButtonGradientCollection");
                RaisePropertyChanged("SpoolNumber");
                _filamentService.FilamentServiceVariables[StaticStrings.LOGGERMOTIONSTATE] = "RunCapture";
                StopCapture.RaiseCanExecuteChanged();
                ExecuteRunCommand(null);
            }
        }

        

        private void StopCapture_Click()
        {
            if (_filamentService.CaptureStarted)
            {
                _filamentService.CaptureStarted = false;
                RaisePropertyChanged("CaptureStarted");
                RaisePropertyChanged("StartButtonGradientCollection");
                RaisePropertyChanged("StopButtonGradientCollection");
                RaisePropertyChanged("SpoolNumber");
                ExecuteStopCommand(null);
            }
        }

        private bool CanStopCapture()
        {
            return _filamentService.CaptureStarted;
        }

        private void Settings_Click()
        {
            SettingsOpen = true;
            _navigationService.NavigateToRegion("SettingsRegion", "SettingsView");
        }
        private GradientStopCollection GetStartButtonGradient()
        {
            GradientStopCollection gradientStartCollection = new GradientStopCollection();

            if (_filamentService.CaptureStarted)
            {
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00FF00"), Offset = 0 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00FC00"), Offset = 0.21 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00F200"), Offset = 0.38 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00E100"), Offset = 0.53 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00C900"), Offset = 0.67 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF00AA00"), Offset = 0.81 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF008500"), Offset = 0.94 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF007300"), Offset = 1 });

            }
            else
            {
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#e6e6e6"), Offset = 0 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#d9d9d9"), Offset = 0.21 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#cccccc"), Offset = 0.38 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#bfbfbf"), Offset = 0.53 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#b3b3b3"), Offset = 0.67 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#a6a6a6"), Offset = 0.81 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#999999"), Offset = 0.94 });
                gradientStartCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#8c8c8c"), Offset = 1 });
            }
            return gradientStartCollection;

        }

        private GradientStopCollection GetStopButtonGradient()
        {
            GradientStopCollection gradientStopCollection = new GradientStopCollection();
            if (_filamentService.CaptureStarted)
            {
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#e6e6e6"), Offset = 0 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#d9d9d9"), Offset = 0.21 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#cccccc"), Offset = 0.38 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#bfbfbf"), Offset = 0.53 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#b3b3b3"), Offset = 0.67 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#a6a6a6"), Offset = 0.81 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#999999"), Offset = 0.94 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#8c8c8c"), Offset = 1 });
            }


            else
            {
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFFF0000"), Offset = 0 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFFC0000"), Offset = 0.21 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFF20000"), Offset = 0.38 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFE10000"), Offset = 0.53 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFC90000"), Offset = 0.67 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FFAA0000"), Offset = 0.81 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF850000"), Offset = 0.94 });
                gradientStopCollection.Add(new GradientStop { Color = (Color)ColorConverter.ConvertFromString("#FF730000"), Offset = 1 });
            }
            return gradientStopCollection;
        }
    }
}

