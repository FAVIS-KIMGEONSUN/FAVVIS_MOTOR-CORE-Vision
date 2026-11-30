using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Forms.Integration;
using Cognex.VisionPro;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;

namespace FAVIS
{
    public partial class MainWindow : System.Windows.Window
    {
        private DispatcherTimer _timer;
        private DispatcherTimer _ioTimer;
        private DispatcherTimer _clockTimer;
        private DispatcherTimer _usageTimer;
        private DispatcherTimer _saveQueueStatusTimer;
        private readonly Stopwatch _tackTimer = new Stopwatch();
        private ObservableCollection<string> _logItems;
        private ObservableCollection<SequenceStatusItem> _seqStatusItems;
        private Mat _displayImage;
        private readonly IGrabber _grabber;
        private readonly ILightController _lightController;   //2026-11-30 변경: 시뮬레이션 조명도 받도록 인터페이스로 (원래 MvsLightController)
        private readonly InspectionService _inspectionService;
        private InspectionConfig _inspectionConfiguration;
        private readonly List<FrameworkElement> _displayControls = new List<FrameworkElement>();
        private readonly SystemUsageMonitor _systemUsageMonitor = new SystemUsageMonitor();
        private readonly PlcController _plc;
        private readonly TickManager _tickManager;
        private CancellationTokenSource _inspectionCancellation;
        private Task _inspectionTask;
        private int _currentModelNo;
        private ulong _lastInspectionSequenceNo;
        private int _lastTriggeredStep;

        //2026-11-25 추가: 종합 판정용 스텝별 결과 (스텝 번호 → 합격 여부). 스텝 1이 시작되면 비우고, 다시 검사하는 스텝 이후 결과는 지운다.
        private readonly Dictionary<int, bool> _stepResults = new Dictionary<int, bool>();
        private string _currentInspectionFolderName;
        private string _currentInspectionSerialNo;
        private DateTime _currentInspectionFolderDate;
        private int _maxLogCount = int.MaxValue;
        private bool _isLogCountUpdatePending;
        private bool _isWaitingForLogItemContainer;
        private int _reportedSaveFailureCount;

        //2026-11-28 추가: AUTO 대기 알림 - AUTO 상태에서 트리거를 기다리는 시간이 길어지면 검사를 막지 않는 알림 창을 띄운다
        //  (작업자가 프로그램이 멈춘 건지 기다리는 건지 알 수 있게). 다음 트리거가 오거나 AUTO가 끝나면 창은 저절로 닫힌다.
        private bool _isWaitingForTrigger;
        private DateTime _waitingSince;
        private System.Windows.Window _autoIdleWindow;

        //2026-11-30 추가: 지금 검사 중인 트리거 정보 (오류로 AUTO가 멈출 때 어느 제품/스텝인지 알리기 위해)
        private PlcInputData _currentCycleInput;

        private static readonly string InitialImagePath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logo.png");

        public MainWindow()
        {
            InitializeComponent();
            App app = Application.Current as App;
            app?.ReportStartupProgress(30, "검사 설정을 불러오는 중입니다.");
            _inspectionConfiguration = LoadInspectionConfiguration();
            //2026-11-30 추가: 시뮬레이션 결과는 실제 저장 폴더와 섞이지 않게 실행 폴더\SimulationOutput 에 저장 (설정 파일은 바꾸지 않음)
            if (App.IsSimulation)
            {
                _inspectionConfiguration.ImageSavePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SimulationOutput");
            }
            _lastInspectionSequenceNo = InspectionSequenceStore.LoadLastSequenceNo();
            bool usePlc = App.IsDevelopmentComponentEnabled(DevelopmentMode.PLC);
            _plc = usePlc ? (PlcController)new LsPLC() : new TestPLC();
            TestButton.Visibility = Visibility.Visible;

            if (usePlc)
            {
                app?.ReportStartupProgress(35, "PLC를 초기화하는 중입니다.");
                _plc.Start(_inspectionConfiguration.Plc);
            }
            PLCStatusText.Text = _plc.Connected ? "CONNECTED" : "DISCONNECTED";
            PcNameTitleText.Text = $"[{_inspectionConfiguration.PcName}]";
            //2026-11-30 추가: 시뮬레이션 모드는 저장 이미지 폴더를 카메라로, 조명은 가짜로 쓴다
            if (App.IsSimulation)
            {
                PcNameTitleText.Text += "   ■ SIMULATION";
                PcNameTitleText.Foreground = Brushes.OrangeRed;
                _grabber = new FileGrabber(App.SimulationImagePath);
                _lightController = new SimulationLightController();
            }
            else
            {
                _grabber = App.IsDevelopmentComponentEnabled(DevelopmentMode.Camera)
                    ? GrabberFactory.Create(_inspectionConfiguration.Grabbers, null)
                    : null;
                _lightController = App.IsDevelopmentComponentEnabled(DevelopmentMode.Light)
                    ? new MvsLightController(boardIndex: 0, channelIndex: 0)
                    : null;
            }
            
            // TickManager 초기화
            _tickManager = new TickManager(50); // 50ms 주기
            if (usePlc && _plc is ITickable tickablePlc)
            {
                _tickManager.Register(tickablePlc);
            }

            //2026-11-23 추가: PLC 끊김/재연결을 로그에 남긴다
            if (_plc is LsPLC lsPlc)
            {
                lsPlc.ConnectionChanged += (connected, message) =>
                    Dispatcher.BeginInvoke(new Action(() =>
                        AddLog($"[{DateTime.Now:HH:mm:ss.fff}] {message}")));
            }
            
            app?.ReportStartupProgress(50, "화면을 구성하는 중입니다.");
            InitializeUI();
            LoadLastModel();
            app?.InitializeInspectionManagers(
                CaptureStartupImages,
                _inspectionConfiguration,
                _currentModelNo,
                ModelNameText.Text);
            _inspectionService = new InspectionService(
                _grabber,
                _lightController,
                _inspectionConfiguration,
                App.IsDevelopmentComponentEnabled(DevelopmentMode.Camera));
            InitializeImageSaveQueueStatus();
            BuildCameraStatusPanel();
            try
            {
                BuildDisplayGrid();
            }
            catch (InvalidOperationException exception)
            {
                AddLog("Display 구성 오류: " + exception.Message);
                MessageBox.Show(
                    this,
                    "Display를 구성하지 못했습니다. Setup에서 시퀀스 Display 설정을 수정하세요.\n\n" +
                    exception.Message,
                    "Display 설정 오류",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            app?.ReportStartupProgress(75, "기본 이미지를 불러오는 중입니다.");
            //LoadInitialImage();
            InitializeTimer();
            InitializeUsageTimer();
            InitializeTitleInformation();
            app?.ReportStartupProgress(100, "준비 완료");
        }

        private ImageCollection CaptureStartupImages(SequenceConfig sequence)
        {
            TimeSpan timeout = TimeSpan.FromMinutes(5);
            TimeSpan retryInterval = TimeSpan.FromSeconds(2);
            var timer = Stopwatch.StartNew();
            int attempt = 0;
            while (true)
            {
                attempt++;
                try
                {
                    _grabber.Configure(sequence.CameraIndex, sequence.Index);
                    ImageCollection images = _grabber.Grab();
                    if (images == null || images.Count == 0)
                    {
                        images?.Dispose();
                        throw new InvalidOperationException("초기화 촬영 결과가 비어 있습니다.");
                    }

                    if (attempt > 1)
                    {
                        AddLog($"카메라 {sequence.CameraIndex} 초기화 촬영에 성공했습니다 ({attempt}회 시도).");
                    }

                    return images;
                }
                //2026-11-30 변경: 원래 InvalidOperationException만 재시도 → 프레임 시간 초과(TimeoutException) 등은 바로 시작 실패였음
                catch (Exception exception) when (!(exception is OperationCanceledException))
                {
                    TimeSpan remaining = timeout - timer.Elapsed;
                    string message =
                        $"카메라 {sequence.CameraIndex} 초기화 촬영 실패 ({attempt}회): {exception.Message}";
                    AddLog(message);
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new InvalidOperationException(
                            $"카메라 {sequence.CameraIndex} 초기화 촬영의 5분 재시도 시간이 초과되었습니다.",
                            exception);
                    }

                    (Application.Current as App)?.ReportStartupProgress(
                        50,
                        $"카메라 {sequence.CameraIndex} 연결 재시도 중입니다. " +
                        $"남은 시간: {Math.Ceiling(remaining.TotalSeconds)}초\n{exception.Message}");
                    Thread.Sleep(remaining < retryInterval ? remaining : retryInterval);
                    if (timer.Elapsed >= timeout)
                    {
                        throw new InvalidOperationException(
                            $"카메라 {sequence.CameraIndex} 초기화 촬영의 5분 재시도 시간이 초과되었습니다.",
                            exception);
                    }
                }
            }
        }

        private InspectionConfig LoadInspectionConfiguration()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "inspection.json");
            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    InspectionConfig configuration =
                        InspectionConfigManager.Deserialize(json);
                    ValidateInspectionConfiguration(configuration);
                    return configuration;
                }
                catch (Exception)
                {
                }
            }

            return CreateDefaultConfiguration();
        }

        private static void ValidateInspectionConfiguration(InspectionConfig configuration)
        {
            if (configuration == null ||
                configuration.Sequences == null ||
                configuration.Sequences.Count == 0)
            {
                throw new InvalidOperationException("시퀀스 설정이 비어 있습니다.");
            }

            if (string.IsNullOrWhiteSpace(configuration.ImageSavePath))
            {
                configuration.ImageSavePath = "CapturedImages";
            }

            configuration.Sequences = configuration.Sequences.FindAll(sequence =>
                sequence != null &&
                sequence.Enabled &&
                !string.IsNullOrWhiteSpace(sequence.Name) &&
                sequence.DisplayIndex > 0);

            if (configuration.Grabbers == null || configuration.Grabbers.Count == 0)
            {
                configuration.Grabbers = new List<GrabberConfig>
                {
                    new GrabberConfig
                    {
                        Id = 1,
                        Name = "Grabber 1",
                        IpAddress = "127.0.0.1",
                        Port = 5000,
                        SensorIndex = 0,
                        PatternIndex = 0
                    }
                };
            }

            if (configuration.Plc == null)
            {
                configuration.Plc = new PlcConfig
                {
                    PlcType = "LS",
                    IpAddress = "192.168.1.2",
                    Port = 2004,
                    StationNumber = 0,
                    ScanTime = 100,
                    PlcAddress = "D100",
                    PcAddress = "D200",
                    RejectAddress = "D201",
                    ModelNoAddress = "D300",
                    StepNoAddress = "D301",
                    SerialNoAddress = "D302"
                };
            }
            else
            {
                configuration.Plc.PlcType = "LS";
                configuration.Plc.IpAddress = string.IsNullOrWhiteSpace(configuration.Plc.IpAddress)
                    ? "192.168.1.2"
                    : configuration.Plc.IpAddress;
                configuration.Plc.RejectAddress = string.IsNullOrWhiteSpace(configuration.Plc.RejectAddress)
                    ? "D201"
                    : configuration.Plc.RejectAddress;
                if (configuration.Plc.Port < 1)
                {
                    configuration.Plc.Port = 2004;
                }
            }

            if (configuration.Sequences.Count == 0)
            {
                throw new InvalidOperationException("활성화된 시퀀스가 없습니다.");
            }

            int highestDisplayIndex = 0;
            foreach (SequenceConfig sequence in configuration.Sequences)
            {
                highestDisplayIndex = Math.Max(highestDisplayIndex, sequence.DisplayIndex);
            }

            configuration.DisplayCount = Math.Max(configuration.DisplayCount, highestDisplayIndex);
        }

        private static InspectionConfig CreateDefaultConfiguration()
        {
            var sequences = new List<SequenceConfig>
            {
                new SequenceConfig { Index = 1, Name = "Stator Varnish Detect", Path = "", CameraIndex = 1, DisplayIndex = 1, Enabled = true },
                new SequenceConfig { Index = 2, Name = "Rotor Winding Check", Path = "", CameraIndex = 1, DisplayIndex = 2, Enabled = true },
                new SequenceConfig { Index = 3, Name = "Oil Hole Inspect", Path = "", CameraIndex = 1, DisplayIndex = 3, Enabled = true },
                new SequenceConfig { Index = 4, Name = "Particle Count", Path = "", CameraIndex = 1, DisplayIndex = 4, Enabled = true },
                new SequenceConfig { Index = 5, Name = "Varnish Level", Path = "", CameraIndex = 1, DisplayIndex = 5, Enabled = true },
                new SequenceConfig { Index = 6, Name = "Motor Load Test", Path = "", CameraIndex = 1, DisplayIndex = 6, Enabled = true },
                new SequenceConfig { Index = 7, Name = "Insulation Test", Path = "", CameraIndex = 1, DisplayIndex = 7, Enabled = true }
            };

            return new InspectionConfig
            {
                PcName = Environment.MachineName,
                ImageSavePath = "CapturedImages",
                DisplayCount = sequences.Count,
                Plc = new PlcConfig
                {
                    PlcType = "LS",
                    IpAddress = "192.168.1.2",
                    Port = 2004,
                    StationNumber = 0,
                    ScanTime = 100,
                    PlcAddress = "D100",
                    PcAddress = "D200",
                    RejectAddress = "D201",
                    ModelNoAddress = "D300",
                    StepNoAddress = "D301",
                    SerialNoAddress = "D302"
                },
                Grabbers = new List<GrabberConfig>
                {
                    new GrabberConfig
                    {
                        Id = 1,
                        Name = "Grabber 1",
                        IpAddress = "127.0.0.1",
                        Port = 5000,
                        SensorIndex = 0,
                        PatternIndex = 0
                    }
                },
                Sequences = sequences
            };
        }

        private void BuildDisplayGrid()
        {
            var displayGroups = _inspectionConfiguration.Sequences
                .Where(sequence => sequence.Enabled)
                .GroupBy(sequence => sequence.DisplayIndex);
            foreach (var displayGroup in displayGroups)
            {
                SequenceConfig vppSequence = displayGroup.FirstOrDefault(
                    sequence => ContainsVppPath(sequence.Path));
                SequenceConfig jsonSequence = displayGroup.FirstOrDefault(
                    sequence => !ContainsVppPath(sequence.Path));
                if (vppSequence != null && jsonSequence != null)
                {
                    throw new InvalidOperationException(
                        $"Display {displayGroup.Key}번을 사용하는 시퀀스 " +
                        $"'{jsonSequence.Name}'과 '{vppSequence.Name}'의 Process 경로 형식이 다릅니다. " +
                        "같은 Display에서는 JSON과 VPP를 함께 사용할 수 없습니다.");
                }
            }

            CameraGrid.Children.Clear();
            CameraGrid.RowDefinitions.Clear();
            CameraGrid.ColumnDefinitions.Clear();
            _displayControls.Clear();

            int displayCount = _inspectionConfiguration.DisplayCount;
            int columns = displayCount <= 2 ? displayCount : (int)Math.Ceiling(Math.Sqrt(displayCount));
            int rows = (int)Math.Ceiling((double)displayCount / columns);

            for (int row = 0; row < rows; row++)
            {
                CameraGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            }

            for (int column = 0; column < columns; column++)
            {
                CameraGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }

            for (int index = 0; index < displayCount; index++)
            {
                var panel = new DockPanel
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x00, 0x00, 0xFF)),
                    LastChildFill = true
                };

                var label = new TextBlock
                {
                    Text = $"Display {index + 1}",
                    IsHitTestVisible = false,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xFF, 0x00)),
                    Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x0D, 0x0D)),
                    Padding = new Thickness(3, 2, 3, 2),
                    FontWeight = FontWeights.Bold
                };

                DockPanel.SetDock(label, Dock.Top);
                panel.Children.Add(label);

                int displayIndex = index + 1;
                bool useVppDisplay = _inspectionConfiguration.Sequences.Any(
                    sequence => sequence.Enabled &&
                                sequence.DisplayIndex == displayIndex &&
                                ContainsVppPath(sequence.Path));
                FrameworkElement display;
                if (useVppDisplay)
                {
                    var recordDisplay = new CogRecordDisplay();
                    var host = new WindowsFormsHost
                    {
                        Child = recordDisplay
                    };
                    host.Loaded += (sender, args) =>
                    {
                        recordDisplay.CreateControl();
                        recordDisplay.HorizontalScrollBar = false;
                        recordDisplay.VerticalScrollBar = false;
                    };
                    display = host;
                }
                else
                {
                    //2026-11-25 변경: 메인 창 디스플레이는 썸네일 줄 없이 이미지만 크게 표시
                    display = new ZoomPanDisplay { Opacity = 0.8, ShowThumbnails = false };
                }

                panel.Children.Add(display);

                var border = new Border
                {
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
                    Margin = new Thickness(2),
                    Child = panel
                };

                Grid.SetRow(border, index / columns);
                Grid.SetColumn(border, index % columns);
                CameraGrid.Children.Add(border);
                _displayControls.Add(display);
            }
        }

        private static bool ContainsVppPath(string processPath)
        {
            return !string.IsNullOrWhiteSpace(processPath) &&
                   processPath.IndexOf(".vpp", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void BuildCameraStatusPanel()
        {
            CameraStatusPanel.Children.Clear();

            foreach (GrabberConfig camera in _inspectionConfiguration.Grabbers)
            {
                var cameraName = new TextBlock
                {
                    Text = camera.Name,
                    FontSize = 10,
                    Foreground = Brushes.Black,
                    FontWeight = FontWeights.Bold,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                var status = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x00, 0xAA, 0x00)),
                    Padding = new Thickness(8, 6, 8, 6),
                    CornerRadius = new CornerRadius(2),
                    MinWidth = 40,
                    ToolTip = $"{camera.IpAddress}:{camera.Port}",
                    Child = cameraName
                };

                CameraStatusPanel.Children.Add(status);
            }
        }

        private void LoadInitialImage()
        {
            if (!System.IO.File.Exists(InitialImagePath))
            {
                AddLog($"[{DateTime.Now:HH:mm:ss}] Image not found: {InitialImagePath}");
                return;
            }

            try
            {
                _displayImage = Cv2.ImRead(InitialImagePath, ImreadModes.Color);
                if (_displayImage.Empty())
                {
                    _displayImage.Dispose();
                    _displayImage = null;
                    AddLog($"[{DateTime.Now:HH:mm:ss}] Failed to load image: {InitialImagePath}");
                    return;
                }

                using (var images = new ImageCollection())
                {
                    images.Add(1, _displayImage);
                    SetAllCameraImages(images);
                }
                AddLog($"[{DateTime.Now:HH:mm:ss}] Image loaded: {InitialImagePath}");
            }
            catch (Exception ex)
            {
                _displayImage?.Dispose();
                _displayImage = null;
                AddLog($"[{DateTime.Now:HH:mm:ss}] Image load error: {ex.Message}");
            }
        }

        private void InitializeUI()
        {
            // Initialize log items
            _logItems = new ObservableCollection<string>
            {
                "[15:30:22] Start Inspection Run Seq",
                "[15:30:23] Start Inspection Run Seq",
                "[15:30:24] Stator Varnish Detect OK",
                "[15:30:25] Start Inspection Run Seq",
                "[15:30:26] Rotor Winding Check OK",
                "[15:30:27] Oil Hole Inspection OK",
                "[15:30:28] Particle Count Check OK",
                "[15:30:29] Varnish Level Check OK",
                "[15:30:30] Motor Load Test OK",
                "[15:30:31] Insulation Test OK",
                "[15:30:32] Final Test Complete OK"
            };

            LogListBox.ItemsSource = _logItems;
            LogListBox.Loaded += LogListBox_Loaded;
            LogListBox.SizeChanged += LogListBox_SizeChanged;
            LogListBox.ItemContainerGenerator.StatusChanged += LogListBox_ItemContainerGeneratorStatusChanged;

            // Initialize sequence status items
            _seqStatusItems = new ObservableCollection<SequenceStatusItem>();
            foreach (SequenceConfig sequence in _inspectionConfiguration.Sequences)
            {
                _seqStatusItems.Add(new SequenceStatusItem(sequence.Name));
            }

            SeqStatusListBox.ItemsSource = _seqStatusItems;

            // Sample data
            ModelCodeText.Text = "1";
            ModelNameText.Text = "JG";
            CurrentSeqText.Text = "5746";
            TackTimeText.Text = "00:00.00";
            PLCStatusText.Text = "CONNECTED";
            //2026-11-25 변경: 종합 판정 라벨은 검사 전에는 비워 둔다 (이전에는 샘플 값 OK가 어둡게 남아 있었음)
            ResultText.Text = string.Empty;
            ResultText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 0, 0));
            SetCurrentStatus("STOP", Brushes.Orange);
        }

        private void LoadLastModel()
        {
            List<ModelConfig> models = ModelConfigManager.LoadModels();
            int lastModelNo = ModelConfigManager.LoadLastModelNo();
            ModelConfig model = models.FirstOrDefault(item => item.ModelNo == lastModelNo)
                ?? models.FirstOrDefault();

            if (model == null)
            {
                ModelCodeText.Text = "-";
                ModelNameText.Text = "No Model";
                _currentModelNo = 0;
                return;
            }

            _currentModelNo = model.ModelNo;
            ModelCodeText.Text = model.ModelNo.ToString();
            ModelNameText.Text = model.ModelName;
            ModelConfigManager.SaveLastModelNo(model.ModelNo);
        }

        private void InitializeTimer()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render);
            _timer.Interval = TimeSpan.FromMilliseconds(100);
            _timer.Tick += Timer_Tick;

            _ioTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _ioTimer.Tick += IoTimer_Tick;
            _ioTimer.Start();
            UpdatePlcIoStatus();

            // TickManager 시작
            _tickManager.Start();
        }

        private void InitializeImageSaveQueueStatus()
        {
            _saveQueueStatusTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _saveQueueStatusTimer.Tick += SaveQueueStatusTimer_Tick;
            _saveQueueStatusTimer.Start();
            UpdateImageSaveQueueStatus();
        }

        private void SaveQueueStatusTimer_Tick(object sender, EventArgs e)
        {
            UpdateImageSaveQueueStatus();
        }

        private void UpdateImageSaveQueueStatus()
        {
            int pendingCount = _inspectionService.PendingSaveCount;
            int failureCount = _inspectionService.SaveFailureCount;
            bool isSaving = _inspectionService.IsSavingImages;

            ImageSaveQueueStatusText.Text =
                $"대기 {pendingCount}/{ImageSaveQueue.Capacity} | " +
                $"{(isSaving ? "저장 중" : "유휴")} | 오류 {failureCount}";
            ImageSaveQueueStatusText.Foreground = failureCount > 0
                ? Brushes.Red
                : pendingCount > 0 || isSaving
                    ? Brushes.Gold
                    : Brushes.LightGreen;
            ImageSaveQueueStatusText.ToolTip = failureCount > 0
                ? _inspectionService.LastSaveError
                : "이미지 저장 오류가 없습니다.";

            if (failureCount > _reportedSaveFailureCount)
            {
                _reportedSaveFailureCount = failureCount;
                AddLog("이미지 저장 실패: " + _inspectionService.LastSaveError);
            }
        }

        private void IoTimer_Tick(object sender, EventArgs e)
        {
            UpdatePlcIoStatus();
        }

        private void UpdatePlcIoStatus()
        {
            if (_plc == null)
            {
                return;
            }

            SetIoIndicator(PlcAliveIndicator, _plc.PlcAlive);
            SetIoIndicator(PlcResetIndicator, _plc.Reset);
            SetIoIndicator(PlcTriggerIndicator, _plc.Trigger);
            SetIoIndicator(PcAliveIndicator, _plc.PcAlive);
            SetIoIndicator(PcReadyIndicator, _plc.Ready);
            SetIoIndicator(PcBusyIndicator, _plc.Busy);
            SetIoIndicator(PcGrabIndicator, _plc.Grab);
            SetIoIndicator(PcOkIndicator, _plc.Ok);
            SetIoIndicator(PcNgIndicator, _plc.Ng);
            SetIoIndicator(PcCompleteIndicator, _plc.Complete);
            UpdatePlcConnectionStatus(); //2026-11-23 추가: PLC 연결 상태 실시간 표시
        }

        //2026-11-23 추가: PLC 상태 글자/색을 실제 연결 상태로 갱신 (원래는 항상 CONNECTED로 고정 표시)
        /// <summary>
        /// 원래는 시작할 때만 표시해서 통신이 끊겨도 CONNECTED로 남아 있었다. 실제 연결 상태로 갱신한다.
        /// </summary>
        private void UpdatePlcConnectionStatus()
        {
            bool connected = _plc.Connected;
            string text = connected ? "CONNECTED" : "DISCONNECTED";
            if (PLCStatusText.Text != text)
            {
                PLCStatusText.Text = text;
            }

            if (PLCStatusText.Parent is System.Windows.Controls.Border border)
            {
                border.Background = connected ? Brushes.LimeGreen : Brushes.Red;
            }
        }

        private static void SetIoIndicator(System.Windows.Controls.Border indicator, bool enabled)
        {
            indicator.Background = enabled
                ? new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0, 170, 0))
                : new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(136, 136, 136));
        }

        private void InitializeUsageTimer()
        {
            _usageTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _usageTimer.Tick += UsageTimer_Tick;
            _usageTimer.Start();
            UpdateSystemUsage();
        }

        private void UsageTimer_Tick(object sender, EventArgs e)
        {
            UpdateSystemUsage();
        }

        private void UpdateSystemUsage()
        {
            SystemUsageSnapshot usage = _systemUsageMonitor.Read();

            CpuUsageProgressBar.Value = usage.CpuUsage;
            CpuUsageText.Text = $"{usage.CpuUsage:F1}%";
            GpuUsageProgressBar.Value = usage.GpuUsage;
            GpuUsageText.Text = $"{usage.GpuUsage:F1}%";
            MemoryUsageProgressBar.Value = usage.MemoryUsage;
            MemoryUsageText.Text = $"{usage.MemoryUsage:F1}% ({usage.UsedMemoryGb:F1}GB)";

            DriveUsage cUsage;
            if (usage.Drives.TryGetValue("C", out cUsage))
            {
                DiskUsageProgressBar.Value = cUsage.Percentage;
                DiskUsageText.Text = $"{cUsage.Percentage:F1}% ({cUsage.UsedGb:F1}GB)";
            }

            DriveUsage dUsage;
            if (usage.Drives.TryGetValue("D", out dUsage))
            {
                DiskUsageDProgressBar.Value = dUsage.Percentage;
                DiskUsageDText.Text = $"{dUsage.Percentage:F1}% ({dUsage.UsedGb:F1}GB)";
            }
        }

        private void InitializeTitleInformation()
        {
            Version version = Assembly.GetExecutingAssembly().GetName().Version;
            ProgramVersionText.Text = $"Program Version {version}";

            UpdateDateTime();
            _clockTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _clockTimer.Tick += ClockTimer_Tick;
            _clockTimer.Start();
        }

        private void ClockTimer_Tick(object sender, EventArgs e)
        {
            UpdateDateTime();
            CheckAutoIdle();   //2026-11-28 추가: AUTO 대기 알림 (1초마다 확인)
        }

        //2026-11-28 추가: AUTO 대기 알림 확인. 트리거 대기 시간이 설정(기본 10분)을 넘으면 알림 창을 띄우고, 떠 있으면 내용을 갱신한다.
        private void CheckAutoIdle()
        {
            bool autoRunning = _inspectionTask != null && !_inspectionTask.IsCompleted;
            int minutes = AutoIdleSetting.Minutes;
            if (!autoRunning || !_isWaitingForTrigger || minutes <= 0)
            {
                CloseAutoIdleWindow();
                return;
            }

            TimeSpan waited = DateTime.Now - _waitingSince;
            if (_autoIdleWindow == null && waited.TotalMinutes < minutes)
            {
                return;
            }

            if (_autoIdleWindow == null)
            {
                ShowAutoIdleWindow();
                AddLog($"[{DateTime.Now:HH:mm:ss}] AUTO 대기 알림: {minutes}분 넘게 검사 요청(트리거)이 없습니다.");
            }
        }

        //2026-11-28 변경: 창에는 "검사 대기 중" 문구와 [확인] 버튼만 표시
        private void ShowAutoIdleWindow()
        {
            var okButton = new Button { Content = "확인", Width = 100, Height = 34, HorizontalAlignment = HorizontalAlignment.Center };
            okButton.Click += (s, e) =>
            {
                // 확인을 누르면 지금부터 다시 설정 시간만큼 기다린 뒤에 또 알린다
                _waitingSince = DateTime.Now;
                CloseAutoIdleWindow();
            };

            var panel = new StackPanel { Margin = new Thickness(30, 24, 30, 20) };
            panel.Children.Add(new TextBlock
            {
                Text = "검사 대기 중",
                FontSize = 28,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 20)
            });
            panel.Children.Add(okButton);

            _autoIdleWindow = new System.Windows.Window
            {
                Title = "검사 대기 중",
                Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22)),
                Owner = this,
                ShowInTaskbar = false,
                Topmost = true,
                ShowActivated = false   // 작업자가 쓰던 창의 포커스를 빼앗지 않음
            };
            _autoIdleWindow.Closed += (s, e) => _autoIdleWindow = null;
            _autoIdleWindow.Show();   // 모달이 아님 → 자동 검사는 계속 돈다
        }

        private void CloseAutoIdleWindow()
        {
            if (_autoIdleWindow == null)
            {
                return;
            }

            System.Windows.Window window = _autoIdleWindow;
            _autoIdleWindow = null;
            window.Close();
        }

        private void UpdateDateTime()
        {
            CurrentDateTimeText.Text = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            TimeSpan elapsed = _tackTimer.Elapsed;
            TackTimeText.Text =
                $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}.{elapsed.Milliseconds / 10:D2}";
        }

        private async void AutoButton_Click(object sender, RoutedEventArgs e)
        {
            if (!App.IsDevelopmentComponentEnabled(DevelopmentMode.PLC) && !App.IsSimulation)   //2026-11-30 변경: 시뮬레이션은 가상 PLC로 AUTO 허용
            {
                MessageBox.Show(
                    this,
                    "개발 모드에서 PLC가 비활성화되어 자동 검사를 실행할 수 없습니다.",
                    "개발 모드",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (_inspectionTask != null && !_inspectionTask.IsCompleted)
            {
                return;
            }

            _inspectionCancellation = new CancellationTokenSource();
            AddLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] Auto Inspection Started");

            //2026-11-25 변경: 시퀀스 상태 표시는 종합 판정과 함께만 초기화한다(새 제품 스텝1 / 재검사 스텝부터)
            //ResetSequenceStatus();
            SetCurrentStatus("AUTO", Brushes.Yellow);
            _plc.WriteBits(PcBits.Ready);
            _inspectionTask = RunAutoInspectionAsync(_inspectionCancellation.Token);

            //2026-11-30 추가: 오류로 멈췄을 때 알림 창/로그 파일용
            Exception autoError = null;
            PlcInputData errorInput = null;
            DateTime errorTime = DateTime.Now;
            try
            {
                await _inspectionTask;
            }
            catch (OperationCanceledException)
            {
                SetCurrentStatus("STOP", Brushes.Orange);
                AddLog($"[{DateTime.Now:HH:mm:ss}] Auto Inspection Canceled");
            }
            catch (Exception ex)
            {
                ResultText.Text = "NG";
                ResultText.Foreground = Brushes.Red;
                SetCurrentStatus("STOP", Brushes.Orange);
                AddLog($"[{DateTime.Now:HH:mm:ss}] Auto Inspection Error: {ex.Message}");
                autoError = ex;
                errorInput = _currentCycleInput;
                errorTime = DateTime.Now;
            }
            finally
            {
                _plc.WriteBits(PcBits.None);
                _inspectionCancellation.Dispose();
                _inspectionCancellation = null;
                _inspectionTask = null;
                _currentCycleInput = null;
            }

            //2026-11-30 추가: 오류로 AUTO가 멈추면 원인별 안내 창을 띄우고 Logs 폴더에 기록한다.
            //  (PLC 비트 정리가 끝난 뒤에 띄운다 → 창이 떠 있는 동안 PLC에 Busy가 남지 않음)
            if (autoError != null)
            {
                ReportAutoStopError(autoError, errorInput, errorTime);
            }
        }

        //2026-11-30 추가: AUTO 오류 정지 원인 분류
        private sealed class AutoStopReason
        {
            public string Category;
            public string Guide;
        }

        private AutoStopReason ClassifyAutoStopError(Exception error)
        {
            var messages = new StringBuilder();
            bool isFileError = false;
            for (Exception e = error; e != null; e = e.InnerException)
            {
                messages.Append(e.Message).Append(' ');
                if (e is IOException || e is UnauthorizedAccessException)
                {
                    isFileError = true;
                }

                if (e is AggregateException aggregate)
                {
                    foreach (Exception inner in aggregate.InnerExceptions)
                    {
                        messages.Append(inner.Message).Append(' ');
                        if (inner is IOException || inner is UnauthorizedAccessException)
                        {
                            isFileError = true;
                        }
                    }
                }
            }

            string text = messages.ToString();
            bool Has(string keyword) => text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;

            if (Has("ModelNo"))
            {
                return new AutoStopReason
                {
                    Category = "모델 번호 오류",
                    Guide = "PLC에서 받은 모델 번호가 없거나 프로그램에 등록되지 않았습니다.\n" +
                            "[Model] 화면에서 모델을 등록했는지, PLC 모델 번호가 맞는지 확인한 뒤 AUTO를 누르세요."
                };
            }

            if (Has("StepNo"))
            {
                return new AutoStopReason
                {
                    Category = "스텝 번호 오류",
                    Guide = "PLC에서 받은 스텝 번호에 해당하는 검사가 설정에 없습니다.\n" +
                            "PLC 스텝 번호와 검사 설정(System)을 확인한 뒤 AUTO를 누르세요."
                };
            }

            if (isFileError || Has("저장") || Has("디스크"))
            {
                string freeSpace = string.Empty;
                try
                {
                    string root = Path.GetPathRoot(ResolveImageSavePath(_inspectionConfiguration.ImageSavePath));
                    if (!string.IsNullOrEmpty(root))
                    {
                        var drive = new DriveInfo(root);
                        freeSpace = $"\n(현재 {drive.Name} 남은 공간: {drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):F1} GB)";
                    }
                }
                catch
                {
                }

                return new AutoStopReason
                {
                    Category = "파일 저장 오류",
                    Guide = "검사 영상 또는 결과 파일을 저장하지 못했습니다.\n" +
                            "저장 드라이브의 남은 공간과 폴더 상태를 확인한 뒤 AUTO를 누르세요." + freeSpace
                };
            }

            if (Has("표면 검사") || Has("내경 검사") || Has("SurfaceInspect"))
            {
                string server = Has("내경") || Has("InternalSurfaceInspect") ? "내경 검사" : "SIDE 표면 검사";
                return new AutoStopReason
                {
                    Category = server + " 서버 오류",
                    Guide = server + " 프로그램이 응답하지 않거나 오류를 돌려주었습니다.\n" +
                            "검사 서버는 자동으로 다시 시작됩니다. 30초~1분 정도 기다린 뒤 AUTO를 누르세요.\n" +
                            "계속 반복되면 프로그램을 다시 실행하세요."
                };
            }

            if (Has("Deediim") || Has("Hikvision") || Has("Grab") || Has("촬영") || Has("카메라"))
            {
                return new AutoStopReason
                {
                    Category = "카메라 촬영 오류",
                    Guide = "카메라에서 영상을 받지 못했습니다.\n" +
                            "카메라 전원/케이블과 SurfFinder 프로그램 상태를 확인한 뒤 AUTO를 누르세요."
                };
            }

            if (Has("조명"))
            {
                return new AutoStopReason
                {
                    Category = "조명 제어 오류",
                    Guide = "외부 조명을 켜거나 끄지 못했습니다.\n조명 컨트롤러 전원/케이블을 확인한 뒤 AUTO를 누르세요."
                };
            }

            return new AutoStopReason
            {
                Category = "검사 오류",
                Guide = "예상하지 못한 오류로 자동 검사가 정지되었습니다.\n아래 오류 내용을 확인한 뒤 AUTO를 누르세요."
            };
        }

        private void ReportAutoStopError(Exception error, PlcInputData input, DateTime errorTime)
        {
            AutoStopReason reason = ClassifyAutoStopError(error);
            string stepText = input != null ? input.StepNo.ToString() : "-";
            string serialText = input != null && !string.IsNullOrWhiteSpace(input.SerialNo) ? input.SerialNo.Trim() : "-";
            string modelText = input != null ? input.ModelNo.ToString() : "-";
            string detail = error.GetBaseException().Message;

            string logPath = WriteAutoStopLog(error, reason, input, errorTime);
            AddLog($"[{errorTime:HH:mm:ss}] AUTO 정지 - {reason.Category}: {detail}");

            var panel = new StackPanel { Margin = new Thickness(30, 24, 30, 20), MaxWidth = 640 };
            panel.Children.Add(new TextBlock
            {
                Text = "자동 검사가 정지되었습니다",
                FontSize = 26,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Red,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 14)
            });
            panel.Children.Add(new TextBlock
            {
                Text = reason.Category,
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold,
                Margin = new Thickness(0, 0, 0, 10)
            });
            panel.Children.Add(new TextBlock
            {
                Text = reason.Guide,
                FontSize = 15,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14)
            });
            panel.Children.Add(new TextBlock
            {
                Text = $"발생 시각: {errorTime:yyyy-MM-dd HH:mm:ss}\n" +
                       $"Step: {stepText}    Serial: {serialText}    Model: {modelText}\n" +
                       $"오류 내용: {detail}" +
                       (logPath != null ? $"\n기록: {logPath}" : string.Empty),
                FontSize = 12,
                Foreground = Brushes.LightGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 18)
            });

            var window = new System.Windows.Window
            {
                Title = "자동 검사 정지 - " + reason.Category,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x22)),
                Owner = this,
                ShowInTaskbar = false,
                Topmost = true
            };

            var okButton = new Button { Content = "확인", Width = 100, Height = 34, HorizontalAlignment = HorizontalAlignment.Center, IsDefault = true };
            okButton.Click += (s, e) => window.Close();
            panel.Children.Add(okButton);
            window.Content = panel;
            window.ShowDialog();   // AUTO는 이미 멈춘 상태 → 작업자가 확인할 때까지 띄워 둔다
        }

        //2026-11-30 추가: Logs\AutoStop_yyyyMMdd.log 에 정지 원인과 예외 전체 내용을 남긴다. 실패해도 무시.
        private static string WriteAutoStopLog(Exception error, AutoStopReason reason, PlcInputData input, DateTime errorTime)
        {
            try
            {
                string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"AutoStop_{errorTime:yyyyMMdd}.log");
                var text = new StringBuilder();
                text.AppendLine("==================================================");
                text.AppendLine($"시각: {errorTime:yyyy-MM-dd HH:mm:ss.fff}");
                text.AppendLine($"분류: {reason.Category}");
                text.AppendLine($"Model: {input?.ModelNo.ToString() ?? "-"}, Step: {input?.StepNo.ToString() ?? "-"}, Serial: {input?.SerialNo ?? "-"}");
                text.AppendLine(error.ToString());
                File.AppendAllText(path, text.ToString(), Encoding.UTF8);
                return path;
            }
            catch (Exception exception)
            {
                Debug.WriteLine("AUTO 정지 로그 기록 실패: " + exception.Message);
                return null;
            }
        }

        private void StopButton_Click(object sender, RoutedEventArgs e)
        {
            _plc.ClearBits(PcBits.Ready);

            if (_inspectionTask == null || _inspectionTask.IsCompleted)
            {
                return;
            }

            _inspectionCancellation?.Cancel();
            _plc.WriteBits(PcBits.None);
            _tackTimer.Stop();
            Timer_Tick(null, EventArgs.Empty);
            _timer.Stop();
            SetCurrentStatus("STOP", Brushes.Orange);
            AddLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] Inspection Stopped");
        }

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown();
        }

        private void SetupButton_Click(object sender, RoutedEventArgs e)
        {
            if (_inspectionTask != null && !_inspectionTask.IsCompleted)
            {
                MessageBox.Show(
                    this,
                    "자동 검사가 진행 중일 때는 Setup을 열 수 없습니다. 검사를 중지한 후 다시 시도하세요.",
                    "Setup",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var setupWindow = new SetupWindow(
                _inspectionConfiguration,
                _grabber,
                _lightController,
                _currentModelNo,
                ModelNameText.Text)
            {
                Owner = this
            };
            setupWindow.ShowDialog();
        }

        //2026-11-30 추가: AUTO 중에는 Setup과 같은 문구로 막는다 (System/Model)
        private bool BlockIfAutoRunning(string windowName)
        {
            if (_inspectionTask != null && !_inspectionTask.IsCompleted)
            {
                MessageBox.Show(
                    this,
                    $"자동 검사가 진행 중일 때는 {windowName}을 열 수 없습니다. 검사를 중지한 후 다시 시도하세요.",
                    windowName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return true;
            }

            return false;
        }

        private void SystemButton_Click(object sender, RoutedEventArgs e)
        {
            if (BlockIfAutoRunning("System"))   //2026-11-30 추가: 검사 중 설정 저장 → 재시작 방지
            {
                return;
            }

            var passwordWindow = new PasswordWindow
            {
                Owner = this
            };

            if (passwordWindow.ShowDialog() != true)
            {
                return;
            }

            string configPath = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "Config",
                "inspection.json");
            var editorWindow = new InspectionConfigEditorWindow(configPath)
            {
                Owner = this
            };

            if (editorWindow.ShowDialog() != true || !editorWindow.ConfigurationChanged)
            {
                return;
            }

            MessageBox.Show(
                this,
                "설정이 변경되었습니다. 확인을 누르면 프로그램이 재시작됩니다.",
                "System",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            RestartApplication();
        }

        private void TestButton_Click(object sender, RoutedEventArgs e)
        {
            var testWindow = new TestWindow(
                _plc,
                _inspectionConfiguration.Sequences.Count,
                _inspectionConfiguration.Grabbers,
                _lightController)
            {
                Owner = this,
                //2026-11-30 추가: AUTO 중에는 모드 전환(재시작) 금지
                IsAutoRunning = () => _inspectionTask != null && !_inspectionTask.IsCompleted
            };
            testWindow.Show();
        }

        private void ModelButton_Click(object sender, RoutedEventArgs e)
        {
            if (BlockIfAutoRunning("Model"))   //2026-11-30 추가: 검사 중 모델 변경 방지
            {
                return;
            }

            var modelWindow = new ModelManagementWindow
            {
                Owner = this
            };

            if (modelWindow.ShowDialog() == true && modelWindow.SelectedModel != null)
            {
                _currentModelNo = modelWindow.SelectedModel.ModelNo;
                ModelCodeText.Text = modelWindow.SelectedModel.ModelNo.ToString();
                ModelNameText.Text = modelWindow.SelectedModel.ModelName;
            }
        }

        private static void RestartApplication()
        {
            //2026-11-30 변경: 현재 프로그램 정리가 끝난 뒤 새로 실행 (원래는 먼저 새 프로그램을 띄운 뒤 종료 →
            //  새 프로그램이 띄운 검사 서버를 이전 프로그램이 종료하면서 꺼 버릴 수 있었음)
            App.RestartWith(App.RestartArguments);
        }

        private void ReserveButton1_Click(object sender, RoutedEventArgs e)
        {
            AddLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] Reserve Button 1 Clicked");
        }

        private void ReserveButton2_Click(object sender, RoutedEventArgs e)
        {
            AddLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] Reserve Button 2 Clicked");
        }

        private void AddLog(string message)
        {
            _logItems.Insert(0, message);

            while (_logItems.Count > _maxLogCount)
                _logItems.RemoveAt(_logItems.Count - 1);

            if (LogListBox.Items.Count > 0)
                LogListBox.ScrollIntoView(LogListBox.Items[0]);
        }

        private void LogListBox_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateMaxLogCountAfterLayout();
        }

        private void LogListBox_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateMaxLogCountAfterLayout();
        }

        private void UpdateMaxLogCountAfterLayout()
        {
            if (_isLogCountUpdatePending)
                return;

            _isLogCountUpdatePending = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _isLogCountUpdatePending = false;
                    UpdateMaxLogCount();
                }),
                DispatcherPriority.ContextIdle);
        }

        private void LogListBox_ItemContainerGeneratorStatusChanged(object sender, EventArgs e)
        {
            if (_isWaitingForLogItemContainer &&
                LogListBox.ItemContainerGenerator.Status ==
                    System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
            {
                _isWaitingForLogItemContainer = false;
                UpdateMaxLogCountAfterLayout();
            }
        }

        /// <summary>
        /// ListBox 높이와 아이템 높이를 계산해서
        /// 리스트 박스에 표시할수 있는 최대 로그 개수를 계산
        /// </summary>
        private void UpdateMaxLogCount()
        {
            LogListBox.ApplyTemplate();

            ListBoxItem itemContainer =
                LogListBox.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;

            if (itemContainer == null)
                _isWaitingForLogItemContainer = true;

            LogListBox.UpdateLayout();
            itemContainer =
                LogListBox.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;

            if (LogListBox.ActualHeight <= 0)
                return;

            if (itemContainer == null || itemContainer.ActualHeight <= 0)
            {
                _isWaitingForLogItemContainer = true;
                return;
            }

            int itemSlotHeight = (int)Math.Round(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(itemContainer).Height + 0.5);
            if (itemSlotHeight <= 0)
            {
                _isWaitingForLogItemContainer = true;
                return;
            }

            _isWaitingForLogItemContainer = false;
            _maxLogCount = Math.Max(1, (int)Math.Floor(LogListBox.ActualHeight / itemSlotHeight));

            while (_logItems.Count > _maxLogCount)
                _logItems.RemoveAt(_logItems.Count - 1);
        }

        private async Task<InspectionResult> RunInspectionAsync(
            IProgress<InspectionProgress> progress,
            CancellationToken cancellationToken,
            int stepNo,
            string serialNo,
            int modelNo,
            string modelName)
        {
            return await Task.Run(
                () => _inspectionService.RunAsync(
                    progress,
                    cancellationToken,
                    stepNo,
                    serialNo,
                    modelNo,
                    modelName),
                cancellationToken).ConfigureAwait(false);
        }

        private async Task RunAutoInspectionAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                PlcInputData input = await WaitForTriggerAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                _currentCycleInput = input;   //2026-11-30 추가

                //if (input.StepNo != expectedStepNo)
                //{
                //    await HandleStepSequenceErrorAsync(
                //        expectedStepNo,
                //        input.StepNo,
                //        cancellationToken);
                //    expectedStepNo = 1;
                //    continue;
                //}

                EnsureCurrentModel(input.ModelNo);
                bool isRetake = input.StepNo <= _lastTriggeredStep;
                if (input.StepNo == 1)
                {
                    ClearInspectionView();
                }
                else
                {
                    // 중간 step 시작/재검사: 해당 step 이후의 이전 결과를 지운다.
                    ClearInspectionViewFromStep(input.StepNo, isRetake);
                }

                _lastTriggeredStep = input.StepNo;

                string inspectionFolderName = ResolveInspectionFolderName(input);
                AddLog($"[{DateTime.Now:HH:mm:ss}] Trigger - ModelNo:{input.ModelNo}, StepNo:{input.StepNo}, SerialNo:{input.SerialNo}");

                _tackTimer.Restart();
                TackTimeText.Text = "00:00.00";
                _timer.Start();

                _plc.ClearBits(PcBits.Ready);
                _plc.SetBits(PcBits.Busy);
                var progress = new Progress<InspectionProgress>(UpdateInspectionProgress);
                InspectionResult result = await RunInspectionCycleAsync(
                    progress,
                    cancellationToken,
                    input.StepNo,
                    inspectionFolderName,
                    input.ModelNo,
                    ModelNameText.Text);
                if (result == null)
                {
                    _plc.ClearBits(PcBits.Busy);
                    continue;
                }

                _tackTimer.Stop();
                Timer_Tick(null, EventArgs.Empty);
                _timer.Stop();
                //2026-11-25 변경: 라벨은 방금 끝난 스텝 하나가 아니라 전체 스텝을 합친 '종합 판정'을 표시한다.
                //  (PLC로 보내는 OK/NG/Reject 신호는 아래에서 지금처럼 스텝별로 보낸다)
                _stepResults[input.StepNo] = result.IsPassed;
                UpdateOverallResult();

                // 신호 순서: 1️⃣ RejectWord → 2️⃣ OK/NG + Complete
                int rejectMask = CalculateRejectBitMask(result);
                _plc.WriteWord(_inspectionConfiguration.Plc.RejectAddress, rejectMask);

                _plc.WriteBits(
                    PcBits.Ready |
                    (result.IsPassed ? PcBits.OK : PcBits.NG) |
                    PcBits.Complete);
                LogPlcSignal(
                    $"Step {input.StepNo} 결과 전송 -> {(result.IsPassed ? "OK" : "NG")} + Complete ON, " +
                    $"Ready ON, Busy OFF, RejectMask=0x{rejectMask:X}");

                // Complete는 CompletePulseMs 동안만 켜 둔다. 메인 루프는 기다리지 않고 바로 다음 트리거를 확인한다.
                _ = ClearCompleteAfterDelayAsync(++_completeGeneration, input.StepNo);

                if (App.IsDevelopmentComponentEnabled(DevelopmentMode.Camera) &&
                    IsLastInspectionStep(input.StepNo))
                {
                    string captureSerialNo = string.IsNullOrWhiteSpace(input.SerialNo)
                        ? inspectionFolderName
                        : input.SerialNo.Trim();
                    //2026-11-28 변경: 화면 캡처 실패(창 최소화, 화면 잠금/화면보호기 등)는 로그만 남기고 검사는 계속한다.
                    //  (원래는 예외가 자동 검사 루프 밖으로 나가 AUTO가 꺼졌음. PLC 결과 전송은 이미 끝난 뒤라 판정에는 영향 없음)
                    try
                    {
                        await Dispatcher.InvokeAsync(
                            () => SaveMainWindowImage(captureSerialNo),
                            DispatcherPriority.ContextIdle,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        AddLog($"[{DateTime.Now:HH:mm:ss}] 화면 캡처 저장 실패 (검사는 계속): {ex.Message}");
                    }
                }
                AddLog($"[{DateTime.Now:HH:mm:ss}] Auto Inspection Completed - {result.ResultText}");

                //expectedStepNo++;
                //if (expectedStepNo > _inspectionConfiguration.Sequences.Count)
                //{
                //    expectedStepNo = 1;
                //}

                await WaitForTriggerReleaseAsync(cancellationToken);
            }
        }

        private string ResolveInspectionFolderName(PlcInputData input)
        {
            string serialNo = input.SerialNo?.Trim();
            DateTime folderDate = DateTime.Today;
            if (input.StepNo != 1 &&
                !string.IsNullOrWhiteSpace(_currentInspectionFolderName) &&
                string.Equals(serialNo, _currentInspectionSerialNo, StringComparison.Ordinal) &&
                folderDate == _currentInspectionFolderDate)
            {
                return _currentInspectionFolderName;
            }

            string folderName = serialNo;
            if (string.IsNullOrWhiteSpace(folderName))
            {
                if (_lastInspectionSequenceNo == ulong.MaxValue)
                {
                    throw new InvalidOperationException("검사 시퀀스 번호가 최대값에 도달했습니다.");
                }

                _lastInspectionSequenceNo++;
                InspectionSequenceStore.SaveLastSequenceNo(_lastInspectionSequenceNo);
                folderName = _lastInspectionSequenceNo.ToString();
            }

            if (App.IsDevelopmentComponentEnabled(DevelopmentMode.Camera))
            {
                string rootPath = ResolveImageSavePath(_inspectionConfiguration.ImageSavePath);
                if (string.IsNullOrWhiteSpace(rootPath))
                {
                    throw new InvalidOperationException("촬영 이미지 저장 폴더가 설정되지 않았습니다.");
                }

                string dateDirectory = Path.Combine(
                    rootPath,
                    folderDate.ToString("yyyy"),
                    folderDate.ToString("MM"),
                    folderDate.ToString("dd"));
                string baseFolderName = SanitizePathPart(folderName);
                folderName = baseFolderName;
                int suffix = 1;
                while (Directory.Exists(Path.Combine(dateDirectory, folderName)) ||
                    File.Exists(Path.Combine(dateDirectory, folderName)))
                {
                    folderName = $"{baseFolderName}({suffix++})";
                }

                Directory.CreateDirectory(Path.Combine(dateDirectory, folderName));
            }

            _currentInspectionFolderName = folderName;
            _currentInspectionSerialNo = serialNo;
            _currentInspectionFolderDate = folderDate;
            return _currentInspectionFolderName;
        }

        private void EnsureCurrentModel(int modelNo)
        {
            if (modelNo <= 0)
            {
                throw new InvalidOperationException("PLC ModelNo가 올바르지 않습니다.");
            }

            if (modelNo == _currentModelNo)
            {
                return;
            }

            ModelConfig model = ModelConfigManager
                .LoadModels()
                .FirstOrDefault(item => item.ModelNo == modelNo);
            if (model == null)
            {
                throw new InvalidOperationException(
                    $"ModelNo {modelNo}에 해당하는 모델이 등록되어 있지 않습니다.");
            }

            ChangeModel(modelNo);
            _currentModelNo = modelNo;
            ModelCodeText.Text = model.ModelNo.ToString();
            ModelNameText.Text = model.ModelName;
            ModelConfigManager.SaveLastModelNo(modelNo);
        }

        private void ChangeModel(int modelNo)
        {
            // 모델별 검사 설정 전환 로직을 추후 이 위치에 추가합니다.
        }

        private async Task HandleStepSequenceErrorAsync(
            int expectedStepNo,
            int receivedStepNo,
            CancellationToken cancellationToken)
        {
            _plc.WriteBits(PcBits.NG | PcBits.Complete);
            ResultText.Text = "NG";
            ResultText.Foreground = Brushes.Red;
            SetCurrentStatus("STOP", Brushes.Orange);

            AddLog(
                $"[{DateTime.Now:HH:mm:ss}] Step Sequence Error - " +
                $"Expected: {expectedStepNo}, Received: {receivedStepNo}");

            await WaitForProtocolResetAsync(cancellationToken);

            _plc.Complete = false;
            _plc.Ok = false;
            _plc.Ng = false;
            //2026-11-25 변경: 시퀀스 상태 표시는 종합 판정과 함께만 초기화한다(새 제품 스텝1 / 재검사 스텝부터)
            //ResetSequenceStatus();
            SetCurrentStatus("AUTO", Brushes.Yellow);
            AddLog($"[{DateTime.Now:HH:mm:ss}] Step sequence reset. Restart from Step 1.");
        }

        private async Task WaitForProtocolResetAsync(CancellationToken cancellationToken)
        {
            while (!_plc.Reset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(50, cancellationToken);
            }

            while (_plc.Reset || _plc.Trigger)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(50, cancellationToken);
            }
        }

        private async Task<InspectionResult> RunInspectionCycleAsync(
            IProgress<InspectionProgress> progress,
            CancellationToken cancellationToken,
            int stepNo,
            string serialNo,
            int modelNo,
            string modelName)
        {
            using (var cycleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                Task<InspectionResult> inspectionTask =
                    RunInspectionAsync(
                        progress,
                        cycleCancellation.Token,
                        stepNo,
                        serialNo,
                        modelNo,
                        modelName);

                while (!inspectionTask.IsCompleted)
                {
                    if (_plc.Reset)
                    {
                        cycleCancellation.Cancel();
                        try
                        {
                            await inspectionTask;
                        }
                        catch (OperationCanceledException)
                        {
                        }

                        //ResetSequenceStatus();
                        _plc.WriteBits(PcBits.Ready);
                        _tackTimer.Stop();
                        Timer_Tick(null, EventArgs.Empty);
                        _timer.Stop();
                        AddLog($"[{DateTime.Now:HH:mm:ss}] PLC Reset");
                        return null;
                    }

                    await Task.Delay(50, cancellationToken);
                }

                return await inspectionTask;
            }
        }

        private async Task<PlcInputData> WaitForTriggerAsync(CancellationToken cancellationToken)
        {
            SetCurrentStatus("AUTO", Brushes.Yellow);
            _currentCycleInput = null;   //2026-11-30 추가: 트리거 대기 중에는 검사 중인 제품 없음
            //2026-11-28 추가: AUTO 대기 알림 - 지금부터 트리거 대기 시간을 잰다
            _waitingSince = DateTime.Now;
            _isWaitingForTrigger = true;
            try
            {
                return await WaitForTriggerCoreAsync(cancellationToken);
            }
            finally
            {
                _isWaitingForTrigger = false;
                CloseAutoIdleWindow();
            }
        }

        private async Task<PlcInputData> WaitForTriggerCoreAsync(CancellationToken cancellationToken)
        {

            _plc.SetBits(PcBits.Ready);
            _plc.ClearBits(PcBits.Busy);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_plc.Reset)
                {
                    //2026-11-25 변경: 시퀀스 상태 표시는 종합 판정과 함께만 초기화한다(새 제품 스텝1 / 재검사 스텝부터)
                    //ResetSequenceStatus();
                    _plc.WriteBits(PcBits.Ready);
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                if (_plc.Trigger)
                {
                    _plc.ReadInput();
                    // 대기 중인 Complete 끄기 타이머가 이번 step 신호를 건드리지 않도록 무효화한다.
                    _completeGeneration++;
                    // 원래 동작: Busy만 켜고 Ready/Grab/OK/NG/Complete는 모두 끈다.
                    _plc.WriteBits(PcBits.Busy);
                    LogPlcSignal("Trigger 감지 -> Busy ON (Ready/Complete/OK/NG/Grab OFF)");
                    return _plc.Input;
                }

                // 트리거 감지 지연을 줄이기 위해 짧게 확인한다(PLC 입력 갱신 주기는 TickManager 50ms).
                await Task.Delay(TriggerPollIntervalMs, cancellationToken);
            }
        }

        private async Task WaitForTriggerReleaseAsync(CancellationToken cancellationToken)
        {
            while (_plc.Trigger && !_plc.Reset)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(TriggerPollIntervalMs, cancellationToken);
            }

            LogPlcSignal("Trigger 해제");

            if (_plc.Reset)
            {
                //2026-11-25 변경: 시퀀스 상태 표시는 종합 판정과 함께만 초기화한다(새 제품 스텝1 / 재검사 스텝부터)
                //ResetSequenceStatus();
                _plc.ClearBits(PcBits.OK | PcBits.NG | PcBits.Complete);
            }
        }

        // PLC 트리거 상승/하강 확인 간격(ms)
        private const int TriggerPollIntervalMs = 10;

        // Complete 신호 유지 시간(ms). 이 시간이 지나면 Complete만 끈다(OK/NG는 다음 트리거 감지 시 정리).
        private const int CompletePulseMs = 100;

        // Complete 끄기 타이머 구분용. 새 결과 전송이나 다음 트리거 감지 시 증가한다.
        private int _completeGeneration;

        private async Task ClearCompleteAfterDelayAsync(int generation, int stepNo)
        {
            try
            {
                await Task.Delay(CompletePulseMs);

                // 그 사이 다음 트리거가 들어왔으면(이미 Complete가 꺼졌거나 다음 step 신호) 아무것도 하지 않는다.
                if (generation != _completeGeneration)
                {
                    return;
                }

                _plc.ClearBits(PcBits.Complete);
                LogPlcSignal($"Step {stepNo} Complete OFF ({CompletePulseMs}ms 경과, OK/NG 유지)");
            }
            catch (Exception ex)
            {
                AddLog($"[{DateTime.Now:HH:mm:ss.fff}] PLC Complete OFF 실패: {ex.Message}");
            }
        }

        private void LogPlcSignal(string message)
        {
            AddLog($"[{DateTime.Now:HH:mm:ss.fff}] PLC {message}");
        }

        private void UpdateInspectionProgress(InspectionProgress progress)
        {
            CurrentSeqText.Text = progress.SequenceIndex > 0
                ? $"{progress.SequenceIndex} / {progress.TotalSequenceCount}"
                : "-";
            SetCurrentStatus("RUN", Brushes.LimeGreen);

            if (progress.DisplayImage != null)
            {
                if (progress.DisplayImage is ImageCollection imageCollection)
                {
                    SetDisplayImage(progress.DisplayIndex, imageCollection);
                }
                else if (progress.DisplayImage is ICogRecord record)
                {
                    SetDisplayRecord(progress.DisplayIndex, record);
                }
                else
                {
                    throw new InvalidOperationException("ImageCollection과 ICogRecord만 지원합니다.");
                }
            }

            if (progress.Stage == InspectionStage.Capturing &&
                progress.Message == "촬영 완료")
            {
                _plc.Grab = true;
            }

            // 시퀀스가 시작(촬영 시작)되면 해당 시퀀스의 이전 결과 표시를 초기화한다.
            if (progress.SequenceIndex > 0 &&
                progress.SequenceIndex <= _seqStatusItems.Count &&
                progress.Stage == InspectionStage.Capturing &&
                progress.Message == "촬영 중입니다.")
            {
                _seqStatusItems[progress.SequenceIndex - 1].Reset();
            }

            if (progress.SequenceIndex > 0 &&
                progress.SequenceIndex <= _seqStatusItems.Count &&
                progress.Stage == InspectionStage.Completed)
            {
                _seqStatusItems[progress.SequenceIndex - 1].SetResult(
                    progress.IsPassed == true,
                    FormatElapsed(progress.Elapsed));
            }

            AddLog(
                $"[{progress.ReportedAt:HH:mm:ss}] " +
                $"{progress.SequenceIndex}/{progress.TotalSequenceCount} " +
                $"{progress.SequenceName}: {progress.Message}");
        }

        private void ClearInspectionView()
        {
            ClearAllDisplays();
            ResetSequenceStatus();
            CurrentSeqText.Text = "-";
            _stepResults.Clear();   //2026-11-25 변경: 새 제품 시작 → 종합 판정 초기화
            UpdateOverallResult();
            TackTimeText.Text = "00:00.00";
        }

        //2026-11-25 추가: 종합 판정 라벨. 모든 스텝이 끝나야 OK/NG를 표시하고, 진행 중에는 '검사 중 n/전체'를 표시한다.
        //  (중간 스텝에서 NG가 나와도 마지막 스텝이 끝난 뒤에 NG로 표시)
        private void UpdateOverallResult()
        {
            int total = _inspectionConfiguration?.Sequences == null
                ? 0
                : _inspectionConfiguration.Sequences.Select(sequence => sequence.TriggerStep).Distinct().Count();
            int done = _stepResults.Count;

            if (done == 0)
            {
                ResultText.Text = string.Empty;
                ResultText.Foreground = Brushes.Black;
                ResultText.FontSize = 40;
                ResultText.ClearValue(TextBlock.BackgroundProperty);
                return;
            }

            if (done < total)
            {
                ResultText.Text = $"검사 중 {done}/{total}";
                ResultText.FontSize = 18;
                ResultText.Foreground = Brushes.White;
                ResultText.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x44, 0x44, 0x44));
                return;
            }

            bool passed = _stepResults.Values.All(value => value);
            ResultText.Text = passed ? "OK" : "NG";
            ResultText.FontSize = 40;
            ResultText.Foreground = Brushes.Black;
            ResultText.Background = passed ? Brushes.LimeGreen : Brushes.Red;
        }

        /// <summary>
        /// TriggerStep이 stepNo 이상인 시퀀스의 Display/상태 표시를 초기화한다.
        /// 중간 step 재검사 시 이전 결과가 남지 않도록 하기 위한 용도.
        /// </summary>
        private void ClearInspectionViewFromStep(int stepNo, bool isRetake)
        {
            List<SequenceConfig> sequences = _inspectionConfiguration.Sequences
                .Where(sequence => sequence.TriggerStep >= stepNo)
                .ToList();

            foreach (int displayIndex in sequences
                .Select(sequence => sequence.DisplayIndex)
                .Distinct())
            {
                // DisplayIndex는 1부터 시작하고 ClearAllDisplays(int)는 0부터 시작한다.
                ClearAllDisplays(displayIndex - 1);
            }

            foreach (SequenceConfig sequence in sequences)
            {
                if (sequence.Index >= 1 && sequence.Index <= _seqStatusItems.Count)
                {
                    _seqStatusItems[sequence.Index - 1].Reset();
                }
            }

            //2026-11-25 변경: 종합 판정 - 다시 검사하는 스텝 이후의 결과를 지우고 다시 계산한다 (재검사가 아니어도 같은 동작)
            foreach (int clearedStep in _stepResults.Keys.Where(key => key >= stepNo).ToList())
            {
                _stepResults.Remove(clearedStep);
            }

            UpdateOverallResult();
        }

        private void ClearAllDisplays()
        {
            for (int displayIndex = 0; displayIndex < _displayControls.Count; displayIndex++)
            {
                ClearAllDisplays(displayIndex);
            }
        }

        private void ClearAllDisplays(int displayIndex)
        {
            if (displayIndex < 0 || displayIndex >= _displayControls.Count)
                return;

            FrameworkElement control = _displayControls[displayIndex];

            if(control is ZoomPanDisplay zoomPanDisplay)
            {
                zoomPanDisplay.Source = null;
            }

            if(control is WindowsFormsHost host && host.Child is CogRecordDisplay recordDisplay)
            {
                //recordDisplay.Image = null;
                recordDisplay.Record =  null;
            }
        }

        private bool IsLastInspectionStep(int stepNo)
        {
            return _inspectionConfiguration.Sequences.Select(x => x.TriggerStep).Max() <= stepNo;
        }

        private void SaveMainWindowImage(string serialNumber)
        {
            string rootPath = ResolveImageSavePath(_inspectionConfiguration.ImageSavePath);
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                throw new InvalidOperationException("촬영 이미지 저장 폴더가 설정되지 않았습니다.");
            }

            if (string.IsNullOrWhiteSpace(serialNumber))
            {
                throw new InvalidOperationException("MainWindow 저장용 제품 식별자가 없습니다.");
            }

            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                throw new InvalidOperationException("MainWindow가 표시된 상태에서만 화면을 저장할 수 있습니다.");
            }

            UpdateLayout();
            foreach (FrameworkElement displayControl in _displayControls)
            {
                if (displayControl is WindowsFormsHost host)
                {
                    host.Child?.Refresh();
                }
            }

            System.Windows.Point topLeft = PointToScreen(new System.Windows.Point(0, 0));
            System.Windows.Point bottomRight =
                PointToScreen(new System.Windows.Point(ActualWidth, ActualHeight));
            int x = (int)Math.Round(topLeft.X);
            int y = (int)Math.Round(topLeft.Y);
            int width = (int)Math.Round(bottomRight.X) - x;
            int height = (int)Math.Round(bottomRight.Y) - y;
            if (width <= 0 || height <= 0)
            {
                throw new InvalidOperationException("MainWindow 캡처 영역이 올바르지 않습니다.");
            }

            DateTime captureTime = DateTime.Now;
            string directory = Path.Combine(
                rootPath,
                captureTime.ToString("yyyy"),
                captureTime.ToString("MM"),
                captureTime.ToString("dd"));
            Directory.CreateDirectory(directory);

            string filePath = Path.Combine(
                directory,
                $"ScreenCapture_{SanitizePathPart(serialNumber)}_{captureTime:yyyyMMddHHmmss}.png");
            using (var bitmap = new System.Drawing.Bitmap(width, height))
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(
                    x, y, 0, 0,
                    new System.Drawing.Size(width, height),
                    System.Drawing.CopyPixelOperation.SourceCopy);
                bitmap.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        private static string ResolveImageSavePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            return Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
        }

        private static string SanitizePathPart(string value)
        {
            string result = value;
            foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
            {
                result = result.Replace(invalidCharacter, '_');
            }

            return result.Trim();
        }

        private void SetCurrentStatus(string status, Brush color)
        {
            CurrentStatusText.Text = status;
            CurrentStatusText.Foreground = color;
        }

        private static string FormatElapsed(TimeSpan elapsed)
        {
            return $"{elapsed.TotalSeconds:F2} sec";
        }

        private void SetAllCameraImages(ImageCollection images)
        {
            foreach (FrameworkElement displayControl in _displayControls)
            {
                ZoomPanDisplay display = displayControl as ZoomPanDisplay;
                if (display != null)
                {
                    display.Source = images;
                }
            }
        }

        private void SetDisplayImage(
            int displayIndex,
            ImageCollection images)
        {
            if (displayIndex > 0 && displayIndex <= _displayControls.Count)
            {
                ZoomPanDisplay display = _displayControls[displayIndex - 1] as ZoomPanDisplay;
                if (display != null)
                {
                    display.Source = images;
                }
            }
        }

        private void SetDisplayRecord(
            int displayIndex,
            ICogRecord record)
        {
            if (displayIndex > 0 && displayIndex <= _displayControls.Count)
            {
                WindowsFormsHost host = _displayControls[displayIndex - 1] as WindowsFormsHost;
                CogRecordDisplay recordDisplay = host.Child as CogRecordDisplay;
                if (recordDisplay != null)
                {
                    recordDisplay.Record = record;
                    recordDisplay.Fit();
                }
            }
        }

        private void ResetSequenceStatus()
        {
            for (int index = 0; index < _seqStatusItems.Count; index++)
            {
                _seqStatusItems[index].Reset();
            }
        }

        private int CalculateRejectBitMask(InspectionResult result)
        {
            int bitMask = 0;

            if (result?.SequenceResults != null)
            {
                foreach (var seqResult in result.SequenceResults)
                {
                    if (!seqResult.IsPassed)
                    {
                        // seqResult.SequenceIndex 번째 비트를 1로 설정
                        bitMask |= (1 << seqResult.SequenceIndex);
                    }
                }
            }

            return bitMask;
        }

        protected override void OnClosed(EventArgs e)
        {
            _tickManager?.Stop();
            CloseAutoIdleWindow();   //2026-11-28 추가

            if (_timer != null)
            {
                _timer.Stop();
                _timer = null;
            }

            if (_ioTimer != null)
            {
                _ioTimer.Stop();
                _ioTimer = null;
            }

            if (_clockTimer != null)
            {
                _clockTimer.Stop();
                _clockTimer = null;
            }

            if (_usageTimer != null)
            {
                _usageTimer.Stop();
                _usageTimer = null;
            }

            _saveQueueStatusTimer?.Stop();
            _inspectionCancellation?.Cancel();
            try
            {
                _inspectionService?.Dispose();
                if (_inspectionService != null &&
                    _inspectionService.SaveFailureCount > _reportedSaveFailureCount)
                {
                    MessageBox.Show(
                        $"{_inspectionService.SaveFailureCount}건의 이미지 저장이 실패했습니다.\n" +
                        _inspectionService.LastSaveError,
                        "이미지 저장 오류",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    "이미지 저장 큐 종료 중 오류가 발생했습니다.\n" + exception.Message,
                    "이미지 저장 오류",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            foreach (FrameworkElement displayControl in _displayControls)
            {
                ZoomPanDisplay display = displayControl as ZoomPanDisplay;
                if (display != null)
                {
                    display.Source = null;
                }
                else
                {
                    WindowsFormsHost host = displayControl as WindowsFormsHost;
                    host?.Child?.Dispose();
                }
            }

            _plc.Dispose();
            _grabber?.Dispose();
            (_lightController as IDisposable)?.Dispose();
            _systemUsageMonitor.Dispose();
            _tickManager?.Dispose();
            _displayImage?.Dispose();
            _displayImage = null;
            base.OnClosed(e);
        }
    }

    //2026-11-28 추가: AUTO 대기 알림 시간(분). Setup 화면에서 바꾸면 Config\auto_idle_minutes.txt 에 보관해 재실행해도 유지된다.
    //  기본 10분, 0이면 알림을 쓰지 않는다.
    public static class AutoIdleSetting
    {
        public const int DefaultMinutes = 10;
        public const int MaxMinutes = 1440;
        private static int _minutes = Load();

        public static int Minutes
        {
            get { return _minutes; }
            set
            {
                _minutes = Math.Max(0, Math.Min(MaxMinutes, value));
                Save(_minutes);
            }
        }

        private static string SettingPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "auto_idle_minutes.txt"); }
        }

        private static int Load()
        {
            try
            {
                int value;
                if (File.Exists(SettingPath) && int.TryParse(File.ReadAllText(SettingPath).Trim(), out value))
                {
                    return Math.Max(0, Math.Min(MaxMinutes, value));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AutoIdle] 설정을 읽지 못했습니다: " + ex.Message);
            }

            return DefaultMinutes;
        }

        private static void Save(int minutes)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SettingPath));
                File.WriteAllText(SettingPath, minutes.ToString());
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[AutoIdle] 설정을 저장하지 못했습니다: " + ex.Message);
            }
        }
    }
}
