using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using DeeDiimSensors.DSProcessingTool;
using DSProcessingTool.ViewModel;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Bitmap = System.Drawing.Bitmap;
using Forms = System.Windows.Forms;
using InspectSurface = InternalSurfaceInspect.Client.InspectSurface;   //2026-11-28 추가: 내경 검사 상면/하면

namespace FAVIS
{
    public partial class SetupWindow : System.Windows.Window
    {
        private static readonly string[] ImageExtensions =
        {
            ".png",
            ".bmp",
            ".jpg",
            ".jpeg",
            ".tif",
            ".tiff"
        };

        private static readonly Regex IndexedImageNamePattern =
            new Regex(@"^(?<index>\d+)_(?<name>.+)$", RegexOptions.Compiled);

        private static readonly Regex NumberedSequenceNamePattern =
            new Regex(@"^(?<prefix>.*?#)\d+(?<suffix>.*)$", RegexOptions.Compiled);

        private const int MaxLogCount = 500;

        private static readonly string LastLoadedImageFolderFilePath =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FAVIS",
                "last-image-folder.txt");

        private readonly InspectionConfig _configuration;
        private readonly IGrabber _grabber;
        private readonly ILightController _lightController;
        private readonly int _modelNo;
        private readonly string _modelName;
        private readonly string _workDir;
        private readonly ObservableCollection<SetupProcessPathItem> _maskPaths =
            new ObservableCollection<SetupProcessPathItem>();
        private readonly ObservableCollection<SetupProcessPathItem> _globalPaths =
            new ObservableCollection<SetupProcessPathItem>();
        private readonly ObservableCollection<SetupProcessPathItem> _localPaths =
            new ObservableCollection<SetupProcessPathItem>();
        private readonly ObservableCollection<string> _logItems =
            new ObservableCollection<string>();
        private ImageCollection _inspectionInputImages;
        private InspectionManager _inspectionManager;
        private string _currentImageFolder;
        private bool _isInspectionRunning;
        private bool _isSurfaceSequence;   //2026-11-24 추가: 선택한 시퀀스가 표면 검사(SIDE)인지
        private bool _isInternalSequence;  //2026-11-28 추가: 선택한 시퀀스가 내경 검사(InternalSurfaceInspect)인지 (_isSurfaceSequence 도 true)
        private bool _isUpdatingProcessSelection;
        private bool _isClosing;
        private int _waitCursorDepth;
        private Cursor _previousOverrideCursor;
        private readonly Cognex.VisionPro.CogRecordDisplay RecordDisplay;

        public SetupWindow(
            InspectionConfig configuration,
            IGrabber grabber,
            ILightController lightController,
            int modelNo,
            string modelName)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            InitializeComponent();
            //2026-11-28 삭제: 입력 영상 형식(BMP/PNG) 라디오 버튼 (입력 BMP, 결과 JPG 고정)
            _isInitializingSurfaceFormat = true;   // 아래 상면/하면 라디오 초기화 중에는 변경 이벤트를 무시
            //2026-11-28 추가: 내경 검사 상면/하면 현재 값 표시
            InternalSurfaceDefaultRadio.IsChecked = InternalSurfaceInspectService.Surface == InspectSurface.Default;
            InternalSurfaceTopRadio.IsChecked = InternalSurfaceInspectService.Surface == InspectSurface.Top;
            InternalSurfaceBottomRadio.IsChecked = InternalSurfaceInspectService.Surface == InspectSurface.Bottom;
            _isInitializingSurfaceFormat = false;
            AutoIdleMinutesTextBox.Text = AutoIdleSetting.Minutes.ToString(CultureInfo.InvariantCulture);   //2026-11-28 추가
            RecordDisplay = new Cognex.VisionPro.CogRecordDisplay();
            RecordDisplayHost.Child = RecordDisplay;
            RecordDisplayHost.Loaded += (sender, args) => InitializeRecordDisplay();
            RecordDisplayHost.IsVisibleChanged += (sender, args) => InitializeRecordDisplay();
            if (App.IsDevelopmentMode &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.Cognex) &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim) &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.Surface))   //2026-11-24 추가: 표면 검사만 켜져 있어도 검사 가능
            {
                InspectionButton.IsEnabled = false;
                RunSelectedButton.IsEnabled = false;
                InspectionButton.ToolTip = "개발 모드에서 Cognex와 DeeDiim이 모두 비활성화되어 있습니다.";
                RunSelectedButton.ToolTip = InspectionButton.ToolTip;
            }
            ImageDisplay.ShowImageSize = true;
            _configuration = configuration;
            _grabber = grabber;
            _lightController = lightController;
            _modelNo = modelNo;
            _modelName = modelName;
            _workDir = GetExecutableDirectory();

            MaskListBox.ItemsSource = _maskPaths;
            GlobalListBox.ItemsSource = _globalPaths;
            LocalListBox.ItemsSource = _localPaths;
            LogListBox.ItemsSource = _logItems;
            SequenceListBox.ItemsSource =
                _configuration.Sequences ?? new List<SequenceConfig>();
            string lastLoadedImageFolder = GetLastLoadedImageFolder();
            _currentImageFolder = Directory.Exists(lastLoadedImageFolder)
                ? lastLoadedImageFolder
                : GetConfiguredImageFolder();

            if (SequenceListBox.Items.Count > 0)
            {
                SequenceListBox.SelectedIndex = 0;
            }

            AddLog("Setup 창을 열었습니다.");
        }

        private void ContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0)
            {
                return;
            }

            const double minimumPanelWidth = 360;
            const double displayPanelGap = 10;
            double displayWidth = Math.Min(
                e.NewSize.Height * 4.0 / 3.0 + displayPanelGap,
                e.NewSize.Width - minimumPanelWidth);
            displayWidth = Math.Max(0, displayWidth);

            ContentGrid.ColumnDefinitions[0].Width = new GridLength(displayWidth);
            ContentGrid.ColumnDefinitions[1].Width =
                new GridLength(Math.Max(0, e.NewSize.Width - displayWidth));
        }

        private void SequenceListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            _maskPaths.Clear();
            _globalPaths.Clear();
            _localPaths.Clear();
            _inspectionManager = null;
            UpdateDisplayVisibility(sequence?.Path);

            if (sequence == null)
            {
                ApplySurfaceLayout(false);
                return;
            }

            ProcessPathResolver resolver;
            try
            {
                ProcessPathContext context = CreatePathContext(sequence);
                resolver = new ProcessPathResolver(sequence.Path, context);

                //2026-11-24 변경: SIDE(표면 검사)는 JSON 목록을 보여주지 않고 사용 안내를 보여준다
                bool isSurface = IsSurfaceResolver(resolver);
                //2026-11-28 추가: 내경 PC(#65B)면 내경 검사
                ApplySurfaceLayout(isSurface, isSurface && InternalSurfaceInspectService.IsInternalSequenceName(sequence.Name));
                if (!isSurface)
                {
                    AddResolvedPaths(_maskPaths, resolver[ProcessPathGroup.Mask]);
                    AddResolvedPaths(_globalPaths, resolver[ProcessPathGroup.Global]);
                    AddResolvedPaths(_localPaths, resolver[ProcessPathGroup.Local]);
                }
            }
            catch (Exception ex)
            {
                _maskPaths.Clear();
                _globalPaths.Clear();
                _localPaths.Clear();
                AddLog("경로 해석 실패 (" + sequence.Name + "): " + ex.Message);
                return;
            }

            try
            {
                CreateInspectionManager(sequence, resolver);
                AddLog("경로를 갱신했습니다: " + sequence.Name);
            }
            catch (Exception ex)
            {
                AddLog("시퀀스 검사 준비 실패 (" + sequence.Name + "): " + ex.Message);
                if (!_isClosing)
                {
                    ShowMessage(
                        "시퀀스 검사기를 준비하지 못했습니다.\n" + ex.Message,
                        MessageBoxImage.Error);
                }
            }
        }

        //2026-11-24 추가: VisionPro(vpp)가 아닌 시퀀스(SIDE)는 Surface가 켜져 있으면 표면 검사로 판정한다
        private static bool IsSurfaceResolver(ProcessPathResolver resolver)
        {
            return !resolver.IsVisionPro &&
                App.IsDevelopmentComponentEnabled(DevelopmentMode.Surface);
        }

        //2026-11-24 추가: SIDE 선택 시 Mask/Global/Local 대신 안내 패널, 시뮬레이션은 RG2+IN2 쌍 모드로 자동 전환
        //2026-11-28 변경: 내경 검사(isInternal)도 같은 패널을 쓰고 문구·짝 영상(REF/RGN)·설정 프로그램만 바꾼다
        private void ApplySurfaceLayout(bool isSurface, bool isInternal = false)
        {
            bool changed = _isSurfaceSequence != isSurface || _isInternalSequence != isInternal;
            _isSurfaceSequence = isSurface;
            _isInternalSequence = isInternal;

            Visibility processVisibility = isSurface ? Visibility.Collapsed : Visibility.Visible;
            MaskPanel.Visibility = processVisibility;
            GlobalPanel.Visibility = processVisibility;
            LocalPanel.Visibility = processVisibility;
            SurfaceInfoPanel.Visibility = isSurface ? Visibility.Visible : Visibility.Collapsed;
            InternalSurfacePanel.Visibility = isInternal ? Visibility.Visible : Visibility.Collapsed;
            if (isInternal)
            {
                SurfaceTitleText.Text = "내경 검사 (InternalSurfaceInspect)";
                SurfaceIntroText.Text = "내경은 내경 검사 프로그램으로 판정합니다 (REF 밝기 + RGN 깊이). Mask/Global/Local(JSON)은 사용하지 않습니다.";
                SurfaceHelpText.Text =
                    "• 촬영: [촬영] → [검사]\n" +
                    "• 저장 이미지 한 장: [이미지 불러오기] → REF 또는 RGN 파일 하나 선택 → 짝 파일을 찾아 바로 검사\n" +
                    "• 여러 장: 아래 [목록 불러오기] → 폴더 선택 → 목록에서 고르거나 [처음부터 연속 검사]";
                SurfaceNamingText.Text =
                    "밝기 영상 이름에는 _REF, 깊이 영상 이름에는 _RGN이 들어 있어야 합니다. REF가 여러 장이면 번호가 가장 작은 것을 씁니다.\n" +
                    "(예: 1_REF.bmp + 9_RGN.png, input_REF.bmp + input_RGN.bmp)";
                SurfaceSettingsButton.Content = "내경 검사 설정 열기";
                SurfaceSettingsHelpText.Text =
                    "들뜸·가니쉬 ROI와 감도는 내경 검사 프로그램 화면에서 합니다. 그 창을 닫으면 설정(ini)이 바뀐 경우 검사 서버를 다시 시작해 새 설정을 적용합니다.";
                SurfaceWorkFolderText.Text =
                    "마지막 검사 영상(input_REF / input_RGN)과 결과: " +
                    Path.Combine(Path.GetDirectoryName(InternalSurfaceInspectService.ExePath) ?? string.Empty, "Work");
            }
            else
            {
                SurfaceTitleText.Text = "SIDE 표면 검사 (SurfaceInspect)";
                SurfaceIntroText.Text = "SIDE는 외부 표면 검사 프로그램으로 판정합니다. Mask/Global/Local(JSON)은 사용하지 않습니다.";
                SurfaceHelpText.Text =
                    "• 촬영: [촬영] → [검사]\n" +
                    "• 저장 이미지 한 장: [이미지 불러오기] → RG2 또는 IN2 파일 하나 선택 → 짝 파일을 찾아 바로 검사\n" +
                    "• 여러 장: 아래 [목록 불러오기] → 폴더 선택 → 목록에서 고르거나 [처음부터 연속 검사]";
                SurfaceNamingText.Text =
                    "밝기 영상 이름에는 RG2, 깊이 영상 이름에는 IN2가 들어 있어야 합니다.\n" +
                    "(예: 4_RG2.png + 4_IN2.png, intensity_RG2.png + depth_IN2.png)";
                SurfaceSettingsButton.Content = "표면 검사 설정 열기";
                SurfaceSettingsHelpText.Text =
                    "감도·ROI·기준 모델 학습은 표면 검사 프로그램 화면에서 합니다. '설정 저장' 후 그 창을 닫으면 검사 서버를 다시 시작해 새 설정을 적용합니다.";
                SurfaceWorkFolderText.Text =
                    "마지막 검사 영상(intensity_RG2 / depth_IN2)과 결과: " +
                    Path.Combine(Path.GetDirectoryName(SurfaceInspectService.ExePath) ?? string.Empty, "Work");
            }

            SimulationSurfacePairCheckBox.IsChecked = isSurface;
            RunSelectedButton.ToolTip = isSurface
                ? (isInternal ? "내경은 [전체검사]와 같이 내경 검사를 실행합니다." : "SIDE는 [전체검사]와 같이 표면 검사를 실행합니다.")
                : null;

            // 종류가 바뀌면 이전 목록(UV 이미지 / RG2 이미지)이 맞지 않으므로 비운다
            if (changed && _simulationItems.Count > 0 && !_isSimulationRunning)
            {
                _simulationItems.Clear();
                UpdateSimulationSummary();
                AddLog("시퀀스 종류가 바뀌어 시뮬레이션 목록을 비웠습니다. 다시 불러오세요.");
            }
        }

        //2026-11-28 변경: 입력 영상 형식(BMP/PNG) 선택은 없앰 (입력 BMP, 결과 JPG 고정). 상면/하면 라디오 초기화용 플래그만 남김
        private bool _isInitializingSurfaceFormat;

        //2026-11-28 추가: AUTO 대기 알림 시간(분) 저장
        private void AutoIdleMinutesTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AutoIdleMinutesTextBox_Apply(sender, e);
            }
        }

        private void AutoIdleMinutesTextBox_Apply(object sender, RoutedEventArgs e)
        {
            int minutes;
            if (!int.TryParse(AutoIdleMinutesTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                minutes < 0 || minutes > AutoIdleSetting.MaxMinutes)
            {
                AutoIdleMinutesTextBox.Text = AutoIdleSetting.Minutes.ToString(CultureInfo.InvariantCulture);
                AddLog("AUTO 대기 알림 시간은 0~" + AutoIdleSetting.MaxMinutes + "분으로 입력하세요.");
                return;
            }

            if (minutes == AutoIdleSetting.Minutes)
            {
                return;
            }

            AutoIdleSetting.Minutes = minutes;
            AddLog(minutes == 0
                ? "AUTO 대기 알림을 껐습니다."
                : "AUTO 대기 알림 시간을 " + minutes + "분으로 바꿨습니다.");
        }

        //2026-11-28 추가: 내경 검사 상면/하면 선택 → 설정 파일(Config\internal_surface.txt)에 보관, 다음 검사부터 적용
        private void InternalSurfaceRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_isInitializingSurfaceFormat)
            {
                return;
            }

            InspectSurface surface = ReferenceEquals(sender, InternalSurfaceTopRadio)
                ? InspectSurface.Top
                : ReferenceEquals(sender, InternalSurfaceBottomRadio) ? InspectSurface.Bottom : InspectSurface.Default;
            if (InternalSurfaceInspectService.Surface == surface)
            {
                return;
            }

            InternalSurfaceInspectService.Surface = surface;
            AddLog("내경 검사 면을 '" + InternalSurfaceInspectService.SurfaceName(surface) + "'(으)로 바꿨습니다. 다음 검사부터 적용됩니다.");
        }

        //2026-11-24 추가: 표면 검사 설정 화면 열기 → 닫힐 때 설정이 바뀌었으면 검사 서버 재시작
        //2026-11-28 변경: 내경 시퀀스면 내경 검사 프로그램의 설정 화면을 열고 내경 검사 서버를 재시작한다
        private Process _surfaceEditorProcess;

        private async void SurfaceSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_surfaceEditorProcess != null && !_surfaceEditorProcess.HasExited)
            {
                ShowMessage("표면 검사 설정 창이 이미 열려 있습니다.", MessageBoxImage.Information);
                return;
            }

            string stampBefore;   //2026-11-24 변경: 설정 내용으로 비교
            bool editInternal = _isInternalSequence;
            Func<string> getStamp = editInternal
                ? (Func<string>)InternalSurfaceInspectService.GetSettingsStamp
                : SurfaceInspectService.GetSettingsStamp;
            Func<Task<bool>> restart = editInternal
                ? (Func<Task<bool>>)InternalSurfaceInspectService.RestartAsync
                : SurfaceInspectService.RestartAsync;
            Func<string> lastError = () => editInternal ? InternalSurfaceInspectService.LastError : SurfaceInspectService.LastError;
            string buttonText = editInternal ? "내경 검사 설정 열기" : "표면 검사 설정 열기";
            try
            {
                stampBefore = getStamp();
                _surfaceEditorProcess = editInternal
                    ? InternalSurfaceInspectService.OpenSettingsEditor()
                    : SurfaceInspectService.OpenSettingsEditor();
            }
            catch (Exception ex)
            {
                AddLog("표면 검사 설정 창을 열지 못했습니다: " + ex.Message);
                ShowMessage("표면 검사 설정 창을 열지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
                return;
            }

            if (_surfaceEditorProcess == null)
            {
                return;
            }

            SurfaceSettingsButton.IsEnabled = false;
            SurfaceSettingsButton.Content = "설정 창 사용 중...";
            AddLog("표면 검사 설정 창을 열었습니다. 설정 저장 후 창을 닫으면 새 설정을 적용합니다.");
            try
            {
                Process editor = _surfaceEditorProcess;
                await Task.Run(() => editor.WaitForExit());
                if (_isClosing)
                {
                    return;
                }

                if (string.Equals(getStamp(), stampBefore, StringComparison.Ordinal))
                {
                    AddLog("표면 검사 설정 창을 닫았습니다 (바뀐 설정 없음).");
                    return;
                }

                AddLog("표면 검사 설정이 바뀌어 검사 서버를 다시 시작합니다...");
                SurfaceSettingsButton.Content = "서버 재시작 중...";
                BeginWaitCursor();
                bool ready;
                try
                {
                    ready = await restart();
                }
                finally
                {
                    EndWaitCursor();
                }

                if (_isClosing)
                {
                    return;
                }

                if (ready)
                {
                    AddLog("검사 서버를 다시 시작했습니다. 새 설정으로 검사합니다.");
                }
                else
                {
                    AddLog("검사 서버 재시작 실패: " + lastError());
                    ShowMessage(
                        "검사 서버를 다시 시작하지 못했습니다. 다음 검사 때 다시 시도합니다.\n" +
                        lastError(),
                        MessageBoxImage.Warning);
                }
            }
            finally
            {
                _surfaceEditorProcess = null;
                if (!_isClosing)
                {
                    SurfaceSettingsButton.IsEnabled = true;
                    SurfaceSettingsButton.Content = buttonText;
                }
            }
        }

        private void ApplyToSimilarSequencesButton_Click(object sender, RoutedEventArgs e)
        {
            SequenceConfig sourceSequence = SequenceListBox.SelectedItem as SequenceConfig;
            if (sourceSequence == null)
            {
                ShowMessage("전체 적용할 시퀀스를 선택하세요.", MessageBoxImage.Information);
                return;
            }

            if (_modelNo <= 0)
            {
                string message = "모델 번호를 확인할 수 없어 시퀀스 폴더를 찾을 수 없습니다.";
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
                return;
            }

            Match nameMatch = NumberedSequenceNamePattern.Match(sourceSequence.Name ?? string.Empty);
            if (!nameMatch.Success)
            {
                string message = "시퀀스 이름에서 번호 패턴(#숫자)을 찾을 수 없습니다: " +
                    sourceSequence.Name;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Information);
                return;
            }

            List<SequenceConfig> targetSequences = (_configuration.Sequences ??
                    new List<SequenceConfig>())
                .Where(sequence =>
                {
                    if (sequence == null ||
                        string.Equals(sequence.Name, sourceSequence.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    Match targetMatch = NumberedSequenceNamePattern.Match(sequence.Name ?? string.Empty);
                    return targetMatch.Success &&
                        string.Equals(
                            targetMatch.Groups["prefix"].Value,
                            nameMatch.Groups["prefix"].Value,
                            StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(
                            targetMatch.Groups["suffix"].Value,
                            nameMatch.Groups["suffix"].Value,
                            StringComparison.OrdinalIgnoreCase);
                })
                .GroupBy(sequence => sequence.Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();

            if (targetSequences.Count == 0)
            {
                ShowMessage("이름이 유사한 대상 시퀀스를 찾을 수 없습니다.", MessageBoxImage.Information);
                return;
            }

            string modelDirectory = Path.Combine(
                _workDir,
                "Model",
                _modelNo.ToString(CultureInfo.InvariantCulture));
            string sourceDirectory = Path.GetFullPath(
                Path.Combine(modelDirectory, sourceSequence.Name));
            if (!Directory.Exists(sourceDirectory))
            {
                string message = "복사할 원본 폴더가 없습니다: " + sourceDirectory;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
                return;
            }

            List<string> targetDirectories = targetSequences
                .Select(sequence => Path.GetFullPath(Path.Combine(modelDirectory, sequence.Name)))
                .Where(path => !string.Equals(
                    path,
                    sourceDirectory,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
            var targetSequenceByDirectory = new Dictionary<string, SequenceConfig>(
                StringComparer.OrdinalIgnoreCase);
            foreach (SequenceConfig targetSequence in targetSequences)
            {
                string targetPath = Path.GetFullPath(
                    Path.Combine(modelDirectory, targetSequence.Name));
                if (!string.Equals(targetPath, sourceDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    targetSequenceByDirectory[targetPath] = targetSequence;
                }
            }

            string confirmation = "다음 대상 폴더에 파일을 복사합니다.\n" +
                "대상에 같은 이름의 파일이 있으면 덮어씁니다.\n\n" +
                string.Join("\n", targetDirectories) +
                "\n\n계속하시겠습니까?";
            if (MessageBox.Show(
                    this,
                    confirmation,
                    "전체 적용 확인",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                AddLog("전체 적용을 취소했습니다: " + sourceSequence.Name);
                return;
            }

            BeginWaitCursor();
            try
            {
                int succeededCount = 0;
                var reloadFailedNames = new List<string>();
                foreach (string targetDirectory in targetDirectories)
                {
                    try
                    {
                        int copiedFileCount = CopyDirectoryFiles(sourceDirectory, targetDirectory);
                        succeededCount++;
                        AddLog($"전체 적용 완료 ({copiedFileCount}개 파일): {sourceDirectory} -> {targetDirectory}");

                        SequenceConfig copiedSequence;
                        if (targetSequenceByDirectory.TryGetValue(targetDirectory, out copiedSequence))
                        {
                            try
                            {
                                ReloadSequenceAfterApply(copiedSequence);
                                AddLog("전체 적용 후 다시 로드했습니다: " + copiedSequence.Name);
                            }
                            catch (Exception reloadException)
                            {
                                reloadFailedNames.Add(copiedSequence.Name);
                                AddLog($"전체 적용 후 다시 로드 실패 ({copiedSequence.Name}): {reloadException.Message}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AddLog($"전체 적용 실패 ({targetDirectory}): {ex.Message}");
                    }
                }

                int failedCount = targetDirectories.Count - succeededCount;
                if (reloadFailedNames.Count > 0)
                {
                    ShowMessage(
                        "파일은 복사했지만 다음 시퀀스를 다시 로드하지 못했습니다. " +
                        "프로그램을 재시작하면 반영됩니다.\n" +
                        string.Join("\n", reloadFailedNames),
                        MessageBoxImage.Warning);
                }
                else if (failedCount == 0)
                {
                    ShowMessage(
                        $"전체 적용이 완료되었습니다. 대상 폴더 {succeededCount}개에 복사했습니다.",
                        MessageBoxImage.Information);
                }
                else
                {
                    ShowMessage(
                        $"전체 적용이 일부 실패했습니다. 성공: {succeededCount}개, 실패: {failedCount}개. 자세한 내용은 로그를 확인하세요.",
                        MessageBoxImage.Warning);
                }
            }
            finally
            {
                EndWaitCursor();
            }
        }

        /// <summary>
        /// 전체 적용으로 파일이 덮어써진 시퀀스의 ToolBlock/Process를 즉시 다시 로드한다.
        /// </summary>
        private void ReloadSequenceAfterApply(SequenceConfig sequence)
        {
            var resolver = new ProcessPathResolver(
                sequence.Path,
                CreatePathContext(sequence));
            if (resolver.IsVisionPro
                ? !App.IsDevelopmentComponentEnabled(DevelopmentMode.Cognex)
                : !App.IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim))
            {
                return;
            }

            InspectionManager manager =
                App.GetInspectionManager(_configuration.Sequences, sequence);
            App.ReloadToolBlock(sequence, resolver);
            App.ReloadProcesses(sequence, resolver);
            manager.Configure(resolver, sequence.Name, true);
        }

        private static int CopyDirectoryFiles(string sourceDirectory, string targetDirectory)
        {
            string sourceRoot = sourceDirectory.TrimEnd(Path.DirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            int copiedFileCount = 0;
            foreach (string sourceFile in Directory.GetFiles(
                sourceDirectory,
                "*",
                SearchOption.AllDirectories))
            {
                string relativePath = sourceFile.Substring(sourceRoot.Length);
                string targetFile = Path.Combine(targetDirectory, relativePath);
                string targetFileDirectory = Path.GetDirectoryName(targetFile);
                Directory.CreateDirectory(targetFileDirectory);
                File.Copy(sourceFile, targetFile, true);
                copiedFileCount++;
            }

            return copiedFileCount;
        }

        private void CreateInspectionManager(
            SequenceConfig sequence,
            ProcessPathResolver pathResolver,
            bool forceReload = false)
        {
            if (pathResolver.IsVisionPro
                ? !App.IsDevelopmentComponentEnabled(DevelopmentMode.Cognex)
                : !(App.IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim) ||
                    App.IsDevelopmentComponentEnabled(DevelopmentMode.Surface)))   //2026-11-24 변경: SIDE는 표면 검사로도 가능
            {
                return;
            }

            InspectionManager manager =
                App.GetInspectionManager(_configuration.Sequences, sequence);
            if (forceReload)
            {
                App.ReloadToolBlock(sequence, pathResolver);
                App.ReloadProcesses(sequence, pathResolver);
            }

            manager.Configure(pathResolver, sequence.Name, forceReload);
            if (_inspectionInputImages != null)
            {
                App.SetInspectionManagerInputImage(manager, _inspectionInputImages);
            }

            _inspectionManager = manager;
        }

        private void ClearInspectionManagerReference()
        {
            _inspectionManager = null;
        }

        private void RefreshInspectionManagerForCurrentSequence(bool forceReload = false)
        {
            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            if (sequence == null)
            {
                _inspectionManager = null;
                return;
            }

            var resolver = new ProcessPathResolver(
                sequence.Path,
                CreatePathContext(sequence));
            CreateInspectionManager(sequence, resolver, forceReload);
        }

        private void InitializeRecordDisplay()
        {
            if (!RecordDisplayHost.IsLoaded || !RecordDisplayHost.IsVisible)
            {
                return;
            }

            RecordDisplayHost.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(() =>
                {
                    if (_isClosing || !RecordDisplayHost.IsVisible)
                    {
                        return;
                    }

                    try
                    {
                        RecordDisplay.CreateControl();
                        RecordDisplay.HorizontalScrollBar = false;
                        RecordDisplay.VerticalScrollBar = false;
                        RecordDisplay.Record = null;
                        RecordDisplay.Image = _inspectionInputImages?.ToCognexImage();
                        RecordDisplay.Fit();
                    }
                    catch (Exception ex)
                    {
                        AddLog("RecordDisplay 초기화 실패: " + ex.Message);
                        ShowMessage("RecordDisplay를 초기화하지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
                    }
                }));
        }

        private void UpdateDisplayVisibility(string processPath)
        {
            bool useRecordDisplay = !string.IsNullOrWhiteSpace(processPath) &&
                processPath.IndexOf(".vpp", StringComparison.OrdinalIgnoreCase) >= 0;
            RecordDisplayHost.Visibility = useRecordDisplay ? Visibility.Visible : Visibility.Collapsed;
            ImageDisplay.Visibility = useRecordDisplay ? Visibility.Collapsed : Visibility.Visible;
            InitializeRecordDisplay();
        }

        private void ProcessPathListBox_SelectionChanged(
            object sender,
            SelectionChangedEventArgs e)
        {
            if (_isInspectionRunning || _isUpdatingProcessSelection)
            {
                return;
            }

            var selectedListBox = sender as ListBox;
            if (selectedListBox == null)
            {
                return;
            }

            _isUpdatingProcessSelection = true;
            try
            {
                if (selectedListBox != MaskListBox)
                {
                    MaskListBox.SelectedIndex = -1;
                }

                if (selectedListBox != GlobalListBox)
                {
                    GlobalListBox.SelectedIndex = -1;
                }

                if (selectedListBox != LocalListBox)
                {
                    LocalListBox.SelectedIndex = -1;
                }
            }
            finally
            {
                _isUpdatingProcessSelection = false;
            }

            var selectedPath = selectedListBox.SelectedItem as SetupProcessPathItem;
            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            UpdateDisplayVisibility(selectedPath?.ProcessPath.Path ?? sequence?.Path);
        }

        private ProcessPathContext CreatePathContext(SequenceConfig sequence)
        {
            return new ProcessPathContext
            {
                ModelName = _modelName,
                ModelNo = _modelNo > 0 ? (int?)_modelNo : null,
                StepNo = sequence.Index,
                StepName = sequence.Name,
                WorkDir = _workDir
            };
        }

        private static string GetExecutableDirectory()
        {
            using (Process currentProcess = Process.GetCurrentProcess())
            {
                string executablePath = currentProcess.MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    throw new InvalidOperationException("실행 파일 경로를 확인할 수 없습니다.");
                }

                return Path.GetDirectoryName(executablePath);
            }
        }

        private static void AddResolvedPaths(
            ObservableCollection<SetupProcessPathItem> destination,
            IReadOnlyList<ResolvedProcessPath> paths)
        {
            foreach (ResolvedProcessPath path in paths)
            {
                destination.Add(new SetupProcessPathItem(path));
            }
        }

        private void ProcessPathListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_isInspectionRunning)
            {
                e.Handled = true;
                return;
            }

            var listBox = sender as ListBox;
            var selectedPath = listBox?.SelectedItem as SetupProcessPathItem;
            var processPath = selectedPath?.ProcessPath;
            if (processPath == null || string.IsNullOrWhiteSpace(processPath.Path))
            {
                return;
            }

            e.Handled = true;
            if (!EnsureProcessFileExists(selectedPath))
            {
                return;
            }

            if (string.Equals(
                Path.GetExtension(processPath.Path),
                ".vpp",
                StringComparison.OrdinalIgnoreCase))
            {
                //2026-11-23 변경: 더블클릭 = UV 세팅 창, Shift + 더블클릭 = 기존 VPP 편집 창 (원래: 항상 VPP 편집 창)
                if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                {
                    ShowToolblockEdit(processPath.Path);
                }
                else
                {
                    ShowUvSetting();
                }

                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                OpenToolEditor(processPath.Path, selectedPath);
                return;
            }

            string openStage = "Check process file";
            DSDMProcessing processEditor = null;
            string errorMessage = null;
            try
            {
                if (!File.Exists(processPath.Path))
                {
                    throw new FileNotFoundException("Process 설정 파일을 찾을 수 없습니다.", processPath.Path);
                }

                ClearInspectionManagerReference();
                openStage = "Create DSDMProcessing";

                bool isInspectionProcess =
                    processPath.Group == ProcessPathGroup.Global ||
                    processPath.Group == ProcessPathGroup.Local;
                ulong size = 0;
                var images = CreateProcessImages();

                processEditor = new DSDMProcessing(false, false);

                openStage = "DLLInitFromPath";
                processEditor.DLLInitFromPath(
                    (int)processPath.Group,
                    processPath.Index,
                    processPath.Path);
                openStage = "SetImage";
                processEditor.SetImage(images);
                processEditor.MemoryOptimize();
                processEditor.GetProcessCudaMemory(out size);

                processEditor.Owner = this;
                processEditor.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                processEditor.WindowState = WindowState.Maximized;
                AddLog("Process 편집창을 열었습니다: " + processPath);
                openStage = "ShowDialog";
                processEditor.ShowDialog();
            }
            catch (Exception ex)
            {
                errorMessage = $"Process Open Error ({openStage}) : {ex.Message}";
            }
            finally
            {
                if (processEditor != null)
                {
                    processEditor.DeleteMemory();
                    processEditor = null;
                }

                RefreshInspectionManagerAfterEditor();
            }

            if (errorMessage != null)
            {
                AddLog(errorMessage);
                ShowMessage(errorMessage, MessageBoxImage.Error);
            }
        }

        //2026-11-23 추가: UV 세팅 창 열기
        private void ShowUvSetting()
        {
            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            if (sequence == null)
            {
                return;
            }

            if (UvVisionHeader.FindDisplay(sequence.Name) < 0)
            {
                string message = "UV 툴이 등록되지 않은 시퀀스입니다. Cognex 사용 모드로 실행했는지 확인하세요: " + sequence.Name;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Warning);
                return;
            }

            try
            {
                Cognex.VisionPro.ICogImage image =
                    _inspectionInputImages != null && _inspectionInputImages.Count > 0
                        ? _inspectionInputImages.ToCognexImage()
                        : null;
                var window = new UvSettingWindow(image, sequence.Name) { Owner = this };
                window.ShowDialog();
                if (window.IsSaved)
                {
                    AddLog("UV 설정을 저장했습니다. 이후 검사는 저장한 설정으로 진행합니다.");
                }
            }
            catch (Exception ex)
            {
                string message = "UV 세팅 창을 열지 못했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
            }
        }

        private void ShowToolblockEdit(string processPath)
        {
            if (!File.Exists(processPath))
            {
                string message = "툴 편집창을 열지 못했습니다. Process 파일이 존재하지 않습니다: " + processPath;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
                return;
            }

            try
            {
                object loaded = Cognex.VisionPro.CogSerializer.LoadObjectFromFile(processPath);
                var toolBlock = loaded as Cognex.VisionPro.ToolBlock.CogToolBlock;
                if (toolBlock == null)
                {
                    (loaded as IDisposable)?.Dispose();
                    throw new InvalidOperationException(
                        "Process 파일이 CogToolBlock이 아닙니다: " + processPath);
                }

                using (toolBlock)
                {
                    if (_inspectionInputImages != null && _inspectionInputImages.Count > 0)
                    {
                        toolBlock.Inputs["InputImage"].Value = _inspectionInputImages.ToCognexImage();
                        toolBlock.Run();
                    }

                    using (Forms.Form form = new Forms.Form())
                    {
                        var edit = new Cognex.VisionPro.ToolBlock.CogToolBlockEditV2
                        {
                            Name = "ToolBlockEdit",
                            Dock = Forms.DockStyle.Fill,
                            Subject = toolBlock
                        };
                        var button = new Forms.Button
                        {
                            Text = "저장",
                            DialogResult = Forms.DialogResult.OK,
                            Dock = Forms.DockStyle.Bottom,
                            Height = 80
                        };

                        form.Controls.Add(edit);
                        form.Controls.Add(button);
                        form.WindowState = Forms.FormWindowState.Maximized;

                        if (form.ShowDialog() == Forms.DialogResult.OK)
                        {
                            Cognex.VisionPro.CogSerializer.SaveObjectToFile(toolBlock, processPath);
                            AddLog("툴 설정을 저장했습니다: " + processPath);
                            ClearInspectionManagerReference();
                            RefreshInspectionManagerForCurrentSequence(forceReload: true);
                            AddLog("저장된 ToolBlock을 다시 로드했습니다: " + processPath);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                string message = "ToolBlock 편집 또는 저장 후 검사기 갱신에 실패했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
            }
        }

        private void OpenToolEditor(string processPath, SetupProcessPathItem pathItem)
        {
            try
            {
                ClearInspectionManagerReference();
                var editor = new ToolEditWindow(processPath)
                {
                    Owner = this
                };
                if (editor.ShowDialog() == true)
                {
                    pathItem.RefreshExists();
                    AddLog("툴 설정을 저장했습니다: " + processPath);
                }
            }
            catch (Exception ex)
            {
                string message = "툴 편집창을 열지 못했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
            }
            finally
            {
                RefreshInspectionManagerAfterEditor();
            }
        }

        private void RefreshInspectionManagerAfterEditor()
        {
            if (_isClosing)
            {
                return;
            }

            try
            {
                RefreshInspectionManagerForCurrentSequence(forceReload: true);
            }
            catch (Exception ex)
            {
                string message = "검사기를 다시 준비하지 못했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
            }
        }

        private bool EnsureProcessFileExists(SetupProcessPathItem pathItem)
        {
            pathItem.RefreshExists();
            if (pathItem.Exists)
            {
                return true;
            }

            string targetDirectory = Path.GetDirectoryName(pathItem.ProcessPath.Path);
            var dialog = new OpenFileDialog
            {
                Title = "누락된 Process 파일을 선택하세요.",
                Filter = "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*",
                CheckFileExists = true,
                CheckPathExists = true,
                Multiselect = false,
                InitialDirectory = Directory.Exists(targetDirectory) ? targetDirectory : _workDir,
                FileName = Path.GetFileName(pathItem.ProcessPath.Path)
            };

            if (dialog.ShowDialog(this) != true)
            {
                return false;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(targetDirectory))
                {
                    throw new InvalidOperationException("Process 파일의 대상 폴더를 확인할 수 없습니다.");
                }

                Directory.CreateDirectory(targetDirectory);
                File.Copy(dialog.FileName, pathItem.ProcessPath.Path, false);
                pathItem.RefreshExists();
                AddLog($"누락된 Process 파일을 복사했습니다: {dialog.FileName} -> {pathItem.ProcessPath.Path}");
                return true;
            }
            catch (Exception ex)
            {
                pathItem.RefreshExists();
                string message = "Process 파일을 복사하지 못했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
                return false;
            }
        }

        private static string AppendCleanupError(string errorMessage, Exception exception)
        {
            string cleanupError = "Process 메모리 정리 실패: " + exception.Message;
            return string.IsNullOrEmpty(errorMessage)
                ? cleanupError
                : errorMessage + "\n" + cleanupError;
        }

        private List<ImageFormat> CreateProcessImages()
        {
            ImageCollection images = ImageDisplay.Source;
            if (images == null)
            {
                return new List<ImageFormat>();
            }

            return images.ToImageFormatList();
        }

        private async void CaptureButton_Click(object sender, RoutedEventArgs e)
        {
            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            if (sequence == null)
            {
                ShowMessage("촬영할 시퀀스를 선택하세요.", MessageBoxImage.Information);
                return;
            }

            BeginWaitCursor();
            CaptureButton.IsEnabled = false;
            try
            {
                if (_grabber == null)
                {
                    throw new InvalidOperationException(
                        "개발 모드에서 Camera가 비활성화되어 촬영할 수 없습니다.");
                }

                _grabber.Configure(sequence.CameraIndex, 0);
                bool useExternalLight = sequence.ExternalLightIndex > 0 &&
                    App.IsDevelopmentComponentEnabled(DevelopmentMode.Light);
                if (useExternalLight && _lightController == null)
                {
                    throw new InvalidOperationException(
                        $"시퀀스 '{sequence.Name}'에서 외부 조명 ID " +
                        $"{sequence.ExternalLightIndex}를 사용하지만 조명 controller가 등록되어 있지 않습니다.");
                }

                if (useExternalLight &&
                    (sequence.ExternalLightBrightness < 0 ||
                     sequence.ExternalLightBrightness > 100))
                {
                    throw new InvalidOperationException(
                        $"시퀀스 '{sequence.Name}'의 조명 밝기는 0~100 범위여야 합니다.");
                }

                ImageCollection images = null;
                bool turnOffRequired = false;
                Exception captureException = null;
                try
                {
                    if (useExternalLight)
                    {
                        turnOffRequired = true;
                        _lightController.SetBrightness(sequence.ExternalLightBrightness);
                        _lightController.On();
                        await Task.Delay(100);
                    }

                    images = await Task.Run(() => _grabber.Grab());
                }
                catch (Exception exception)
                {
                    captureException = exception;
                }

                Exception lightOffException = null;
                if (turnOffRequired)
                {
                    try
                    {
                        _lightController.Off();
                    }
                    catch (Exception exception)
                    {
                        lightOffException = exception;
                    }
                }

                if (captureException != null)
                {
                    images?.Dispose();
                    if (lightOffException != null)
                    {
                        throw new AggregateException(
                            $"시퀀스 '{sequence.Name}' 촬영 및 조명 종료에 실패했습니다.",
                            captureException,
                            lightOffException);
                    }

                    ExceptionDispatchInfo.Capture(captureException).Throw();
                }

                if (lightOffException != null)
                {
                    images?.Dispose();
                    throw new InvalidOperationException(
                        $"시퀀스 '{sequence.Name}' 촬영 후 외부 조명을 끄지 못했습니다.",
                        lightOffException);
                }

                if (images == null)
                {
                    throw new InvalidOperationException(
                        $"시퀀스 '{sequence.Name}'의 Grabber가 이미지 결과를 반환하지 않았습니다.");
                }

                if (_isClosing)
                {
                    images.Dispose();
                    return;
                }

                SetInspectionInputImagesAndDisplay(images);
                AddLog("촬영 완료: " + sequence.Name);
            }
            catch (Exception ex)
            {
                AddLog("촬영 실패: " + ex.Message);
                ShowMessage("촬영에 실패했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }
            finally
            {
                EndWaitCursor();
                if (!_isClosing)
                {
                    CaptureButton.IsEnabled = true;
                }
            }
        }

        // ---------- 시뮬레이션: 이미지 목록을 불러와 하나씩 넘기며 검사 ----------

        private sealed class SimulationImageItem : INotifyPropertyChanged
        {
            private string _result = "-";

            public SimulationImageItem(string path, string displayName)
            {
                Path = path;
                DisplayName = displayName;
            }

            public string Path { get; }
            public string DisplayName { get; }

            public string Result
            {
                get => _result;
                set
                {
                    if (_result == value)
                    {
                        return;
                    }

                    _result = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Result)));
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }

        private readonly ObservableCollection<SimulationImageItem> _simulationItems =
            new ObservableCollection<SimulationImageItem>();
        private bool _isSimulationSelecting;
        private bool _isSimulationRunning;
        private bool _simulationStopRequested;

        private void SimulationLoadListButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isSimulationRunning || _isInspectionRunning)
            {
                return;
            }

            string folder = SelectImageFolder("시뮬레이션 이미지가 있는 폴더를 선택하세요.");
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            string filter = string.IsNullOrWhiteSpace(SimulationFilterTextBox.Text)
                ? "*"
                : SimulationFilterTextBox.Text.Trim();
            SearchOption option = SimulationIncludeSubfoldersCheckBox.IsChecked == true
                ? SearchOption.AllDirectories
                : SearchOption.TopDirectoryOnly;

            BeginWaitCursor();
            try
            {
                bool surfacePair = SimulationSurfacePairCheckBox.IsChecked == true;
                List<string> files = Directory
                    .EnumerateFiles(folder, filter, option)
                    .Where(IsImageFile)
                    //2026-11-24 추가: SIDE 표면 검사 모드는 IN2 짝이 있는 RG2 파일만 목록에 올린다
                    .Where(path => !surfacePair || TryGetSurfaceDepthPath(path) != null)
                    //2026-11-28 추가: 내경은 한 폴더에 REF가 여러 장(1_REF, 8_REF)이라 검사에 쓰는 REF(번호가 가장 작은 것)만 올린다
                    .Where(path => !surfacePair || !_isInternalSequence || IsPreferredInternalRef(path))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                _simulationItems.Clear();
                foreach (string file in files)
                {
                    string relative = file.Length > folder.Length
                        ? file.Substring(folder.Length).TrimStart('\\', '/')
                        : Path.GetFileName(file);
                    _simulationItems.Add(new SimulationImageItem(file, relative));
                }

                if (SimulationListBox.ItemsSource == null)
                {
                    SimulationListBox.ItemsSource = _simulationItems;
                }

                _currentImageFolder = folder;
                UpdateSimulationSummary();
                AddLog($"시뮬레이션 이미지 {files.Count}개를 불러왔습니다: {folder} (필터 {filter})");
                if (files.Count == 0)
                {
                    ShowMessage("조건에 맞는 이미지가 없습니다.", MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                AddLog("시뮬레이션 목록 불러오기 실패: " + ex.Message);
                ShowMessage("이미지 목록을 불러오지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }
            finally
            {
                EndWaitCursor();
            }

            if (_simulationItems.Count > 0)
            {
                // 첫 이미지를 선택하면 SelectionChanged에서 불러오기(와 자동 검사)가 실행된다.
                SimulationListBox.SelectedIndex = 0;
            }
        }

        private async void SimulationListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSimulationSelecting || _isSimulationRunning)
            {
                return;
            }

            var item = SimulationListBox.SelectedItem as SimulationImageItem;
            if (item == null)
            {
                return;
            }

            SimulationListBox.ScrollIntoView(item);
            await LoadAndInspectSimulationItemAsync(item, SimulationAutoInspectCheckBox.IsChecked == true);
        }

        private void SimulationPrevButton_Click(object sender, RoutedEventArgs e)
        {
            MoveSimulationSelection(-1);
        }

        private void SimulationNextButton_Click(object sender, RoutedEventArgs e)
        {
            MoveSimulationSelection(1);
        }

        private void MoveSimulationSelection(int offset)
        {
            if (_isSimulationRunning || _isInspectionRunning || _simulationItems.Count == 0)
            {
                return;
            }

            int index = SimulationListBox.SelectedIndex < 0 ? 0 : SimulationListBox.SelectedIndex + offset;
            if (index < 0 || index >= _simulationItems.Count)
            {
                return;
            }

            SimulationListBox.SelectedIndex = index;
        }

        private async void SimulationRunAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isSimulationRunning)
            {
                _simulationStopRequested = true;
                SimulationRunAllButton.Content = "멈추는 중...";
                return;
            }

            if (_isInspectionRunning || _simulationItems.Count == 0)
            {
                return;
            }

            if (!(SequenceListBox.SelectedItem is SequenceConfig))
            {
                ShowMessage("검사할 시퀀스를 선택하세요.", MessageBoxImage.Information);
                return;
            }

            _isSimulationRunning = true;
            _simulationStopRequested = false;
            SimulationRunAllButton.Content = "연속 검사 중지";
            SimulationPrevButton.IsEnabled = false;
            SimulationNextButton.IsEnabled = false;
            foreach (SimulationImageItem item in _simulationItems)
            {
                item.Result = "-";
            }
            UpdateSimulationSummary();
            AddLog($"연속 검사 시작: {_simulationItems.Count}개");

            try
            {
                for (int i = 0; i < _simulationItems.Count; i++)
                {
                    if (_simulationStopRequested || _isClosing)
                    {
                        AddLog("연속 검사를 중지했습니다.");
                        break;
                    }

                    SimulationImageItem item = _simulationItems[i];
                    _isSimulationSelecting = true;
                    SimulationListBox.SelectedIndex = i;
                    SimulationListBox.ScrollIntoView(item);
                    _isSimulationSelecting = false;

                    bool ok = await LoadAndInspectSimulationItemAsync(item, true);
                    if (!ok)
                    {
                        // 이미지/검사기 오류는 결과 '오류'로 남기고 다음 이미지로 진행한다.
                        continue;
                    }

                    // 화면이 갱신될 시간을 준다.
                    await Task.Delay(50);
                }
            }
            finally
            {
                _isSimulationSelecting = false;
                _isSimulationRunning = false;
                _simulationStopRequested = false;
                if (!_isClosing)
                {
                    SimulationRunAllButton.Content = "처음부터 연속 검사";
                    SimulationPrevButton.IsEnabled = true;
                    SimulationNextButton.IsEnabled = true;
                    UpdateSimulationSummary();
                    AddLog("연속 검사 종료: " + SimulationSummaryText.Text);
                }
            }
        }

        private async Task<bool> LoadAndInspectSimulationItemAsync(SimulationImageItem item, bool inspect)
        {
            if (_isInspectionRunning)
            {
                return false;
            }

            try
            {
                //2026-11-24 변경: SIDE 표면 검사 모드는 RG2 + IN2 두 장을 함께 불러온다
                string depthPath = SimulationSurfacePairCheckBox.IsChecked == true
                    ? TryGetSurfaceDepthPath(item.Path)
                    : null;
                ImageCollection images = depthPath != null
                    ? LoadSurfacePairImages(item.Path, depthPath, _isInternalSequence)
                    : LoadSingleSimulationImage(item.Path);
                SetInspectionInputImagesAndDisplay(images);
                AddLog("이미지 불러옴: " + item.DisplayName);
            }
            catch (Exception ex)
            {
                item.Result = "오류";
                UpdateSimulationSummary();
                AddLog($"이미지 불러오기 실패: {item.DisplayName} - {ex.Message}");
                return false;
            }

            if (!inspect)
            {
                return true;
            }

            // SetInspectionInputImagesAndDisplay가 예약한 RecordDisplay 초기화(Record = null)가
            // 검사 결과를 표시한 뒤에 실행되면 오버레이 그래픽이 지워진다. 검사 전에 먼저 처리되게 한다.
            await Dispatcher.InvokeAsync(
                () => { },
                System.Windows.Threading.DispatcherPriority.ContextIdle);

            SimulationListBox.IsEnabled = false;
            try
            {
                bool? passed = await RunInspectionAsync(false);
                item.Result = passed.HasValue ? (passed.Value ? "OK" : "NG") : "오류";
            }
            finally
            {
                if (!_isClosing)
                {
                    SimulationListBox.IsEnabled = true;
                    SimulationListBox.Focus();
                }
            }

            UpdateSimulationSummary();
            return item.Result != "오류";
        }

        private static ImageCollection LoadSingleSimulationImage(string file)
        {
            string fileName = Path.GetFileNameWithoutExtension(file);
            Match match = IndexedImageNamePattern.Match(fileName);
            int imageIndex = 1;
            string imageName = fileName;
            if (match.Success &&
                int.TryParse(
                    match.Groups["index"].Value,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int parsedIndex) &&
                parsedIndex > 0)
            {
                imageIndex = parsedIndex;
                imageName = match.Groups["name"].Value;
            }

            var images = new ImageCollection();
            try
            {
                using (Mat image = new Mat(file, ImreadModes.Unchanged))
                {
                    if (image.Empty())
                    {
                        throw new InvalidDataException("이미지를 읽을 수 없습니다: " + file);
                    }

                    images.Add(imageIndex, image, imageName);
                }

                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        //2026-11-24 추가: 4_RG2.png → 같은 폴더의 4_IN2.png (없으면 null)
        //2026-11-28 변경: 내경은 1_REF.bmp → 같은 폴더의 *_RGN
        private string TryGetSurfaceDepthPath(string intensityPath)
        {
            return _isInternalSequence
                ? TryGetSurfacePartnerPath(intensityPath, "_REF", "_RGN")
                : TryGetSurfacePartnerPath(intensityPath, "_RG2", "_IN2");
        }

        //2026-11-24 추가: 4_IN2.png → 같은 폴더의 4_RG2.png (없으면 null)
        //2026-11-28 변경: 내경은 9_RGN.png → 같은 폴더의 *_REF (여러 장이면 번호가 가장 작은 것)
        private string TryGetSurfaceIntensityPath(string depthPath)
        {
            return _isInternalSequence
                ? TryGetSurfacePartnerPath(depthPath, "_RGN", "_REF")
                : TryGetSurfacePartnerPath(depthPath, "_IN2", "_RG2");
        }

        //2026-11-28 추가: 이 REF가 폴더에서 검사에 쓰는 REF인지 (RGN 짝에서 거꾸로 찾은 REF와 같은지)
        private bool IsPreferredInternalRef(string refPath)
        {
            string rgn = TryGetSurfaceDepthPath(refPath);
            string preferred = rgn == null ? null : TryGetSurfaceIntensityPath(rgn);
            return preferred != null &&
                string.Equals(Path.GetFullPath(preferred), Path.GetFullPath(refPath), StringComparison.OrdinalIgnoreCase);
        }

        //2026-11-28 추가: 파일 이름 앞의 번호 (1_REF → 1). 번호가 없으면 int.MaxValue
        private static int LeadingNumber(string path)
        {
            string name = Path.GetFileName(path);
            int length = 0;
            while (length < name.Length && char.IsDigit(name[length]))
            {
                length++;
            }

            int value;
            return length > 0 && int.TryParse(name.Substring(0, length), out value) ? value : int.MaxValue;
        }

        private static string TryGetSurfacePartnerPath(string path, string fromToken, string toToken)
        {
            string fileName = Path.GetFileName(path);
            int tokenIndex = fileName.IndexOf(fromToken, StringComparison.OrdinalIgnoreCase);
            if (tokenIndex < 0)
            {
                return null;
            }

            string directory = Path.GetDirectoryName(path) ?? string.Empty;
            string partnerName = fileName.Substring(0, tokenIndex) + toToken + fileName.Substring(tokenIndex + fromToken.Length);
            string partnerPath = Path.Combine(directory, partnerName);
            if (File.Exists(partnerPath))
            {
                return partnerPath;
            }

            //2026-11-24 추가: 표면 검사 Work 폴더 형식 (intensity_RG2.png ↔ depth_IN2.png)
            //  같은 폴더에서 결과 파일(result_*)을 뺀 짝 토큰 파일이 하나뿐이면 그것을 짝으로 쓴다
            List<string> candidates = Directory
                .EnumerateFiles(directory)
                .Where(IsImageFile)
                .Where(candidate =>
                {
                    string name = Path.GetFileName(candidate);
                    return name.IndexOf(toToken, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        !name.StartsWith("result", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            //2026-11-28 추가: 내경 REF처럼 여러 장이면(1_REF, 8_REF) 번호가 가장 작은 것
            if (candidates.Count > 1 && string.Equals(toToken, "_REF", StringComparison.OrdinalIgnoreCase))
            {
                return candidates
                    .OrderBy(LeadingNumber)
                    .ThenBy(candidate => candidate, StringComparer.OrdinalIgnoreCase)
                    .First();
            }

            return candidates.Count == 1 ? candidates[0] : null;
        }

        //2026-11-24 추가: SIDE 수동 검사 - 이미지 한 장을 고르면 RG2/IN2 짝을 찾아 불러오고 바로 검사
        private async Task LoadSurfaceImageFileAndInspectAsync()
        {
            if (_isInspectionRunning || _isSimulationRunning)
            {
                return;
            }

            //2026-11-28 변경: 내경은 REF / RGN
            bool isInternal = _isInternalSequence;
            string primaryToken = isInternal ? "_REF" : "_RG2";
            string partnerToken = isInternal ? "_RGN" : "_IN2";
            string kindName = isInternal ? "내경 검사" : "표면 검사";
            var dialog = new OpenFileDialog
            {
                Title = isInternal
                    ? "내경 검사할 REF(밝기) 또는 RGN(깊이) 이미지를 하나 선택하세요. 짝 파일은 자동으로 찾습니다."
                    : "표면 검사할 RG2(밝기) 또는 IN2(깊이) 이미지를 하나 선택하세요. 짝 파일은 자동으로 찾습니다.",
                Filter = "이미지 파일 (*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff)|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff|모든 파일 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = Directory.Exists(_currentImageFolder) ? _currentImageFolder : _workDir
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            string selected = dialog.FileName;
            string selectedName = Path.GetFileName(selected);
            string intensityPath = null;
            string depthPath = null;
            if (selectedName.IndexOf(primaryToken, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                intensityPath = selected;
                depthPath = TryGetSurfaceDepthPath(selected);
            }
            else if (selectedName.IndexOf(partnerToken, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                depthPath = selected;
                intensityPath = TryGetSurfaceIntensityPath(selected);
            }

            if (intensityPath == null || depthPath == null)
            {
                string message =
                    kindName + "에는 밝기(" + primaryToken.TrimStart('_') + ")와 깊이(" + partnerToken.TrimStart('_') + ") 영상이 둘 다 필요합니다.\n" +
                    "선택한 파일: " + selectedName + "\n" +
                    "같은 폴더에서 짝 파일을 찾지 못했습니다. 이름에 " + primaryToken + " / " + partnerToken + "가 들어 있는지 확인하세요.";
                AddLog(kindName + " 이미지 짝 찾기 실패: " + selected);
                ShowMessage(message, MessageBoxImage.Warning);
                return;
            }

            BeginWaitCursor();
            try
            {
                ImageCollection images = LoadSurfacePairImages(intensityPath, depthPath, isInternal);
                SetInspectionInputImagesAndDisplay(images);
                _currentImageFolder = Path.GetDirectoryName(intensityPath);
                try
                {
                    SaveLastLoadedImageFolder(_currentImageFolder);
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException)
                {
                    AddLog("이미지 폴더 기본 위치를 저장하지 못했습니다: " + ex.Message);
                }

                AddLog($"{kindName} 이미지 불러옴: {Path.GetFileName(intensityPath)} + {Path.GetFileName(depthPath)}");
            }
            catch (Exception ex)
            {
                AddLog("이미지 불러오기 실패: " + ex.Message);
                ShowMessage("이미지를 불러오지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
                return;
            }
            finally
            {
                EndWaitCursor();
            }

            // RecordDisplay 초기화 예약이 검사 결과 표시 뒤에 실행되지 않도록 먼저 처리
            await Dispatcher.InvokeAsync(
                () => { },
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            await RunInspectionAsync(false);
        }

        //2026-11-24 추가: 표면 검사용 영상 두 장을 이름 RG2 / IN2 로 담는다 (InspectionManager가 이름으로 찾음)
        //2026-11-28 변경: 내경은 이름 REF / RGN 으로 담는다
        private static ImageCollection LoadSurfacePairImages(string intensityPath, string depthPath, bool isInternal = false)
        {
            var images = new ImageCollection();
            try
            {
                AddSimulationImage(images, 1, intensityPath, isInternal ? "REF" : "RG2");
                AddSimulationImage(images, 2, depthPath, isInternal ? "RGN" : "IN2");
                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        private static void AddSimulationImage(ImageCollection images, int index, string file, string name)
        {
            using (Mat image = new Mat(file, ImreadModes.Unchanged))
            {
                if (image.Empty())
                {
                    throw new InvalidDataException("이미지를 읽을 수 없습니다: " + file);
                }

                images.Add(index, image, name);
            }
        }

        private void UpdateSimulationSummary()
        {
            if (_simulationItems.Count == 0)
            {
                SimulationSummaryText.Text = "목록 없음";
                return;
            }

            int ok = _simulationItems.Count(item => item.Result == "OK");
            int ng = _simulationItems.Count(item => item.Result == "NG");
            int error = _simulationItems.Count(item => item.Result == "오류");
            int pending = _simulationItems.Count - ok - ng - error;
            SimulationSummaryText.Text =
                $"전체 {_simulationItems.Count}  |  OK {ok}  |  NG {ng}  |  오류 {error}  |  미검사 {pending}";
        }

        private async void InspectionButton_Click(object sender, RoutedEventArgs e)
        {
            await RunInspectionAsync(false);
        }

        private async void RunSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            await RunInspectionAsync(true);
        }

        private async Task<bool?> RunInspectionAsync(bool selectedOnly)
        {
            bool? passed = null;
            if (App.IsDevelopmentMode &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.Cognex) &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.DeeDiim) &&
                !App.IsDevelopmentComponentEnabled(DevelopmentMode.Surface))   //2026-11-24 추가: 표면 검사만 켜져 있어도 검사 가능
            {
                ShowMessage(
                    "개발 모드에서 Cognex와 DeeDiim이 모두 비활성화되어 검사를 실행할 수 없습니다.",
                    MessageBoxImage.Information);
                return null;
            }

            if (_isInspectionRunning)
            {
                return null;
            }

            var sequence = SequenceListBox.SelectedItem as SequenceConfig;
            if (sequence == null)
            {
                ShowMessage("검사할 시퀀스를 선택하세요.", MessageBoxImage.Information);
                return null;
            }

            if (!CaptureButton.IsEnabled)
            {
                ShowMessage("촬영이 끝난 후 검사를 실행하세요.", MessageBoxImage.Information);
                return null;
            }

            //2026-11-24 추가: SIDE는 Process 선택이 없으므로 [검사]도 전체 표면 검사로 실행
            if (_isSurfaceSequence)
            {
                selectedOnly = false;
            }

            ProcessPathGroup selectedGroup = ProcessPathGroup.Mask;
            int selectedProcessIndex = -1;
            if (selectedOnly)
            {
                bool hasSelectedProcess = TryGetSelectedProcess(
                    out selectedGroup,
                    out selectedProcessIndex,
                    out bool multipleSelections);
                if (multipleSelections || !hasSelectedProcess)
                {
                    ShowMessage("검사할 Process 항목을 하나 선택하세요.", MessageBoxImage.Information);
                    return null;
                }
            }

            if (_inspectionInputImages == null || _inspectionInputImages.Count == 0)
            {
                ShowMessage("검사할 이미지가 없습니다. 먼저 촬영하거나 이미지를 불러오세요.", MessageBoxImage.Information);
                return null;
            }

            InspectionManager manager = _inspectionManager;
            if (manager == null)
            {
                const string message = "선택한 시퀀스의 검사기가 준비되지 않았습니다.";
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
                return null;
            }

            _isInspectionRunning = true;
            InspectionButton.IsEnabled = false;
            RunSelectedButton.IsEnabled = false;
            InspectionButton.Content = "검사 중...";
            CaptureButton.IsEnabled = false;
            SequenceListBox.IsEnabled = false;
            MaskListBox.IsEnabled = false;
            GlobalListBox.IsEnabled = false;
            LocalListBox.IsEnabled = false;

            BeginWaitCursor();
            try
            {
                if (selectedOnly)
                {
                    SelectedProcessInspectionResult result =
                        await Task.Run(() => manager.RunSelected(
                            selectedGroup,
                            selectedProcessIndex));
                    if (result.Record != null)
                    {
                        RecordDisplay.Record = result.Record;
                        RecordDisplay.Fit(false);
                    }
                    else
                    {
                        RecordDisplay.Record = null;
                        ImageCollection resultImages = new ImageCollection(result.Images);
                        if (!_isClosing)
                        {
                            ImageDisplay.Source = resultImages;
                            AddLog(
                                $"선택 Process 검사 완료: {sequence.Name}, {result.Group}, " +
                                $"{result.ProcessPath}, 결과 이미지 {result.Images.Count}개");
                        }
                        else
                        {
                            resultImages.Dispose();
                        }
                    }
                }
                else
                {
                    manager.SurfaceSaveDirectory = null;   //2026-11-24 추가: 세팅 창 검사는 결과 이미지를 저장 폴더에 남기지 않음
                    InspectionRunResult result = await Task.Run(() => manager.Run());
                    passed = result.IsPassed;
                    if (!_isClosing)
                    {
                        AddLog($"판정: {(result.IsPassed ? "OK" : "NG")} ({sequence.Name})");
                    }
                    if (result.Record != null)
                    {
                        RecordDisplay.Record = result.Record;
                        RecordDisplay.Fit(false);
                    }
                    else
                    {
                        RecordDisplay.Record = null;
                        //2026-11-24 변경: 표면 검사는 FinalImages 없이 DisplayImages(결과 합성 이미지)만 돌려준다
                        IReadOnlyList<ImageFormat> shownImages = (result.FinalImages?.Count ?? 0) > 0
                            ? result.FinalImages
                            : result.DisplayImages;
                        ImageCollection resultImages = (shownImages?.Count ?? 0) > 0
                        ? new ImageCollection(shownImages)
                        : null;
                        if (!_isClosing)
                        {
                            if (resultImages != null)
                            {
                                ImageDisplay.Source = resultImages;
                            }

                            //2026-11-24 변경: SIDE(표면 검사)는 Global/Local이 없으므로 로그 문구를 구분
                            AddLog(_isSurfaceSequence
                                ? $"{(_isInternalSequence ? "내경 검사" : "표면 검사")} 완료: {sequence.Name}, 결과 이미지 {shownImages?.Count ?? 0}개"
                                : $"검사 완료: {sequence.Name}, Global/Local 쌍 " +
                                  $"{result.ProcessPairs?.Count ?? 0}개, 결과 이미지 " +
                                  $"{shownImages?.Count ?? 0}개");
                        }
                        else
                        {
                            resultImages?.Dispose();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_isClosing)
                {
                    AddLog("검사 실패: " + ex.Message);
                    ShowMessage("검사에 실패했습니다.\n" + ex.Message, MessageBoxImage.Error);
                }
            }
            finally
            {
                EndWaitCursor();
                _isInspectionRunning = false;
                if (!_isClosing)
                {
                    InspectionButton.IsEnabled = true;
                    RunSelectedButton.IsEnabled = true;
                    InspectionButton.Content = "검사";   //2026-11-24 변경: 버튼 하나로 합침
                    CaptureButton.IsEnabled = true;
                    SequenceListBox.IsEnabled = true;
                    MaskListBox.IsEnabled = true;
                    GlobalListBox.IsEnabled = true;
                    LocalListBox.IsEnabled = true;
                }
            }

            return passed;
        }

        private bool TryGetSelectedProcess(
            out ProcessPathGroup group,
            out int processIndex,
            out bool multipleSelections)
        {
            group = ProcessPathGroup.Mask;
            processIndex = -1;
            multipleSelections = false;

            ListBox[] processListBoxes = { MaskListBox, GlobalListBox, LocalListBox };
            ProcessPathGroup[] processGroups =
            {
                ProcessPathGroup.Mask,
                ProcessPathGroup.Global,
                ProcessPathGroup.Local
            };

            for (int i = 0; i < processListBoxes.Length; i++)
            {
                int selectedIndex = processListBoxes[i].SelectedIndex;
                if (selectedIndex < 0)
                {
                    continue;
                }

                if (processIndex >= 0)
                {
                    multipleSelections = true;
                    return false;
                }

                group = processGroups[i];
                processIndex = selectedIndex;
            }

            if (group == ProcessPathGroup.Mask)
            {
                if (processIndex == 0)
                {
                    return true;
                }
                else if (processIndex == 1)
                {
                    group = ProcessPathGroup.Hole;
                    processIndex = 0;

                    return true;
                }
            }

            return processIndex >= 0;
        }

        private async void LoadImagesButton_Click(object sender, RoutedEventArgs e)
        {
            //2026-11-24 추가: SIDE는 이미지 한 장(RG2 또는 IN2)을 고르면 짝을 찾아 함께 불러오고 바로 검사
            if (_isSurfaceSequence)
            {
                await LoadSurfaceImageFileAndInspectAsync();
                return;
            }

            string folder = SelectImageFolder("이미지가 저장된 폴더를 선택하세요.");
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            BeginWaitCursor();
            try
            {
                ImageCollection images = LoadImageCollection(folder, out int skippedFileCount);
                SetInspectionInputImagesAndDisplay(images);
                _currentImageFolder = folder;
                try
                {
                    SaveLastLoadedImageFolder(folder);
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException)
                {
                    AddLog("이미지 폴더 기본 위치를 저장하지 못했습니다: " + ex.Message);
                    ShowMessage(
                        "이미지를 불러왔지만 다음 실행을 위한 기본 위치는 저장하지 못했습니다.\n" +
                        ex.Message,
                        MessageBoxImage.Warning);
                }

                AddLog($"이미지 {images.Count}개를 불러왔습니다: {folder}");
                if (skippedFileCount > 0)
                {
                    AddLog($"인덱스_이름 형식이 아닌 이미지 {skippedFileCount}개를 건너뛰었습니다.");
                }
            }
            catch (Exception ex)
            {
                AddLog("이미지 불러오기 실패: " + ex.Message);
                ShowMessage("이미지를 불러오지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }
            finally
            {
                EndWaitCursor();
            }
        }

        private static ImageCollection LoadImageCollection(string folder, out int skippedFileCount)
        {
            var images = new ImageCollection();
            var indexes = new HashSet<int>();
            skippedFileCount = 0;

            int indexOffset = 0;

            try
            {
                List<string> files = Directory
                    .EnumerateFiles(folder)
                    .Where(IsImageFile)
                    .GroupBy(
                        path => Path.GetFileNameWithoutExtension(path),
                        StringComparer.OrdinalIgnoreCase)
                    .Select(group => group
                        .OrderBy(path => string.Equals(
                            Path.GetExtension(path),
                            ".png",
                            StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .First())
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (string file in files)
                {
                    string fileName = Path.GetFileNameWithoutExtension(file);
                    Match match = IndexedImageNamePattern.Match(fileName);
                    int imageIndex;
                    if (!match.Success ||
                        !int.TryParse(
                            match.Groups["index"].Value,
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out imageIndex) ||
                        imageIndex < 0)
                    {
                        skippedFileCount++;
                        continue;
                    }
                    if (imageIndex == 0)
                    {
                        indexOffset = 1;
                    }
                    imageIndex += indexOffset;

                    if (!indexes.Add(imageIndex))
                    {
                        throw new InvalidDataException(
                            $"이미지 인덱스 {imageIndex}가 중복되었습니다: {folder}");
                    }

                    using (Mat image = new Mat(file, ImreadModes.Unchanged))
                    {
                        if (image.Empty())
                        {
                            throw new InvalidDataException("이미지를 읽을 수 없습니다: " + file);
                        }

                        images.Add(imageIndex, image, match.Groups["name"].Value);
                    }
                }

                if (images.Count == 0)
                {
                    throw new InvalidDataException(
                        "index_name 형식의 이미지를 찾을 수 없습니다. 예: 1_Camera.png");
                }

                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        private void SetInspectionInputImagesAndDisplay(ImageCollection images)
        {
            ImageCollection inputImages;
            try
            {
                inputImages = images.Clone();
            }
            catch
            {
                images.Dispose();
                throw;
            }

            try
            {
                ImageDisplay.Source = images;
            }
            catch
            {
                inputImages.Dispose();
                images.Dispose();
                throw;
            }

            ImageCollection previousInputImages = _inspectionInputImages;
            _inspectionInputImages = inputImages;
            previousInputImages?.Dispose();
            InitializeRecordDisplay();

            try
            {
                RefreshInspectionManagerForCurrentSequence();
            }
            catch (Exception ex)
            {
                string message = "이미지는 준비했지만 검사기를 갱신하지 못했습니다.\n" + ex.Message;
                AddLog(message);
                ShowMessage(message, MessageBoxImage.Error);
            }
        }

        private void SaveImagesButton_Click(object sender, RoutedEventArgs e)
        {
            ImageCollection images = ImageDisplay.Source;
            if (images == null || images.Count == 0)
            {
                ShowMessage("저장할 이미지가 없습니다.", MessageBoxImage.Information);
                return;
            }

            string folder = SelectImageFolder("이미지를 저장할 폴더를 선택하세요.");
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            BeginWaitCursor();
            try
            {
                SaveImageCollection(images, folder);
                _currentImageFolder = folder;
                AddLog($"이미지 {images.Count}개를 저장했습니다: {folder}");
            }
            catch (Exception ex)
            {
                AddLog("이미지 저장 실패: " + ex.Message);
                ShowMessage("이미지를 저장하지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }
            finally
            {
                EndWaitCursor();
            }
        }

        private static void SaveImageCollection(ImageCollection images, string folder)
        {
            Directory.CreateDirectory(folder);
            foreach (int imageIndex in images.Indexes.OrderBy(index => index))
            {
                ImageFormat image;
                if (!images.TryGetImage(imageIndex, out image))
                {
                    continue;
                }

                string imageName;
                if (!images.TryGetImageName(imageIndex, out imageName) ||
                    string.IsNullOrWhiteSpace(imageName))
                {
                    imageName = "Image";
                }

                imageName = SanitizePathPart(Path.GetFileNameWithoutExtension(imageName));
                if (string.IsNullOrWhiteSpace(imageName))
                {
                    imageName = "Image";
                }

                string filePath = Path.Combine(folder, $"{imageIndex}_{imageName}.png");
                using (Mat mat = image.ToMat())
                {
                    if (!Cv2.ImWrite(filePath, mat))
                    {
                        throw new IOException("이미지 저장에 실패했습니다: " + filePath);
                    }
                }
            }
        }

        private void OpenExplorerButton_Click(object sender, RoutedEventArgs e)
        {
            string folder = Path.Combine(_workDir, "Model");
            BeginWaitCursor();
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true
                });
                AddLog("탐색기를 열었습니다: " + folder);
            }
            catch (Exception ex)
            {
                AddLog("탐색기 실행 실패: " + ex.Message);
                ShowMessage("탐색기를 열지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }
            finally
            {
                EndWaitCursor();
            }
        }

        private void BeginWaitCursor()
        {
            if (_waitCursorDepth++ == 0)
            {
                _previousOverrideCursor = Mouse.OverrideCursor;
                Mouse.OverrideCursor = Cursors.Wait;
            }
        }

        private void EndWaitCursor()
        {
            if (_waitCursorDepth == 0)
            {
                return;
            }

            if (--_waitCursorDepth == 0)
            {
                Mouse.OverrideCursor = _previousOverrideCursor;
                _previousOverrideCursor = null;
            }
        }

        private string SelectImageFolder(string description)
        {
            var dialog = new Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true
            };
            if (!string.IsNullOrWhiteSpace(_currentImageFolder) &&
                Directory.Exists(_currentImageFolder))
            {
                dialog.SelectedPath = _currentImageFolder;
            }

            return dialog.ShowDialog() == Forms.DialogResult.OK
                ? dialog.SelectedPath
                : string.Empty;
        }

        private string GetConfiguredImageFolder()
        {
            if (string.IsNullOrWhiteSpace(_configuration.ImageSavePath))
            {
                return string.Empty;
            }

            string path = Path.IsPathRooted(_configuration.ImageSavePath)
                ? _configuration.ImageSavePath
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, _configuration.ImageSavePath);
            return Directory.Exists(path) ? path : string.Empty;
        }

        private string GetLastLoadedImageFolder()
        {
            try
            {
                return File.Exists(LastLoadedImageFolderFilePath)
                    ? File.ReadAllText(LastLoadedImageFolderFilePath).Trim()
                    : string.Empty;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is System.Security.SecurityException)
            {
                AddLog("이전에 불러온 이미지 폴더 위치를 읽지 못했습니다: " + ex.Message);
                return string.Empty;
            }
        }

        private static void SaveLastLoadedImageFolder(string folder)
        {
            string settingsDirectory = Path.GetDirectoryName(LastLoadedImageFolderFilePath);
            Directory.CreateDirectory(settingsDirectory);
            File.WriteAllText(LastLoadedImageFolderFilePath, folder);
        }

        private static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path);
            return ImageExtensions.Any(item =>
                string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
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

        private void ExitButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void AddLog(string message)
        {
            _logItems.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            while (_logItems.Count > MaxLogCount)
            {
                _logItems.RemoveAt(_logItems.Count - 1);
            }
        }

        private void ShowMessage(string message, MessageBoxImage image)
        {
            MessageBox.Show(this, message, "Setup", MessageBoxButton.OK, image);
        }

        private void SetupWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _isClosing = true;

            ImageDisplay.Source = null;
            RecordDisplayHost.Dispose();
            try
            {
                ClearInspectionManagerReference();
            }
            catch (Exception ex)
            {
                AddLog("검사기 종료 실패: " + ex.Message);
                ShowMessage("검사기를 종료하지 못했습니다.\n" + ex.Message, MessageBoxImage.Error);
            }

            _inspectionInputImages?.Dispose();
            _inspectionInputImages = null;
        }
    }

    public sealed class SetupProcessPathItem : INotifyPropertyChanged
    {
        private bool _exists;

        public ResolvedProcessPath ProcessPath { get; }
        public bool Exists
        {
            get { return _exists; }
            private set
            {
                if (_exists == value)
                {
                    return;
                }

                _exists = value;
                PropertyChanged?.Invoke(
                    this,
                    new PropertyChangedEventArgs(nameof(Exists)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public SetupProcessPathItem(ResolvedProcessPath path)
        {
            ProcessPath = path ?? throw new ArgumentNullException(nameof(path));
            RefreshExists();
        }

        public void RefreshExists()
        {
            Exists = File.Exists(ProcessPath.Path);
        }
    }
}
