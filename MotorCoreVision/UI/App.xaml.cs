using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.RightsManagement;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;
using DSProcessingTool.ViewModel;
using DeeDiimSensors.DSProcessingTool;
using OpenCvSharp;

namespace FAVIS
{
    [Flags]
    public enum DevelopmentMode
    {
        None = 0,
        DeeDiim = 1,
        Cognex = 2,
        Light = 4,
        PLC = 8,
        Camera = 16,
        Surface = 32,   //2026-11-24 추가: 외부 표면 검사 서버(SurfaceInspect)
        All = DeeDiim | Cognex | Light | PLC | Camera | Surface   //2026-11-24 변경: Surface 추가

    }

    public partial class App : Application
    {
        public static bool IsDevelopmentMode;
        public static string RestartArguments { get; private set; } = string.Empty;
        public static DevelopmentMode CurrentDevelopmentMode = DevelopmentMode.None;

        //2026-11-30 추가: 시뮬레이션 모드 (--simulate <이미지 폴더>)
        //  PLC는 가상(TestPLC, Test 창에서 트리거), 카메라는 저장된 검사 이미지 폴더(FileGrabber), 조명은 없음.
        //  검사(VisionPro/UV/SIDE/내경 서버)는 실제로 실행한다. 실제 PLC/카메라/조명에는 접속하지 않는다.
        public static bool IsSimulation { get; private set; }
        public static string SimulationImagePath { get; private set; }

        //2026-11-30 추가: 프로그램 안(Test 창)에서 시뮬레이션/일반 모드로 바꿔 재시작
        //  재시작은 현재 프로그램이 완전히 종료(검사 서버 정리 포함)된 뒤 OnExit 끝에서 새 프로그램을 띄운다.
        private static string _pendingRestartArguments;   // null이면 재시작 안 함
        private static string SimulationFolderFilePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "simulation_folder.txt");
        private static string SimulationReturnArgumentsFilePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "simulation_return_args.txt");

        /// <summary>지정한 실행 인수로 프로그램을 다시 시작한다 (현재 프로그램 종료 후 새로 실행).</summary>
        public static void RestartWith(string arguments)
        {
            _pendingRestartArguments = arguments ?? string.Empty;
            Current.Shutdown();
        }

        /// <summary>시뮬레이션 모드로 재시작. 돌아올 때 쓸 현재 실행 인수를 저장해 둔다.</summary>
        public static void RestartInSimulation(string imageFolder)
        {
            string fullPath = Path.GetFullPath(imageFolder);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SimulationFolderFilePath));
                File.WriteAllText(SimulationFolderFilePath, fullPath, Encoding.UTF8);
                if (!IsSimulation)
                {
                    File.WriteAllText(SimulationReturnArgumentsFilePath, RestartArguments ?? string.Empty, Encoding.UTF8);
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine("시뮬레이션 설정 저장 실패: " + exception.Message);
            }

            RestartWith("--simulate \"" + fullPath + "\"");
        }

        /// <summary>시뮬레이션 전에 쓰던 실행 인수(일반 모드)로 재시작.</summary>
        public static void RestartInNormalMode()
        {
            string arguments = string.Empty;
            try
            {
                if (File.Exists(SimulationReturnArgumentsFilePath))
                {
                    arguments = File.ReadAllText(SimulationReturnArgumentsFilePath, Encoding.UTF8).Trim();
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine("일반 모드 실행 인수 읽기 실패: " + exception.Message);
            }

            if (arguments.IndexOf("--simulate", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                arguments = string.Empty;
            }

            RestartWith(arguments);
        }

        /// <summary>마지막으로 쓴 시뮬레이션 이미지 폴더 (없으면 null)</summary>
        public static string LoadLastSimulationFolder()
        {
            try
            {
                if (File.Exists(SimulationFolderFilePath))
                {
                    string folder = File.ReadAllText(SimulationFolderFilePath, Encoding.UTF8).Trim();
                    return string.IsNullOrWhiteSpace(folder) ? null : folder;
                }
            }
            catch (Exception exception)
            {
                Debug.WriteLine("시뮬레이션 폴더 읽기 실패: " + exception.Message);
            }

            return null;
        }
        public static List<InspectionManager> InspectionManagers { get; } =
            new List<InspectionManager>();
        public static Dictionary<string, CogToolBlock> tools { get; } =
            new Dictionary<string, CogToolBlock>(StringComparer.Ordinal);
        public static Dictionary<string, DSDMProcessing> dicProcesses { get; } =
            new Dictionary<string, DSDMProcessing>(StringComparer.Ordinal);

        private static Dictionary<int, (int width, int height, int count)> dicCamSize = new Dictionary<int, (int width, int height, int count)>();

        private SplashWindow _splashWindow;

        private const string SurfFinderViewerPath =
            @"C:\Program Files\DeeDiimSensors\SurfFinder\Bin\SurfFinder-Viewer.exe";

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc enumWindowsProc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        protected override async void OnStartup(StartupEventArgs e)
        {
            if (Array.Exists(e.Args, argument =>
                string.Equals(argument, "--help", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    "MotorCoreVision.exe [옵션]\n\n" +
                    "옵션 없음: 일반 모드로 모든 기능을 사용합니다.\n" +
                    "--include <항목>: 개발 모드에서 지정한 항목만 켭니다.\n" +
                    "--exclude <항목>: 개발 모드에서 지정한 항목만 끕니다.\n" +
                    "--setup: --include None과 동일하며 메인 화면만 엽니다.\n" +
                    "--simulate <폴더>: 시뮬레이션 모드. 저장된 검사 이미지 폴더(제품 폴더 또는 날짜 폴더)를 촬영 대신 쓰고,\n" +
                    "   PLC 트리거는 Test 창에서 줍니다. 실제 PLC/카메라/조명에는 접속하지 않습니다.\n" +   //2026-11-30 추가
                    "--help: 사용법을 표시하고 종료합니다.\n\n" +
                    "항목 (쉼표로 구분, 대소문자 무시):\n" +
                    "DeeDiim: DSDM 처리 초기화\n" +
                    "Cognex: ToolBlock 초기화\n" +
                    "Light: 외부 조명 사용\n" +
                    "PLC: PLC 연결\n" +
                    "Camera: DeediimGrabber / HikGrabber 사용\n" +
                    "Surface: 외부 표면 검사 서버(SurfaceInspect) 실행\n" +   //2026-11-24 추가
                    "All: 모든 항목 / None: 항목 없음\n\n" +
                    "예:\n" +
                    "MotorCoreVision.exe --include Cognex,Camera\n" +
                    "MotorCoreVision.exe --exclude PLC,Light\n" +
                    "MotorCoreVision.exe --setup\n\n" +
                    "--setup, --include, --exclude는 동시에 지정할 수 없습니다.\n" +
                    "All과 None은 단독으로 지정해야 합니다.\n" +
                    "System 설정 변경 후 재시작에도 선택한 옵션이 유지됩니다.",
                    "MotorCoreVision 사용법",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                Shutdown();
                return;
            }

            //2026-11-30 추가: 시뮬레이션 모드 인수 (--simulate <폴더>). 지정하면 다른 개발 모드 인수는 쓰지 않는다.
            int simulateIndex = Array.FindIndex(e.Args, argument =>
                string.Equals(argument, "--simulate", StringComparison.OrdinalIgnoreCase));
            if (simulateIndex >= 0)
            {
                string simulationPath = simulateIndex + 1 < e.Args.Length ? e.Args[simulateIndex + 1] : null;
                string simulationError = null;
                if (string.IsNullOrWhiteSpace(simulationPath) || simulationPath.StartsWith("--", StringComparison.Ordinal))
                {
                    simulationError = "--simulate 뒤에 시뮬레이션 이미지 폴더를 지정하세요.\n예: MotorCoreVision.exe --simulate \"D:\\Images\\2026\\11\\28\"";
                }
                else if (!Directory.Exists(simulationPath))
                {
                    simulationError = "시뮬레이션 이미지 폴더를 찾을 수 없습니다.\n" + simulationPath;
                }
                else if (FileGrabber.FindProductFolders(simulationPath).Count == 0)
                {
                    simulationError =
                        "시뮬레이션 이미지 폴더에서 제품 폴더를 찾지 못했습니다.\n" +
                        "검사 이미지 저장 구조와 같이 '제품 폴더\\시퀀스 번호(1, 2, ...)\\이미지' 형태여야 합니다.\n" + simulationPath;
                }

                if (simulationError != null)
                {
                    MessageBox.Show(simulationError, "실행 인수 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1);
                    return;
                }

                IsSimulation = true;
                SimulationImagePath = Path.GetFullPath(simulationPath);
                IsDevelopmentMode = true;
                CurrentDevelopmentMode = DevelopmentMode.Cognex | DevelopmentMode.Camera | DevelopmentMode.Surface;
                RestartArguments = "--simulate \"" + SimulationImagePath + "\"";
            }
            else
            {
                try
                {
                    ConfigureDevelopmentMode(e.Args);
                }
                catch (ArgumentException exception)
                {
                    MessageBox.Show(
                        exception.Message,
                        "실행 인수 오류",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    Shutdown(1);
                    return;
                }
            }

            base.OnStartup(e);

            // SurfFinder는 DeeDiim 검사 알고리즘뿐 아니라 DeeDiim 센서 촬영(DeediimGrabber)에도 필요하다.
            // 그래서 DeeDiim 검사를 끄더라도 카메라를 켜면 SurfFinder는 시작한다.
            // (DeeDiim Process 로드는 LoadInspectionComponents에서 DeeDiim 항목으로만 결정된다.)
            if (!IsSimulation &&   //2026-11-30 추가: 시뮬레이션은 실제 카메라(SurfFinder)를 쓰지 않음
                (!IsDevelopmentMode ||
                IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim) ||
                IsDevelopmentComponentEnabled(DevelopmentMode.Camera)))
            {
                _splashWindow = new SplashWindow();
                _splashWindow.Show();
                ReportStartupProgress(5, "프로그램을 시작하는 중입니다.");

                await EnsureSurfFinderViewerReadyAsync();
                ReportStartupProgress(20, "SurfFinder 초기화가 완료되었습니다.");
            }

            //2026-11-24 추가: 외부 표면 검사 서버(SurfaceInspect) 시작 (사용법.txt: 프로그램 시작 시 서버로 실행)
            //  작업 스레드에서 띄우고 예열(최대 60초)이 끝날 때까지 기다린다 → 그동안 화면이 멈추지 않음.
            //  실패해도 프로그램은 계속 실행한다. 검사 요청 때 클라이언트가 서버를 다시 띄우고 한 번 더 시도한다.
            //2026-11-28 변경: 내경 PC(#65B)는 외부 표면 검사(SIDE)를 쓰지 않으므로 SurfaceInspect 서버를 띄우지 않는다
            if (IsDevelopmentComponentEnabled(DevelopmentMode.Surface) && !InternalSurfaceInspectService.IsInternalPc)
            {
                ReportStartupProgress(22, "외부 표면 검사 서버(SurfaceInspect)를 시작하는 중입니다.");
                bool surfaceReady = await SurfaceInspectService.StartAsync();
                if (surfaceReady)
                {
                    ReportStartupProgress(25, "외부 표면 검사 서버가 준비되었습니다.");
                }
                else
                {
                    MessageBox.Show(
                        SurfaceInspectService.LastError,
                        "검사 서버 시작 실패",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }

            //2026-11-28 추가: 내경 검사 서버(InternalSurfaceInspect) 시작 - PC 이름이 #65B(내경 PC)일 때만
            //  (#65A, #65C는 위의 SurfaceInspect만 실행)
            if (IsDevelopmentComponentEnabled(DevelopmentMode.Surface) && InternalSurfaceInspectService.IsInternalPc)
            {
                ReportStartupProgress(26, "내경 검사 서버(InternalSurfaceInspect)를 시작하는 중입니다.");
                bool internalReady = await InternalSurfaceInspectService.StartAsync();
                if (internalReady)
                {
                    ReportStartupProgress(28, "내경 검사 서버가 준비되었습니다.");
                }
                else
                {
                    MessageBox.Show(
                        InternalSurfaceInspectService.LastError,
                        "내경 검사 서버 시작 실패",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }

            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();
            _splashWindow?.Close();
            _splashWindow = null;
            ActivateMainWindow(mainWindow);
        }

        private static void ConfigureDevelopmentMode(string[] arguments)
        {
            string option = null;
            DevelopmentMode mode = DevelopmentMode.None;
            for (int index = 0; index < arguments.Length; index++)
            {
                string argument = arguments[index];
                bool setup = string.Equals(argument, "--setup", StringComparison.OrdinalIgnoreCase);
                bool include = string.Equals(argument, "--include", StringComparison.OrdinalIgnoreCase);
                bool exclude = string.Equals(argument, "--exclude", StringComparison.OrdinalIgnoreCase);
                if (!setup && !include && !exclude)
                {
                    continue;
                }

                if (option != null)
                {
                    throw new ArgumentException(
                        "--setup, --include, --exclude 중 하나만 한 번 지정할 수 있습니다.");
                }

                option = setup ? "--setup" : include ? "--include" : "--exclude";
                if (setup)
                {
                    continue;
                }

                if (++index >= arguments.Length)
                {
                    throw new ArgumentException(
                        $"{option} 뒤에 사용할 항목을 지정하세요. 예: {option} PLC,Light");
                }

                string[] names = arguments[index].Split(',');
                foreach (string name in names)
                {
                    string trimmedName = name.Trim();
                    if (!Enum.GetNames(typeof(DevelopmentMode)).Any(
                        knownName => string.Equals(
                            knownName, trimmedName, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new ArgumentException(
                            $"알 수 없는 DevelopmentMode 항목: '{trimmedName}'\n" +
                            "사용 가능: DeeDiim, Cognex, Light, PLC, Camera, Surface, All, None");   //2026-11-24 변경: Surface 추가
                    }

                    DevelopmentMode parsedMode =
                        (DevelopmentMode)Enum.Parse(typeof(DevelopmentMode), trimmedName, true);
                    if (names.Length > 1 &&
                        (parsedMode == DevelopmentMode.None || parsedMode == DevelopmentMode.All))
                    {
                        throw new ArgumentException("All과 None은 다른 항목과 함께 지정할 수 없습니다.");
                    }

                    mode |= parsedMode;
                }
            }

            if (option == null)
            {
                return;
            }

            IsDevelopmentMode = true;
            // --setup: 장비(PLC, 조명, 카메라)는 끄고, 수동 검사를 위해 Cognex(VPP) 검사기는 켠다.
            CurrentDevelopmentMode = option == "--exclude"
                ? DevelopmentMode.All & ~mode
                : option == "--setup"
                    ? DevelopmentMode.Cognex
                    : mode;
            RestartArguments = option == "--setup"
                ? option
                : option + " " + mode.ToString().Replace(" ", string.Empty);
        }

        //2026-11-24 변경: 사용법.txt 예제(ImageProc 생성자)는 OnStartup의 SurfaceInspectService.StartAsync()로 옮김

        public static bool IsDevelopmentComponentEnabled(DevelopmentMode component)
        {
            return !IsDevelopmentMode ||
                (CurrentDevelopmentMode & component) == component;
        }

        private async Task EnsureSurfFinderViewerReadyAsync()
        {
            if (!File.Exists(SurfFinderViewerPath))
            {
                MessageBox.Show(
                    $"SurfFinder Viewer 실행 파일을 찾을 수 없습니다.\n{SurfFinderViewerPath}",
                    "SurfFinder Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            bool viewerStarted = false;
            Process viewerProcess = FindSurfFinderViewerProcess();
            if (viewerProcess == null)
            {
                try
                {
                    viewerProcess = Process.Start(new ProcessStartInfo
                    {
                        FileName = SurfFinderViewerPath,
                        WorkingDirectory = Path.GetDirectoryName(SurfFinderViewerPath),
                        UseShellExecute = true
                    });
                    viewerStarted = true;
                }
                catch (Win32Exception exception)
                {
                    MessageBox.Show(
                        $"SurfFinder Viewer를 실행하지 못했습니다.\n{exception.Message}",
                        "SurfFinder Viewer",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                    return;
                }
            }

            bool autoStartWindowSeen = HasAutoStartWindow();
            if (!viewerStarted && !autoStartWindowSeen)
            {
                return;
            }

            DateTime timeout = DateTime.UtcNow.AddSeconds(60);
            if (viewerStarted)
            {
                ReportStartupProgress(10, "SurfFinder를 실행하는 중입니다.");
            }
            else
            {
                ReportStartupProgress(10, "SurfFinder Auto Start 창이 닫히기를 기다리는 중입니다.");
            }

            while (DateTime.UtcNow < timeout)
            {
                if (HasAutoStartWindow())
                {
                    if (!autoStartWindowSeen)
                    {
                        autoStartWindowSeen = true;
                        ReportStartupProgress(15, "SurfFinder Auto Start 창이 닫히기를 기다리는 중입니다.");
                    }
                }
                else if (autoStartWindowSeen)
                {
                    return;
                }

                if (viewerProcess != null)
                {
                    try
                    {
                        if (viewerProcess.HasExited)
                        {
                            return;
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        return;
                    }
                }

                await Task.Delay(100);
            }

            if (viewerStarted && !autoStartWindowSeen)
            {
                MessageBox.Show(
                    "SurfFinder의 Auto Start 창이 나타나지 않아 대기를 종료합니다.",
                    "SurfFinder Viewer",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private static Process FindSurfFinderViewerProcess()
        {
            string processName = Path.GetFileNameWithoutExtension(SurfFinderViewerPath);
            foreach (Process process in Process.GetProcessesByName(processName))
            {
                try
                {
                    if (string.Equals(
                        process.MainModule?.FileName,
                        SurfFinderViewerPath,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return process;
                    }
                }
                catch (Win32Exception)
                {
                    return process;
                }
                catch (InvalidOperationException)
                {
                    process.Dispose();
                }
            }

            return null;
        }

        private static bool HasAutoStartWindow()
        {
            bool found = false;
            EnumWindows((hWnd, lParam) =>
            {
                if (!IsWindowVisible(hWnd))
                {
                    return true;
                }

                var title = new StringBuilder(256);
                if (GetWindowText(hWnd, title, title.Capacity) > 0 &&
                    title.ToString().IndexOf("Auto Start", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    found = true;
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            return found;
        }

        private static void ActivateMainWindow(System.Windows.Window mainWindow)
        {
            mainWindow.Activate();
            mainWindow.Topmost = true;
            mainWindow.Topmost = false;
            mainWindow.Focus();

            if (new System.Windows.Interop.WindowInteropHelper(mainWindow).Handle != IntPtr.Zero)
            {
                SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(mainWindow).Handle);
            }
        }

        public void ReportStartupProgress(int progress, string message)
        {
            if (_splashWindow == null)
            {
                return;
            }

            _splashWindow.SetProgress(progress, message);
            Dispatcher.Invoke(
                DispatcherPriority.Render,
                new Action(delegate { }));
        }

        public void InitializeInspectionManagers(
            Func<SequenceConfig, ImageCollection> captureImages,
            InspectionConfig configuration,
            int modelNo,
            string modelName)
        {
            if (captureImages == null)
            {
                throw new ArgumentNullException(nameof(captureImages));
            }

            if (configuration?.Sequences == null || configuration.Sequences.Count == 0)
            {
                throw new InvalidOperationException("InspectionManager를 초기화할 시퀀스가 없습니다.");
            }

            if (InspectionManagers.Count > 0 || tools.Count > 0 || dicProcesses.Count > 0)
            {
                throw new InvalidOperationException("InspectionManager가 이미 초기화되었습니다.");
            }

            var createdManagers = new List<InspectionManager>();

            try
            {
                var sequenceNames = new HashSet<string>(StringComparer.Ordinal);
                var toolPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                var resolvers = new Dictionary<string, ProcessPathResolver>(StringComparer.Ordinal);
                foreach (SequenceConfig sequence in configuration.Sequences)
                {
                    if (sequence == null || string.IsNullOrWhiteSpace(sequence.Name))
                    {
                        throw new InvalidOperationException("시퀀스 이름이 비어 있습니다.");
                    }

                    if (!sequenceNames.Add(sequence.Name))
                    {
                        throw new InvalidOperationException($"시퀀스 이름이 중복되었습니다: {sequence.Name}");
                    }

                    ValidateToolBlockPaths(sequence);
                    var resolver = new ProcessPathResolver(sequence.Path, new ProcessPathContext
                    {
                        ModelName = modelName,
                        ModelNo = modelNo > 0 ? (int?)modelNo : null,
                        StepNo = sequence.Index,
                        StepName = sequence.Name,
                        WorkDir = AppDomain.CurrentDomain.BaseDirectory
                    });
                    resolvers.Add(sequence.Name, resolver);
                    string toolPath = GetToolBlockPath(sequence.Name, resolver);
                    if (toolPath != null)
                    {
                        toolPaths.Add(sequence.Name, toolPath);
                    }
                }

                if (IsDevelopmentComponentEnabled(DevelopmentMode.Cognex))
                {
                    foreach (var toolPath in toolPaths)
                    {
                        ReportStartupProgress(50, $"ToolBlock 로드 중: {toolPath.Key}");
                        tools.Add(toolPath.Key, LoadToolBlock(toolPath.Key, toolPath.Value));
                        RegisterUvDisplay(toolPath.Key, toolPath.Value); //2026-11-23 추가: 프로그램 내장 UV 툴 등록
                    }
                }

                bool initializeDeeDiim =
                    IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim);
                //2026-11-24 추가: SIDE는 표면 검사(SurfaceInspect)로 판정 → Surface가 켜져 있으면 디딤 JSON을 읽지 않고 SIDE 검사기를 만든다
                bool useSurfaceForSide =
                    IsDevelopmentComponentEnabled(DevelopmentMode.Surface);
                bool initializeCamera =
                    IsDevelopmentComponentEnabled(DevelopmentMode.Camera);

                List<SequenceConfig> startupSequences = configuration.Sequences.ToList();
                if (initializeCamera)
                {
                    List<SequenceConfig> cameraSequences = startupSequences
                        .GroupBy(sequence => sequence.CameraIndex)
                        .Select(group => group.First())
                        .ToList();
                    for (int index = 0; index < cameraSequences.Count; index++)
                    {
                        SequenceConfig sequence = cameraSequences[index];
                        ReportStartupProgress(
                            50 + (10 * (index + 1) / cameraSequences.Count),
                            $"검사기 초기화용 카메라 {index + 1}/{cameraSequences.Count} 촬영 중입니다.");

                        using (ImageCollection capturedImages = captureImages(sequence))
                        {
                            if (capturedImages == null || capturedImages.Count == 0)
                            {
                                throw new InvalidOperationException(
                                    $"시퀀스 '{sequence.Name}'의 초기화 촬영 결과가 비어 있습니다.");
                            }

                            dicCamSize[sequence.CameraIndex] = (capturedImages[0].Width, capturedImages[0].Height, capturedImages.Count);
                            Debug.WriteLine($"Camera[{sequence.CameraIndex}]: Width={capturedImages[0].Width}, Height={capturedImages[0].Height}, Count={capturedImages.Count}");
                        }
                    }
                }

                if (!initializeDeeDiim &&
                    !useSurfaceForSide &&   //2026-11-24 추가
                    !IsDevelopmentComponentEnabled(DevelopmentMode.Cognex))
                {
                    return;
                }

                if (initializeDeeDiim && !useSurfaceForSide)   //2026-11-24 변경: 표면 검사 사용 시 디딤 JSON 로드 안 함
                {
                    foreach (SequenceConfig sequence in configuration.Sequences)
                    {
                        var resolver = resolvers[sequence.Name];
                        (int width, int height, int count) camSize;
                        if (!dicCamSize.TryGetValue(sequence.CameraIndex, out camSize))
                        {
                            camSize = default;
                        }

                        if (!resolver.IsVisionPro)
                        {
                            ReportStartupProgress(60, $"Process 로드 중: {sequence.Name}");
                            LoadProcesses(sequence.Name, resolver, camSize.width, camSize.height, camSize.count);
                        }
                    }
                }

                for (int index = 0; index < startupSequences.Count; index++)
                {
                    SequenceConfig sequence = startupSequences[index];
                    var pathResolver = resolvers[sequence.Name];
                    if (pathResolver.IsVisionPro
                        ? !IsDevelopmentComponentEnabled(DevelopmentMode.Cognex)
                        : !(initializeDeeDiim || useSurfaceForSide))   //2026-11-24 변경: 표면 검사만 켜져 있어도 SIDE 검사기 생성
                    {
                        continue;
                    }

                    ReportStartupProgress(
                        60 + (10 * (index + 1) / startupSequences.Count),
                        $"검사기 초기화 중: {sequence.Name}");
                    var manager = new InspectionManager(
                        pathResolver, null, tools, dicProcesses, sequence.Name);
                    createdManagers.Add(manager);
                }

                InspectionManagers.AddRange(createdManagers);
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                for (int index = createdManagers.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        createdManagers[index].Dispose();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                DisposeProcesses(dicProcesses.Keys.ToList(), errors);
                DisposeToolBlocks(errors);
                if (errors.Count > 1)
                {
                    throw new AggregateException("검사기 초기화 및 정리에 실패했습니다.", errors);
                }

                throw;
            }
        }

        public static string GetProcessKey(string sequenceName, ResolvedProcessPath processPath)
        {
            return $"{sequenceName}:{processPath.Group}:{processPath.Index}";
        }

        private static void LoadProcesses(string sequenceName, ProcessPathResolver resolver, int width, int height, int count)
        {
            foreach (ResolvedProcessPath path in resolver.Mask.Concat(resolver.Global).Concat(resolver.Local))
            {
                string key = GetProcessKey(sequenceName, path);
                if (!File.Exists(path.Path))
                {
                    throw new FileNotFoundException($"Process '{key}' 파일을 찾을 수 없습니다.", path.Path);
                }

                var process = new DSDMProcessing(false, false);
                try
                {
                    process.DLLInitFromPath((int)path.Group, path.Index, path.Path);
                    
                    Debug.WriteLine($"Process 생성. Key={key}, Path={System.IO.Path.GetFileName(path.Path)}");

                    if (width > 0 && height > 0 && count > 0)
                    {
                        int imageCount = path.Group == ProcessPathGroup.Mask ? count : 17;
                        using (ImageCollection tempImage = new ImageCollection(Enumerable.Range(0, imageCount).Select(_ => new ImageFormat(width, height, MatType.CV_8UC1))))
                        {
                            process.SetImage(tempImage.ToList());
                            process.MemoryOptimize();
                        }
                    }

                    dicProcesses.Add(key, process);
                }
                catch (Exception exception)
                {
                    try
                    {
                        process.DeleteMemory();
                    }
                    catch (Exception cleanupException)
                    {
                        throw new AggregateException(
                            $"Process '{key}' 초기화 및 메모리 정리에 실패했습니다.",
                            exception, cleanupException);
                    }

                    throw new InvalidOperationException($"Process '{key}' 초기화에 실패했습니다: {path.Path}", exception);
                }
            }
        }

        public static void ReloadProcesses(SequenceConfig sequence, ProcessPathResolver resolver)
        {
            (int width, int height, int count) camSize = default;
            dicCamSize.TryGetValue(sequence.CameraIndex, out camSize);

            string prefix = sequence.Name + ":";
            var keys = dicProcesses.Keys
                .Where(key => key.StartsWith(prefix, StringComparison.Ordinal) &&
                    key.Substring(prefix.Length).Split(':').Length == 2)
                .ToList();
            var errors = new List<Exception>();
            DisposeProcesses(keys, errors);
            if (errors.Count > 0)
            {
                throw new AggregateException($"시퀀스 '{sequence.Name}' Process 해제에 실패했습니다.", errors);
            }

            //2026-11-24 변경: 표면 검사 사용 시 SIDE 디딤 JSON을 다시 읽지 않음
            if (resolver.IsVisionPro || IsDevelopmentComponentEnabled(DevelopmentMode.Surface))
            {
                return;
            }

            try
            {
                LoadProcesses(sequence.Name, resolver, camSize.width, camSize.height, camSize.count);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
                keys = resolver.Mask.Concat(resolver.Global).Concat(resolver.Local)
                    .Select(path => GetProcessKey(sequence.Name, path)).ToList();
                DisposeProcesses(keys, errors);
                if (errors.Count > 1)
                {
                    throw new AggregateException("Process 재로드 및 정리에 실패했습니다.", errors);
                }

                throw;
            }
        }

        private static void DisposeProcesses(IEnumerable<string> keys, List<Exception> errors)
        {
            foreach (string key in keys)
            {
                if (!dicProcesses.TryGetValue(key, out DSDMProcessing process))
                {
                    continue;
                }

                dicProcesses.Remove(key);
                try
                {
                    process.DeleteMemory();
                }
                catch (Exception exception)
                {
                    errors.Add(new InvalidOperationException($"Process '{key}' 해제에 실패했습니다.", exception));
                }
            }
        }

        private static void ValidateToolBlockPaths(SequenceConfig sequence)
        {
            int count = (sequence.Path ?? string.Empty).Split('|', ';')
                .Count(path => string.Equals(
                    Path.GetExtension(path.Trim()), ".vpp", StringComparison.OrdinalIgnoreCase));
            if (count > 1)
            {
                throw new InvalidOperationException(
                    $"시퀀스 '{sequence.Name}'에는 VPP를 하나만 등록할 수 있습니다.");
            }
        }

        private static string GetToolBlockPath(string sequenceName, ProcessPathResolver resolver)
        {
            var paths = resolver.Mask.Concat(resolver.Global).Concat(resolver.Local)
                .Where(path => string.Equals(
                    Path.GetExtension(path.Path), ".vpp", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (paths.Count > 1)
            {
                throw new InvalidOperationException(
                    $"시퀀스 '{sequenceName}'에는 VPP를 하나만 등록할 수 있습니다.");
            }

            return paths.Count == 1 ? paths[0].Path : null;
        }

        private static CogToolBlock LoadToolBlock(string sequenceName, string path)
        {
            object loaded = CogSerializer.LoadObjectFromFile(path);
            var tool = loaded as CogToolBlock;
            if (tool == null)
            {
                (loaded as IDisposable)?.Dispose();
                throw new InvalidOperationException(
                    $"시퀀스 '{sequenceName}'의 Process 파일이 CogToolBlock이 아닙니다: {path}");
            }

            return tool;
        }

        public static void ReloadToolBlock(SequenceConfig sequence, ProcessPathResolver resolver)
        {
            if (!IsDevelopmentComponentEnabled(DevelopmentMode.Cognex))
            {
                return;
            }

            ValidateToolBlockPaths(sequence);
            string path = GetToolBlockPath(sequence.Name, resolver);
            if (path == null)
            {
                return;
            }

            CogToolBlock previous;
            tools.TryGetValue(sequence.Name, out previous);
            tools.Remove(sequence.Name);
            previous?.Dispose();
            tools.Add(sequence.Name, LoadToolBlock(sequence.Name, path));
            RegisterUvDisplay(sequence.Name, path); //2026-11-23 추가: 전체 적용/다시 불러오기 때 UV 설정도 다시 읽음
        }

        //2026-11-23 추가: VPP 시퀀스를 UV 디스플레이로 등록한다. UvSetting 폴더가 있으면 그 설정으로 검사한다.
        private static void RegisterUvDisplay(string sequenceName, string vppPath)
        {
            try
            {
                int index = UvVisionHeader.Register(sequenceName, vppPath);
                Debug.WriteLine($"[UV] {sequenceName} -> Display {index + 1}, 프로그램 툴 사용={UvVisionHeader.mb_UseSetting[index]}");
            }
            catch (Exception ex)
            {
                // UV 설정을 못 읽어도 기존 VPP 검사는 계속한다.
                Debug.WriteLine($"[UV] {sequenceName} 설정 불러오기 실패: {ex.Message}");
            }
        }

        private static void DisposeToolBlocks(List<Exception> errors)
        {
            var loadedTools = tools.Values.ToList();
            tools.Clear();
            foreach (CogToolBlock tool in loadedTools)
            {
                try
                {
                    tool.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
        }

        public static int GetInspectionManagerIndex(
            IReadOnlyList<SequenceConfig> sequences,
            SequenceConfig target)
        {
            if (sequences == null)
            {
                throw new ArgumentNullException(nameof(sequences));
            }

            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            for (int managerIndex = 0; managerIndex < sequences.Count; managerIndex++)
            {
                SequenceConfig sequence = sequences[managerIndex];
                if (ReferenceEquals(sequence, target) ||
                    (sequence.TriggerStep == target.TriggerStep && sequence.Index == target.Index))
                {
                    return managerIndex;
                }
            }

            throw new InvalidOperationException(
                $"TriggerStep {target.TriggerStep}의 시퀀스를 찾을 수 없습니다.");
        }

        public static InspectionManager GetInspectionManager(
            IReadOnlyList<SequenceConfig> sequences,
            SequenceConfig sequence)
        {
            GetInspectionManagerIndex(sequences, sequence);
            InspectionManager manager = InspectionManagers.FirstOrDefault(item =>
                string.Equals(item.SequenceName, sequence.Name, StringComparison.Ordinal));
            if (manager == null)
            {
                throw new InvalidOperationException(
                    $"시퀀스 '{sequence.Name}'에 사용할 InspectionManager가 초기화되지 않았습니다.");
            }

            return manager;
        }

        public static void SetInspectionManagerInputImage(
            InspectionManager manager,
            ImageCollection images)
        {
            if (!InspectionManagers.Contains(manager))
            {
                throw new ArgumentException(
                    "애플리케이션 InspectionManager 목록에 없는 manager입니다.",
                    nameof(manager));
            }

            manager.InputImage = images?.Clone();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            List<Exception> cleanupErrors = null;
            for (int index = InspectionManagers.Count - 1; index >= 0; index--)
            {
                try
                {
                    InspectionManagers[index].Dispose();
                }
                catch (Exception exception)
                {
                    if (cleanupErrors == null)
                    {
                        cleanupErrors = new List<Exception>();
                    }

                    cleanupErrors.Add(exception);
                }
            }

            InspectionManagers.Clear();

            //2026-11-24 추가: 외부 표면 검사 서버 종료 (사용법.txt: Close 시 서버 삭제)
            try
            {
                SurfaceInspectService.Stop();
            }
            catch (Exception exception)
            {
                if (cleanupErrors == null)
                {
                    cleanupErrors = new List<Exception>();
                }

                cleanupErrors.Add(exception);
            }

            //2026-11-28 추가: 내경 검사 서버 종료
            try
            {
                InternalSurfaceInspectService.Stop();
            }
            catch (Exception exception)
            {
                if (cleanupErrors == null)
                {
                    cleanupErrors = new List<Exception>();
                }

                cleanupErrors.Add(exception);
            }

            var toolCleanupErrors = new List<Exception>();
            DisposeProcesses(dicProcesses.Keys.ToList(), toolCleanupErrors);
            DisposeToolBlocks(toolCleanupErrors);
            if (toolCleanupErrors.Count > 0)
            {
                if (cleanupErrors == null)
                {
                    cleanupErrors = new List<Exception>();
                }

                cleanupErrors.AddRange(toolCleanupErrors);
            }

            if (cleanupErrors != null)
            {
                MessageBox.Show(
                    "InspectionManager 종료 중 오류가 발생했습니다.\n" +
                    new AggregateException(cleanupErrors).Message,
                    "종료 오류",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            //2026-11-30 추가: 모드 전환 재시작 - 정리가 끝난 뒤 새 프로그램을 띄운다
            if (_pendingRestartArguments != null)
            {
                try
                {
                    Process.Start(Process.GetCurrentProcess().MainModule.FileName, _pendingRestartArguments);
                }
                catch (Exception exception)
                {
                    MessageBox.Show(
                        "프로그램을 다시 시작하지 못했습니다. 직접 실행해 주세요.\n" + exception.Message,
                        "재시작 오류",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }

            base.OnExit(e);
        }
    }
}
