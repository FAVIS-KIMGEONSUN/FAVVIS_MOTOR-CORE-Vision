//2026-11-23 추가: UV 검사 세팅 창 (BatteryInspection FormSetting 방식)
// 디스플레이 선택 → 툴 선택 → 파라미터 입력 / 영역 드래그 → 검사 실행 → 저장
using Cognex.VisionPro;
using Cognex.VisionPro.Display;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FAVIS
{
    public partial class UvSettingWindow : Window
    {
        private const string GraphicGroup = "UvSetting";

        private readonly CogDisplay _display = new CogDisplay();
        private readonly List<RadioButton> _viewButtons = new List<RadioButton>();
        private CogImage24PlanarColor _inputImage;
        private UvInspectionResult _lastResult;
        private int _display_index = -1;
        private int _viewIndex;
        private bool _dirty;
        private bool _isLoadingPanel;
        private bool _fixtureWarningLogged;

        /// <summary>하나라도 저장했으면 true</summary>
        public bool IsSaved { get; private set; }

        //2026-11-23 변경: "원점 전처리"(하단 무늬 캘리퍼 입력) 추가
        //2026-11-23 변경: Green 추가 → 0 원본, 1 Red, 2 Green, 3 Blue, 4 전처리 결과, 5 원점 전처리
        private static readonly string[] ms_ViewName = { "원본", "Red", "Green", "Blue", "전처리 결과", "원점 전처리" };
        private const int VIEW_COLOR = 0, VIEW_RED = 1, VIEW_GREEN = 2, VIEW_BLUE = 3, VIEW_PREPROCESSED = 4, VIEW_ORIGIN = 5;

        public UvSettingWindow(ICogImage image, string sequenceName)
        {
            InitializeComponent();
            _inputImage = image as CogImage24PlanarColor;
            DisplayHost.Child = _display;
            _display.MouseUp += Display_MouseUp;
            //2026-11-24 추가: 마우스 위치의 영상 좌표 / 밝기 표시
            _display.MouseMove += Display_MouseMove;
            //2026-11-24 수정: CogDisplay(ActiveX)는 MouseLeave를 지원하지 않아(창 열기 실패) 사용하지 않는다. 영상 밖은 MouseMove에서 "(영상 밖)"으로 표시.

            for (int i = 0; i < ms_ViewName.Length; i++)
            {
                int index = i;
                var button = new RadioButton
                {
                    Content = ms_ViewName[i],
                    GroupName = "View",
                    Margin = new Thickness(0, 0, 12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsChecked = i == 0
                };
                //2026-11-23 변경: 영상 버튼을 누르면 결과 그래픽을 지우고 영상만 보여 준다 (편집 영역은 유지).
                //                 툴을 실행하면 그 결과 그래픽이 다시 그려진다.
                button.Checked += (sender, args) =>
                {
                    _viewIndex = index;
                    _lastResult?.Graphics.Clear();
                    RefreshDisplay();
                };
                _viewButtons.Add(button);
                ViewPanel.Children.Add(button);
            }

            for (int i = 0; i < UvVisionHeader.mi_DisplayCount; i++)
            {
                DisplayComboBox.Items.Add($"{i + 1}. {UvVisionHeader.ms_SequenceName[i]}");
            }

            CreateToolList();
            Loaded += (sender, args) =>
            {
                _display.CreateControl();
                _display.HorizontalScrollBar = false;
                _display.VerticalScrollBar = false;
                int start = UvVisionHeader.FindDisplay(sequenceName);
                DisplayComboBox.SelectedIndex = start >= 0 ? start : (DisplayComboBox.Items.Count > 0 ? 0 : -1);
            };
            Closing += UvSettingWindow_Closing;
        }

        #region 툴 목록

        private enum ToolKind { Channel, Filter, Origin, Pattern, Fixture, Circle, Blob, Judge }   //2026-11-23 Origin 추가

        private sealed class ToolItem
        {
            public ToolKind Kind;
            public int BlobNum;
            public string Title;
            public override string ToString() => Title;
        }

        private void CreateToolList()
        {
            AddGroup("전처리");
            AddTool(ToolKind.Channel, "1. 채널 / B−R·B−G / MinMax");
            AddTool(ToolKind.Filter, "2. Median · 모폴로지");
            AddGroup("위치 보정");
            //2026-11-23 변경: 원점은 하단 무늬 캘리퍼가 먼저, 실패하면 패턴이 대체
            AddTool(ToolKind.Origin, "3. 원점 캘리퍼 (하단 무늬)");
            AddTool(ToolKind.Pattern, "3-1. 패턴 (실패 시 대체)");
            AddTool(ToolKind.Fixture, "4. 픽스처");
            AddTool(ToolKind.Circle, "5. 원 찾기");
            AddGroup("Blob 검사");
            for (int i = 0; i < UvVisionHeader.MAX_BLOB_COUNT; i++)
            {
                AddTool(ToolKind.Blob, $"{6 + i}. Blob {UvVisionHeader.ms_BlobName[i]}", i);
            }

            AddGroup("판정");
            AddTool(ToolKind.Judge, $"{6 + UvVisionHeader.MAX_BLOB_COUNT}. 판정 조건");
        }

        private void AddGroup(string title)
        {
            ToolListBox.Items.Add(new ListBoxItem
            {
                Content = title,
                IsEnabled = false,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gray
            });
        }

        private void AddTool(ToolKind kind, string title, int blobNum = 0)
        {
            ToolListBox.Items.Add(new ToolItem { Kind = kind, Title = title, BlobNum = blobNum });
        }

        private ToolItem SelectedTool => ToolListBox.SelectedItem as ToolItem;

        #endregion

        #region 디스플레이 선택 / 불러오기

        private void DisplayComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int next = DisplayComboBox.SelectedIndex;
            if (next == _display_index || next < 0)
            {
                return;
            }

            if (_dirty && _display_index >= 0)
            {
                if (MessageBox.Show(this, "저장하지 않은 변경이 있습니다. 버리고 다른 디스플레이로 이동할까요?",
                        Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    DisplayComboBox.SelectedIndex = _display_index;
                    return;
                }

                RevertDisplay(_display_index);
            }

            _display_index = next;
            _dirty = false;
            _lastResult = null;

            if (!UvVisionHeader.HasSetting(_display_index))
            {
                //2026-11-23 수정: 디스플레이를 넘길 때 자동으로 VPP 값을 읽는 것은 사용자가 바꾼 것이 아니므로 변경 표시(_dirty)를 하지 않는다.
                //                 (이전에는 자동 가져오기가 _dirty=true로 만들어 디스플레이만 넘겨도 "설정이 바뀌었습니다" 창이 떴음)
                AddLog("저장된 설정이 없어 VPP 값을 보여 줍니다. (저장 전까지 자동 검사는 VPP로 동작)");
                ImportFromVpp(false);
            }
            else
            {
                AddLog("저장된 설정을 사용합니다: " + UvVisionHeader.GetSettingFolder(_display_index));
            }

            if (SelectedTool == null)
            {
                ToolListBox.SelectedIndex = 1;   // 선택 이벤트에서 그 툴만 실행한다
            }
            else
            {
                RunSelectedTool();
            }
        }

        private void RevertDisplay(int iDisplay)
        {
            try
            {
                UvVisionHeader.InitializeDisplay(iDisplay);
                if (UvVisionHeader.HasSetting(iDisplay))
                {
                    UvVisionHeader.LoadParameter(iDisplay);
                }
            }
            catch (Exception ex)
            {
                AddLog("설정을 되돌리지 못했습니다: " + ex.Message);
            }
        }

        //2026-11-23 수정: userInitiated 인자 추가. [VPP에서 가져오기] 버튼으로 가져올 때만 변경 표시를 한다.
        private void ImportFromVpp(bool userInitiated)
        {
            var log = new List<string>();
            try
            {
                UvVppImporter.Import(_display_index, UvVisionHeader.ms_VppPath[_display_index], log);
                if (userInitiated)
                {
                    _dirty = true;
                }
            }
            catch (Exception ex)
            {
                log.Add("VPP에서 가져오지 못했습니다: " + ex.Message);
            }

            foreach (string line in log)
            {
                AddLog("  " + line);
            }
        }

        #endregion

        #region 실행 / 표시

        /// <summary>화면의 영역을 변수로 옮긴다. 영역이 바뀌었으면 true.</summary>
        private bool SyncRegions()
        {
            if (_display_index < 0)
            {
                return false;
            }

            // 드래그로 영역이 바뀌었는지 값 비교로 확인한다.
            string before = RegionSignature();
            UvVisionHeader.moPattern[_display_index].SetRegionToVariable();
            UvVisionHeader.moOrigin[_display_index].SetRegionToVariable();   //2026-11-23 추가
            UvVisionHeader.moCircle[_display_index].SetRegionToVariable();
            UvVisionHeader.moBlob[_display_index].SetRegionToVariable();
            if (before != RegionSignature())
            {
                _dirty = true;
                return true;
            }

            return false;
        }

        //2026-11-23 추가: 영역을 드래그하고 마우스를 놓으면 그 툴을 바로 다시 실행해 이전 결과(이전 위치 영역·불량)를 지운다.
        //2026-11-24 추가: 마우스 위치의 픽셀 좌표(#)와 밝기를 상단에 표시한다.
        //  픽스처가 붙은 영상(@\FixtureC 등)을 보고 있으면 원점 기준 좌표도 같이 보여 준다 (C/L/R 영역 좌표 확인용).
        private ICogImage _coordPlaneSource;
        private CogImage8Grey[] _coordPlanes;

        private void Display_MouseMove(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            ICogImage image = _display.Image;
            if (image == null)
            {
                CoordText.Text = string.Empty;
                return;
            }

            try
            {
                double px, py;
                _display.GetTransform("#", "*").MapPoint(e.X, e.Y, out px, out py);
                int ix = (int)Math.Floor(px);
                int iy = (int)Math.Floor(py);
                if (ix < 0 || iy < 0 || ix >= image.Width || iy >= image.Height)
                {
                    CoordText.Text = string.Format(CultureInfo.InvariantCulture, "X {0,7:F1}  Y {1,7:F1}  (영상 밖)", px, py);
                    return;
                }

                string text = string.Format(CultureInfo.InvariantCulture, "X {0,7:F1}  Y {1,7:F1}  {2}", px, py, ReadPixelText(image, ix, iy));

                string space = image.SelectedSpaceName;
                if (!string.IsNullOrEmpty(space) && space != "#" && space != ".")
                {
                    double fx, fy;
                    _display.GetTransform(space, "*").MapPoint(e.X, e.Y, out fx, out fy);
                    text += string.Format(CultureInfo.InvariantCulture, "   |  원점 기준 X {0,7:F1}  Y {1,7:F1}", fx, fy);
                }

                CoordText.Text = text;
            }
            catch (Exception ex)
            {
                CoordText.Text = "좌표 확인 실패: " + ex.Message;
            }
        }

        private string ReadPixelText(ICogImage image, int x, int y)
        {
            var grey = image as CogImage8Grey;
            if (grey != null)
            {
                return "밝기 " + grey.GetPixel(x, y).ToString(CultureInfo.InvariantCulture);
            }

            var color = image as CogImage24PlanarColor;
            if (color != null)
            {
                // 컬러 영상은 R/G/B 평면을 한 번만 꺼내 두고 재사용한다 (영상이 바뀌면 다시 꺼냄)
                if (!ReferenceEquals(_coordPlaneSource, color) || _coordPlanes == null)
                {
                    _coordPlanes = new[]
                    {
                        color.GetPlane(CogImagePlaneConstants.Red),
                        color.GetPlane(CogImagePlaneConstants.Green),
                        color.GetPlane(CogImagePlaneConstants.Blue)
                    };
                    _coordPlaneSource = color;
                }

                return string.Format(CultureInfo.InvariantCulture, "R {0,3} G {1,3} B {2,3}",
                    _coordPlanes[0].GetPixel(x, y), _coordPlanes[1].GetPixel(x, y), _coordPlanes[2].GetPixel(x, y));
            }

            return string.Empty;
        }

        private void Display_MouseUp(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (_display_index < 0 || SelectedTool == null || _inputImage == null)
            {
                return;
            }

            if (SyncRegions())
            {
                Dispatcher.BeginInvoke(new Action(RunSelectedTool));
            }
        }

        /// <summary>입력칸에서 영역 값을 바꾼 뒤 화면 영역에 반영하고 그 툴을 다시 실행한다.</summary>
        private void ApplyRegionInput(Action setVariableToRegion)
        {
            setVariableToRegion();
            _dirty = true;
            Dispatcher.BeginInvoke(new Action(RunSelectedTool));
        }

        private string RegionSignature()
        {
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(new object[]
            {
                UvVisionHeader.moPattern[_display_index],
                UvVisionHeader.moOrigin[_display_index],   //2026-11-23 추가
                UvVisionHeader.moCircle[_display_index],
                UvVisionHeader.moBlob[_display_index]
            });

            // 영역 ↔ 변수 변환에서 생기는 미세한 소수점 차이는 변경으로 보지 않는다 (0.01 단위로 비교).
            return System.Text.RegularExpressions.Regex.Replace(json, @"-?\d+\.\d+(E[-+]?\d+)?", m =>
                Math.Round(double.Parse(m.Value, CultureInfo.InvariantCulture), 2).ToString("0.##", CultureInfo.InvariantCulture));
        }

        /// <summary>전체 검사 (상단 [검사 실행])</summary>
        private void RunInspection()
        {
            RunInspection(UvRunStep.All, -1, null);
        }

        //2026-11-23 추가: 선택한 툴까지만 실행하고 그 툴의 결과만 보여 준다.
        private void RunSelectedTool()
        {
            ToolItem tool = SelectedTool;
            if (tool == null)
            {
                RunInspection();
                return;
            }

            UvRunStep step;
            int view;
            ClsUvPreprocess p = _display_index >= 0 ? UvVisionHeader.moPreprocess[_display_index] : null;
            switch (tool.Kind)
            {
                case ToolKind.Channel:
                case ToolKind.Filter:
                    step = UvRunStep.Preprocess;
                    view = VIEW_PREPROCESSED;
                    break;
                case ToolKind.Origin:   //2026-11-23 추가
                    step = UvRunStep.Origin;
                    view = VIEW_ORIGIN;
                    break;
                case ToolKind.Pattern:
                    step = UvRunStep.Pattern;
                    view = ToView(p?.mi_PatternImage ?? ClsUvPreprocess.RED);
                    break;
                case ToolKind.Fixture:
                    step = UvRunStep.Fixture;
                    view = 0;
                    break;
                case ToolKind.Circle:
                    step = UvRunStep.Circle;
                    view = ToView(p?.mi_FixtureImage ?? ClsUvPreprocess.BLUE);
                    break;
                case ToolKind.Blob:
                    step = UvRunStep.Blob;
                    view = 0;
                    break;
                default:
                    step = UvRunStep.All;
                    view = 0;
                    break;
            }

            if (_viewIndex != view)
            {
                _viewButtons[view].IsChecked = true;
            }

            RunInspection(step, tool.BlobNum, tool.Title);
            BuildParameterPanel();
        }

        /// <summary>ClsUvPreprocess 영상 번호 → 화면 영상 버튼 번호 (VIEW_*)</summary>
        private static int ToView(int imageIndex)
        {
            switch (imageIndex)
            {
                case ClsUvPreprocess.RED: return VIEW_RED;
                case ClsUvPreprocess.GREEN: return VIEW_GREEN;
                case ClsUvPreprocess.BLUE: return VIEW_BLUE;
                case ClsUvPreprocess.PREPROCESSED: return VIEW_PREPROCESSED;
                default: return VIEW_COLOR;
            }
        }

        private void RunInspection(UvRunStep step, int blobNum, string title)
        {
            if (_display_index < 0)
            {
                return;
            }

            if (_inputImage == null)
            {
                ResultText.Text = "검사할 이미지가 없습니다. [이미지 열기]로 불러오세요.";
                ResultText.Foreground = Brushes.DarkOrange;
                RefreshDisplay();
                return;
            }

            SyncRegions();
            _fixtureWarningLogged = false;
            try
            {
                _lastResult = ClsUvInspection.Excute(_display_index, _inputImage, step, blobNum);
                if (step == UvRunStep.All)
                {
                    ResultText.Text = $"[전체 검사] 판정: {_lastResult.Message}   불량 {_lastResult.DefectCount}개   {_lastResult.ElapsedMs}ms" +
                        OriginInfo() + PatternInfo() + CircleInfo();
                    ResultText.Foreground = _lastResult.IsPassed ? Brushes.ForestGreen : Brushes.Red;
                }
                else
                {
                    bool failed = _lastResult.Message.Contains("not found") || _lastResult.Message.Contains("실패");
                    ResultText.Text = $"[{title} 실행] {_lastResult.Message}   {_lastResult.ElapsedMs}ms   (판정은 상단 [검사 실행])";
                    ResultText.Foreground = failed ? Brushes.Red : Brushes.RoyalBlue;
                }
            }
            catch (Exception ex)
            {
                _lastResult = null;
                ResultText.Text = "검사 실패: " + ex.Message;
                ResultText.Foreground = Brushes.Red;
            }

            RefreshDisplay();
        }

        //2026-11-23 추가: 원점을 어느 툴로 잡았는지
        private string OriginInfo()
        {
            string source = _lastResult?.OriginSource;
            return string.IsNullOrEmpty(source) ? "   원점 못 찾음" : "   원점: " + source;
        }

        private string PatternInfo()
        {
            if (_lastResult?.OriginSource != null && _lastResult.OriginSource.StartsWith("캘리퍼", StringComparison.Ordinal))
            {
                ClsUvOrigin o = UvVisionHeader.moOrigin[_display_index];
                return string.Format(CultureInfo.InvariantCulture, " ({0:F0}, {1:F0}, 띠 폭 {2:F0})", o.md_ResultX, o.md_ResultY, o.md_Width);
            }

            ClsUvPattern pattern = UvVisionHeader.moPattern[_display_index];
            return pattern.mb_FindResult
                ? string.Format(CultureInfo.InvariantCulture, "   패턴 점수 {0:F2} ({1:F0}, {2:F0})", pattern.md_ResultScore, pattern.md_ResultX, pattern.md_ResultY)
                : "   패턴 못 찾음";
        }

        private string CircleInfo()
        {
            ClsUvCircle circle = UvVisionHeader.moCircle[_display_index];
            return circle.mb_FindResult
                ? string.Format(CultureInfo.InvariantCulture, "   원 반지름 {0:F0}", circle.md_ResultRadius)
                : "   원 못 찾음";
        }

        /// <summary>영상 전환과 선택한 툴의 편집 영역을 다시 그린다.</summary>
        private void RefreshDisplay()
        {
            if (!_display.Created)
            {
                return;
            }

            _display.StaticGraphics.Clear();
            _display.InteractiveGraphics.Clear();
            ICogImage image = GetViewImage();
            bool imageSizeChanged = _display.Image == null || image == null ||
                _display.Image.Width != image.Width || _display.Image.Height != image.Height;
            _display.Image = image;
            if (_display.Image == null)
            {
                return;
            }

            if (_lastResult != null)
            {
                foreach (ICogGraphic graphic in _lastResult.Graphics)
                {
                    _display.StaticGraphics.Add(graphic, GraphicGroup);
                }
            }

            AddEditRegions();

            // 영상 크기가 바뀔 때만 화면에 맞춘다. 원 찾기 그래픽(반지름 4000px 이상)은 맞춤에서 제외해 영상이 작아지지 않게 한다.
            // 툴만 바꾸거나 다시 검사할 때는 작업자가 확대해 둔 상태를 유지한다.
            if (imageSizeChanged)
            {
                _display.Fit(false);
            }
        }

        /// <summary>
        /// 영역 편집용 영상. 픽스처 좌표계(@\FixtureC)가 붙은 영상이 있으면 그것을 써서
        /// C/L/R·원호 영역이 제자리에 보이게 한다.
        /// </summary>
        private ICogImage GetViewImage()
        {
            if (_lastResult?.Images == null || _display_index < 0)
            {
                return _inputImage;
            }

            UvPreprocessImages images = _lastResult.Images;
            ClsUvFixture fixture = UvVisionHeader.moFixture[_display_index];
            bool hasFixture = _lastResult.FixturedColor != null;
            try
            {
                switch (_viewIndex)
                {
                    case VIEW_RED: return hasFixture ? fixture.Excute(images.Red) : images.Red;
                    case VIEW_GREEN: return hasFixture ? fixture.Excute(images.Green) : images.Green;   //2026-11-23 추가
                    case VIEW_BLUE: return hasFixture ? fixture.Excute(images.Blue) : images.Blue;
                    case VIEW_PREPROCESSED: return _lastResult.FixturedPreprocessed ?? images.Preprocessed;
                    case VIEW_ORIGIN: return _lastResult.OriginTexture ?? images.Blue;   //2026-11-23 추가
                    default: return _lastResult.FixturedColor ?? _inputImage;
                }
            }
            catch
            {
                return _inputImage;
            }
        }

        private void AddEditRegions()
        {
            ToolItem tool = SelectedTool;
            if (tool == null || _display_index < 0)
            {
                return;
            }

            bool hasFixture = _lastResult?.FixturedColor != null;
            switch (tool.Kind)
            {
                case ToolKind.Origin:   //2026-11-23 추가: X 캘리퍼(하늘색), Y 캘리퍼(주황)
                    UvVisionHeader.moOrigin[_display_index].SetVariableToRegion();
                    AddInteractive(UvVisionHeader.moOrigin[_display_index].RegionX);
                    AddInteractive(UvVisionHeader.moOrigin[_display_index].RegionY);
                    break;
                case ToolKind.Pattern:
                    AddInteractive(UvVisionHeader.moPattern[_display_index].SearchRegion);
                    AddInteractive(UvVisionHeader.moPattern[_display_index].TrainRegion);
                    //2026-11-23 추가: 학습 마스크(빨강)와 원점(분홍)
                    foreach (CogRectangleAffine mask in UvVisionHeader.moPattern[_display_index].MaskRegions)
                    {
                        AddInteractive(mask);
                    }

                    if (!UvVisionHeader.moPattern[_display_index].mb_OriginAtCenter)
                    {
                        AddInteractive(UvVisionHeader.moPattern[_display_index].OriginMarker);
                    }
                    break;
                case ToolKind.Circle:
                    if (hasFixture) AddInteractive(UvVisionHeader.moCircle[_display_index].ArcRegion);
                    break;
                case ToolKind.Blob:
                    if (hasFixture && tool.BlobNum != UvVisionHeader.BLOB_RING)
                    {
                        AddInteractive(UvVisionHeader.moBlob[_display_index].GetRectRegion(tool.BlobNum));
                    }

                    break;
            }

            //2026-11-23 변경: 같은 경고가 화면 갱신마다 반복되지 않도록 검사 1회당 한 번만 남긴다.
            if (!hasFixture && !_fixtureWarningLogged && (tool.Kind == ToolKind.Circle || tool.Kind == ToolKind.Blob))
            {
                _fixtureWarningLogged = true;
                AddLog("패턴을 찾지 못해 픽스처 좌표계가 없습니다. 패턴부터 맞춘 뒤 영역을 편집하세요.");
            }
        }

        private void AddInteractive(ICogGraphicInteractive graphic)
        {
            if (graphic == null)
            {
                return;
            }

            _display.InteractiveGraphics.Add(graphic, GraphicGroup, false);
        }

        #endregion

        #region 파라미터 화면

        private void ToolListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ToolListBox.SelectedItem is ListBoxItem)
            {
                ToolListBox.SelectedIndex = Math.Min(ToolListBox.SelectedIndex + 1, ToolListBox.Items.Count - 1);
                return;
            }

            SyncRegions();
            RunSelectedTool();   //2026-11-23 변경: 툴을 고르면 그 툴까지만 실행 (원래: 전체 결과만 다시 그림)
        }

        private void BuildParameterPanel()
        {
            ParameterPanel.Children.Clear();
            DisposeTrainedDisplay();
            ToolItem tool = SelectedTool;
            if (tool == null || _display_index < 0)
            {
                return;
            }

            _isLoadingPanel = true;
            int d = _display_index;
            AddHeader(tool.Title);

            switch (tool.Kind)
            {
                case ToolKind.Channel:
                {
                    ClsUvPreprocess p = UvVisionHeader.moPreprocess[d];
                    AddCombo("패턴 입력 영상", new[] { "Red", "Green", "Blue" }, () => p.mi_PatternImage, v => p.mi_PatternImage = v,
                        "패턴(위치 기준)을 찾을 영상입니다. VPP: Red.\n바니시(파란색)가 잘 안 보이는 채널일수록 바니시가 묻어도 패턴이 덜 흔들립니다.");
                    AddCombo("원 찾기 입력 영상", ClsUvPreprocess.ms_ImageName, () => p.mi_FixtureImage, v => p.mi_FixtureImage = v,
                        "원판 가장자리 원을 찾을 영상입니다 (픽스처 좌표계 적용). VPP: Blue.");
                    AddEnum("빼기 오버플로", p.SubtractOverflowType, () => p.mi_SubtractOverflow, v => p.mi_SubtractOverflow = v,
                        "Blue−Red, Blue−Green 결과가 0~255를 벗어날 때 처리 방법입니다.\n보통 0 미만은 0, 255 초과는 255로 자르는 방식(Bounded 계열)을 씁니다. VPP 값을 그대로 두는 것을 권장합니다.");
                    AddEnum("MinMax 연산", p.MinMaxOperationType, () => p.mi_MinMaxOperation, v => p.mi_MinMaxOperation = v,
                        "두 빼기 영상(Blue−Red, Blue−Green)을 픽셀마다 합치는 방법입니다.\nMin: 두 값 중 작은 값 → 빨강·초록보다 모두 파란 곳(바니시)만 밝게 남습니다.\nMax: 두 값 중 큰 값 → 둘 중 하나라도 파란 곳이 밝아져 검출이 넓어집니다.");
                    AddNote("Blob 입력 = MinMax(Blue−Red, Blue−Green) → Median·모폴로지");
                    AddButton("이 툴 실행 (전처리)", RunSelectedTool);
                    break;
                }
                case ToolKind.Filter:
                {
                    ClsUvPreprocess p = UvVisionHeader.moPreprocess[d];
                    AddCheck("Median 3x3 사용", () => p.mi_MedianUse == 1, v => p.mi_MedianUse = v ? 1 : 0,
                        "3x3 중간값 필터로 점 잡음을 지웁니다. 작은 반짝임이 불량으로 잡힐 때 켭니다.");
                    AddCheck("모폴로지 사용", () => p.mi_MorphologyUse == 1, v => p.mi_MorphologyUse = v ? 1 : 0,
                        "밝은 영역(바니시 후보)의 모양을 다듬습니다. 종류와 커널 크기로 세기를 정합니다.");
                    AddEnum("모폴로지 종류", p.MorphologyOperationType, () => p.mi_MorphologyOperation, v => p.mi_MorphologyOperation = v,
                        "Erode(침식): 밝은 영역을 깎아 작은 점을 없앱니다.\nDilate(팽창): 밝은 영역을 키워 끊긴 부분을 잇습니다.\nOpen: 침식 후 팽창 → 작은 밝은 점만 제거, 큰 영역 크기는 유지.\nClose: 팽창 후 침식 → 밝은 영역 안의 작은 구멍을 메움.");
                    AddInt("커널 W", () => p.mi_MorphologyW, v => p.mi_MorphologyW = Math.Max(1, v),
                        "모폴로지 가로 크기(px). 클수록 효과가 강하고 경계가 둔해집니다.");
                    AddInt("커널 H", () => p.mi_MorphologyH, v => p.mi_MorphologyH = Math.Max(1, v),
                        "모폴로지 세로 크기(px). 클수록 효과가 강하고 경계가 둔해집니다.");
                    AddButton("이 툴 실행 (전처리)", RunSelectedTool);
                    break;
                }
                case ToolKind.Origin:   //2026-11-23 추가: 하단 무늬 캘리퍼 원점
                {
                    ClsUvOrigin o = UvVisionHeader.moOrigin[d];
                    //2026-11-24 변경: 원점 찾는 순서 설명 (두 띠 → 왼쪽 띠만 → 패턴)
                    AddNote("원점 찾는 순서: ① 두 띠(왼쪽 + 오른쪽)를 짝으로 → ② 왼쪽 띠만 → ③ [3-1. 패턴] (기준 원점 ±T2 안일 때만 인정)\n" +
                            "하늘색 = X 캘리퍼 영역: 왼쪽 띠가 움직이는 범위. 오른쪽 띠는 이 영역에서 띠 간격만큼 오른쪽까지 넓혀 찾습니다.\n" +
                            "원점 X = 왼쪽 띠 중심 (오른쪽 띠는 확인용).\n" +
                            "주황 = Y 캘리퍼: 띠 중심선에서 몸체 윗면 경계(밝음→어두움)를 찾아 원점 Y로 씁니다.\n" +
                            "[원점 전처리] 영상에서 띠가 밝은 막대로 보여야 합니다.");
                    AddNote(o.mb_OffsetMatched
                        ? string.Format(CultureInfo.InvariantCulture, "보정 완료: X {0:+0.0;-0.0;0}, Y {1:+0.0;-0.0;0} (패턴 원점 기준)", o.md_OffsetX, o.md_OffsetY)
                        : "⚠ 아직 [패턴 원점에 맞추기]를 하지 않아 검사에서는 패턴으로 원점을 잡습니다.\n패턴이 바르게 찾은 정상 이미지에서 한 번 눌러 주세요.");
                    AddCheck("사용 (캘리퍼 먼저)", () => o.mi_Use == 1, v => o.mi_Use = v ? 1 : 0,
                        "켜면 캘리퍼로 원점을 먼저 찾고 실패할 때만 패턴을 씁니다.\n끄면 지금처럼 패턴으로만 원점을 찾습니다.");
                    AddCombo("입력 영상", new[] { "Red", "Green", "Blue" }, () => o.mi_SourceImage, v => o.mi_SourceImage = v,
                        "원점 전처리와 Y 캘리퍼에 쓸 채널입니다. 띠 무늬는 Blue에서 가장 잘 보입니다.");

                    AddRegionHeader("원점 전처리 (무늬 강조)");
                    //2026-11-23 추가: 엣지 강조 방식 선택 (Sobel / 모폴로지 그라디언트)
                    AddCombo("엣지 강조 방식", new[] { "모폴로지 (팽창−침식)", "Sobel 엣지" }, () => o.mi_EdgeMethod, v => o.mi_EdgeMethod = v,
                        "Sobel 엣지: CogSobelEdgeTool의 엣지 크기 영상으로 무늬를 강조합니다.\n" +
                        "모폴로지: 팽창 − 침식(국소 밝기 범위)으로 무늬를 강조합니다.\n" +
                        "Sobel을 쓸 수 없으면 자동으로 모폴로지로 대신하고 결과 줄에 표시합니다.");
                    AddInt("무늬 커널", () => o.mi_GradientSize, v => o.mi_GradientSize = Math.Max(1, v),
                        "(모폴로지 방식일 때) 팽창 − 침식 커널 크기(px). 줄무늬처럼 밝기가 빨리 바뀌는 곳을 밝게 만듭니다. 보통 3.");
                    AddInt("닫기 커널", () => o.mi_CloseSize, v => o.mi_CloseSize = Math.Max(1, v),
                        "무늬 사이 틈을 메워 띠를 하나의 밝은 막대로 만듭니다. 줄 간격보다 크게 (보통 15).");
                    AddCheck("Median 3x3", () => o.mi_MedianUse == 1, v => o.mi_MedianUse = v ? 1 : 0, "작은 점 잡음을 지웁니다.");

                    AddRegionHeader("X 캘리퍼 (하늘색, 띠 양쪽 경계)");
                    //2026-11-25 추가: 띠 극성 / X 입력 영상 (하단부 대응)
                    AddCombo("띠 극성", new[] { "무늬 띠 (상단부)", "매끈한 홈 (하단부)" }, () => o.mi_StripPolarity, v => o.mi_StripPolarity = v,
                        "무늬 띠: 매끈한 몸체 사이 홈에 무늬가 있어 [원점 전처리]에서 밝은 막대로 보입니다 (상단부).\n" +
                        "매끈한 홈: 몸체 전체가 적층 무늬이고 홈 안쪽만 매끈하고 어둡습니다 (하단부).\n" +
                        "  → 밝음→어두움(홈 왼쪽) + 어두움→밝음(홈 오른쪽) 쌍을 찾고, 무늬 밝기 확인은 하지 않습니다.\n" +
                        "  하단부 권장: X 입력 영상 Green, Contrast 4, 두 띠 짝 찾기 끔.");
                    //2026-11-25 추가: 하단부 권장값 한 번에 적용 (기준 원점·보정·패턴은 그대로)
                    AddButton("하단부(매끈한 홈) 권장값 적용", () =>
                    {
                        o.ApplyGroovePreset();
                        _dirty = true;
                        AddLog("하단부 권장값을 적용했습니다: 매끈한 홈, X 원본 Green(중심 1300,1600 / 투영 300 / 필터 6 / Contrast 6), 두 띠 짝 끔, Y Green(중심 1340 / 길이 160 / Contrast 30). " +
                               "정상 이미지에서 [기준 원점 저장] 후 [저장]하세요.");
                        RunSelectedTool();
                    });
                    AddCombo("X 입력 영상", new[] { "Red", "Green", "Blue", "원점 전처리" }, () => o.mi_XSourceImage, v => o.mi_XSourceImage = v,
                        "띠 양쪽 경계를 찾을 영상입니다.\n" +
                        "원점 전처리: 기존 방식 (상단부 무늬 띠).\n" +
                        "Green: 하단부 매끈한 홈 (원본 밝기에서 홈 경계를 찾음. 하단부 6장 실측 Green 6/6, Blue 4/6).");
                    AddRegionField("중심 X", () => o.md_XCenterX, v => o.md_XCenterX = v, o.SetVariableToRegion, "탐색 영역 중심 X (px). 띠가 움직이는 범위 가운데.");
                    AddRegionField("중심 Y", () => o.md_XCenterY, v => o.md_XCenterY = v, o.SetVariableToRegion, "탐색 영역 중심 Y (px). 띠 중간 높이, 이물이 없는 곳.");
                    AddRegionField("탐색 길이", () => o.md_XSearchLength, v => o.md_XSearchLength = v, o.SetVariableToRegion, "가로로 띠를 찾는 길이(px). 띠가 좌우로 움직이는 범위 + 띠 폭보다 커야 합니다.");
                    AddRegionField("투영 길이", () => o.md_XProjectionLength, v => o.md_XProjectionLength = v, o.SetVariableToRegion, "세로로 평균 내는 길이(px). 클수록 잡음에 강합니다.");
                    //2026-11-24 변경: 설명의 sample 값을 실제 측정값으로 수정
                    AddDouble("Contrast", () => o.md_XContrast, v => o.md_XContrast = v,
                        "왼쪽 띠 경계로 인정할 최소 대비 (원점 전처리 영상 기준).\nsample 이미지 실측: 정상 왼쪽 띠 경계 약 30~90, 흐린 이미지는 경계를 못 찾음.\n" +
                        "하단부(매끈한 홈, Green 원본): 홈 왼쪽 경계 대비가 약 6이라 4 권장 (3~5에서 6장 모두 검출, 6이면 3장 실패).");   //2026-11-25 추가
                    AddInt("필터 반크기", () => o.mi_XFilterHalfSize, v => o.mi_XFilterHalfSize = v, "에지를 찾기 전 평활 크기(px).");
                    AddDouble("띠 폭", () => o.md_ExpectedWidth, v => o.md_ExpectedWidth = v, "왼쪽 띠 폭(px). sample 이미지 192~200.");
                    //2026-11-24 추가: 왼쪽 띠 판별 (폭 + 무늬 밝기)
                    AddDouble("왼쪽 띠 무늬 밝기 최소", () => o.md_LeftTextureLevel, v => o.md_LeftTextureLevel = v,
                        "(무늬 띠일 때만 사용. 매끈한 홈이면 무시)\n" +   //2026-11-25 추가
                        "띠 안쪽 원점 전처리 평균 밝기가 이 이상이어야 왼쪽 띠로 인정합니다.\n" +
                        "실측 환산: 왼쪽 띠 108~141 (32.png 138, 14.png 106), 옅은 띠 48 이하 (권장 80, 옅은 띠를 왼쪽 띠로 잡지 않게 함).\n" +
                        "결과 줄의 '무늬 밝기' 값을 보고 조정하세요.");
                    AddDouble("폭 허용(±)", () => o.md_WidthTolerance, v => o.md_WidthTolerance = v, "폭이 이 범위를 벗어나면 띠가 아닌 것으로 보고 실패 처리합니다.");

                    AddRegionHeader("Y 캘리퍼 (주황, 상하 경계)");
                    //2026-11-23 추가: 상하 경계는 다른 영상에서 찾을 수 있게 입력 영상·극성을 따로 고른다
                    AddCombo("Y 입력 영상", new[] { "Red", "Green", "Blue", "원점 전처리" }, () => o.mi_YSourceImage, v => o.mi_YSourceImage = v,
                        "상하 경계(원점 Y)를 찾을 영상입니다. X(띠 경계)와 다른 영상을 쓸 수 있습니다.\n" +
                        "Blue: 몸체 윗면 경계(밝음→어두움)가 잘 보입니다. 원점 전처리: 띠 윗끝(무늬 시작)을 찾을 때.");
                    AddEnum("Y 극성", o.PolarityType, () => o.YPolarityValue, v => o.YPolarityValue = v,
                        "위 → 아래로 볼 때의 밝기 변화입니다.\nLightToDark: 밝음→어두움 (몸체 윗면 경계)\nDarkToLight: 어두움→밝음 (원점 전처리에서 띠 윗끝)");
                    AddRegionField("중심 Y", () => o.md_YCenterY, v => o.md_YCenterY = v, o.SetVariableToRegion, "몸체 윗면 경계를 찾는 영역 중심 Y (px). 가로 위치는 찾은 띠 중심을 따라갑니다.");
                    AddRegionField("탐색 길이", () => o.md_YSearchLength, v => o.md_YSearchLength = v, o.SetVariableToRegion, "세로로 경계를 찾는 길이(px). 제품 높이 차이보다 커야 합니다.");
                    AddRegionField("투영 길이", () => o.md_YProjectionLength, v => o.md_YProjectionLength = v, o.SetVariableToRegion, "가로로 평균 내는 길이(px).");
                    AddDouble("Contrast", () => o.md_YContrast, v => o.md_YContrast = v, "몸체 경계로 인정할 최소 밝기 차.");
                    AddInt("필터 반크기", () => o.mi_YFilterHalfSize, v => o.mi_YFilterHalfSize = v, "에지를 찾기 전 평활 크기(px).");

                    AddRegionHeader("원점 보정");
                    AddDouble("보정 X", () => o.md_OffsetX, v => o.md_OffsetX = v, "캘리퍼 원점(띠 중심 X)에 더하는 값. [패턴 원점에 맞추기]로 자동 설정.");
                    AddDouble("보정 Y", () => o.md_OffsetY, v => o.md_OffsetY = v, "캘리퍼 원점(몸체 경계 Y)에 더하는 값. [패턴 원점에 맞추기]로 자동 설정.");
                    AddButton("패턴 원점에 맞추기", MatchOriginToPattern);

                    //2026-11-24 추가: 원점 확인 흐름 (기준 원점 비교 → 재검색 → 오른쪽 띠 검증)
                    AddRegionHeader("원점 확인 (기준 원점과 비교)");
                    AddNote(o.mb_RefSaved
                        ? string.Format(CultureInfo.InvariantCulture, "기준 원점: 띠 중심 X {0:F1}, 몸체 경계 Y {1:F1} (주황 +)", o.md_RefX, o.md_RefY)
                        : "⚠ 기준 원점이 없습니다. 정상 이미지에서 [이 툴 실행] 후 [기준 원점 저장]을 누르세요.\n저장 전에는 비교 없이 1차 캘리퍼 결과를 그대로 씁니다.");
                    AddButton("기준 원점 저장 (현재 결과)", SaveOriginReference);
                    AddDouble("바로 OK X (±T1)", () => o.md_T1X, v => o.md_T1X = v,
                        "찾은 왼쪽 띠 중심이 기준과 이 안이면 경고 없이 OK, T1~T2면 OK(경고).");   //2026-11-24 변경: 설명 수정
                    AddDouble("바로 OK Y (±T1)", () => o.md_T1Y, v => o.md_T1Y = v, "몸체 경계 Y가 기준과 이 안이면 경고 없이 OK.");
                    AddDouble("최대 틀어짐 X (±T2)", () => o.md_T2X, v => o.md_T2X = v,
                        "왼쪽 띠 중심(또는 패턴 대체 원점)이 기준과 이보다 다르면 '제품 정렬 불량'.");   //2026-11-24 변경: 설명 수정
                    AddDouble("최대 틀어짐 Y (±T2)", () => o.md_T2Y, v => o.md_T2Y = v, "몸체 경계 Y가 기준과 이보다 다르면 '제품 정렬 불량'.");
                    //2026-11-24 변경: 재검색 / 오른쪽 띠 확인 대신 1차 두 띠 동시 검출
                    AddCheck("1차: 두 띠 짝으로 찾기", () => o.mi_PairUse == 1, v => o.mi_PairUse = v ? 1 : 0,
                        "켜면 왼쪽 띠와 [띠 간격]만큼 오른쪽의 오른쪽 띠를 짝으로 찾습니다 (가장 확실).\n" +
                        "짝이 없으면 2차로 왼쪽 띠만 찾고 OK(경고: 오른쪽 띠 미확인)로 판정합니다.\n" +
                        "오른쪽 띠만으로는 원점을 잡지 않습니다 (비슷한 옅은 띠가 다른 곳에도 있음).");
                    //2026-11-24 변경: 설명의 sample 실측값을 48장 점검 결과로 수정 (띠 간격 553~558, 오른쪽 띠 폭 156~169)
                    AddDouble("띠 간격", () => o.md_RightOffset, v => o.md_RightOffset = v, "왼쪽 띠 중심 → 오른쪽 띠 중심 거리(px). sample 이미지 553~558 (권장 556).");
                    AddDouble("오른쪽 띠 폭", () => o.md_RightWidth, v => o.md_RightWidth = v, "오른쪽 띠 폭(px). sample 이미지 156~169 (권장 162).");
                    AddDouble("띠 간격 허용(±)", () => o.md_RightTolerance, v => o.md_RightTolerance = v, "두 띠 간격이 [띠 간격]에서 이만큼까지 달라도 짝으로 인정. sample 549~560.");   //2026-11-24 변경: 이름/설명
                    AddDouble("오른쪽 띠 Contrast", () => o.md_RightContrast, v => o.md_RightContrast = v, "오른쪽 띠 경계 최소 대비 (오른쪽 띠는 무늬가 약해 낮게, 권장 5).");
                    AddDouble("무늬 있음 기준 밝기", () => o.md_StripPresentLevel, v => o.md_StripPresentLevel = v,
                        "원점을 못 찾았을 때 X 영역 안 원점 전처리 밝기의 최대값이 이 이상이면 '영상 불량(흐림)', 미만이면 '제품 정렬 불량(띠 없음)'.");
                    //2026-11-24 변경: 3차 패턴 대체 (기본 사용, 기준 원점 ±T2 확인)
                    AddCheck("3차: 띠 실패 시 패턴으로 대체", () => o.mi_PatternFallback == 1, v => o.mi_PatternFallback = v ? 1 : 0,
                        "켜면 두 띠·왼쪽 띠를 모두 못 찾을 때 [3-1. 패턴]으로 원점을 찾습니다.\n" +
                        "패턴 원점도 기준 원점 ±T2 안이어야 인정하고, 벗어나면 '원점 실패(정렬 불량)'입니다.\n" +
                        "끄면 띠를 못 찾는 즉시 원점 실패로 판정합니다.");
                    AddButton("이 툴 실행", RunSelectedTool);
                    break;
                }
                case ToolKind.Pattern:
                {
                    ClsUvPattern p = UvVisionHeader.moPattern[d];
                    AddTrainedPatternView(p);
                    AddNote("파란 영역 = 검색 영역: 이 안에서만 패턴을 찾습니다.\n주황 영역 = 학습 영역: [패턴 학습] 때 이 안의 모양을 패턴으로 저장하고, 중심이 픽스처 원점이 됩니다.");
                    AddNote("학습: ① 정상 이미지를 띄움 ② 주황 영역을 기준(가운데 오일홀)에 드래그 ③ 파란 영역을 패턴이 움직일 범위로 조절 ④ [패턴 학습] ⑤ [검사 실행]으로 점수 확인 ⑥ [저장]");
                    AddDouble("Accept", () => p.md_AcceptThreshold, v => p.md_AcceptThreshold = v,
                        "이 점수(0~1) 이상이어야 패턴을 찾은 것으로 인정합니다. VPP: 0.5.\n낮추면 잘 찾지만 엉뚱한 곳을 찾을 위험이 커집니다.");
                    AddDouble("Contrast", () => p.md_ContrastThreshold, v => p.md_ContrastThreshold = v,
                        "이 값보다 약한 에지는 무시합니다. 영상이 어둡거나 대비가 약하면 낮춥니다.");
                    AddEnum("각도 방식", p.AngleZoneType, () => p.mi_AngleZoneMode, v => p.mi_AngleZoneMode = v,
                        "Nominal: 각도를 고정하고 회전을 찾지 않습니다 (빠름, VPP 값).\nLowHigh: 아래 최소~최대 각도 범위에서 회전도 찾습니다.");
                    AddDouble("각도 최소(°)", () => p.md_AngleLow, v => p.md_AngleLow = v, "각도 방식이 LowHigh일 때만 쓰입니다.");
                    AddDouble("각도 최대(°)", () => p.md_AngleHigh, v => p.md_AngleHigh = v, "각도 방식이 LowHigh일 때만 쓰입니다.");
                    AddEnum("스케일 방식", p.ScaleZoneType, () => p.mi_ScaleZoneMode, v => p.mi_ScaleZoneMode = v,
                        "Nominal: 크기를 고정합니다 (VPP 값).\nLowHigh: 아래 최소~최대 배율 범위에서 크기 변화도 찾습니다.");
                    AddDouble("스케일 최소", () => p.md_ScaleLow, v => p.md_ScaleLow = v, "스케일 방식이 LowHigh일 때만 쓰입니다.");
                    AddDouble("스케일 최대", () => p.md_ScaleHigh, v => p.md_ScaleHigh = v, "스케일 방식이 LowHigh일 때만 쓰입니다.");
                    AddCheck("극성 무시 (학습 시 적용)", () => p.mb_IgnorePolarity, v => p.mb_IgnorePolarity = v,
                        "켜면 밝기가 반전된 경계도 같은 패턴으로 봅니다. [패턴 학습]을 다시 해야 적용됩니다.");
                    AddRegionHeader("검색 영역 (파란색)");
                    AddRegionField("중심 X", () => p.md_SearchCenterX, v => p.md_SearchCenterX = v, p.SetVariableToRegion, "검색 영역 중심 X (px, 원본 영상 좌표)");
                    AddRegionField("중심 Y", () => p.md_SearchCenterY, v => p.md_SearchCenterY = v, p.SetVariableToRegion, "검색 영역 중심 Y (px)");
                    AddRegionField("폭", () => p.md_SearchSideX, v => p.md_SearchSideX = Math.Max(10, v), p.SetVariableToRegion, "검색 영역 가로 길이 (px). 패턴이 움직일 수 있는 범위보다 넓게 잡습니다.");
                    AddRegionField("높이", () => p.md_SearchSideY, v => p.md_SearchSideY = Math.Max(10, v), p.SetVariableToRegion, "검색 영역 세로 길이 (px)");
                    AddRegionHeader("학습 영역 (주황색)");
                    AddRegionField("중심 X", () => p.md_TrainCenterX, v => p.md_TrainCenterX = v, p.SetVariableToRegion, "학습 영역 중심 X (px). 학습하면 이 점이 픽스처 원점이 됩니다.");
                    AddRegionField("중심 Y", () => p.md_TrainCenterY, v => p.md_TrainCenterY = v, p.SetVariableToRegion, "학습 영역 중심 Y (px)");
                    AddRegionField("폭", () => p.md_TrainSideX, v => p.md_TrainSideX = Math.Max(10, v), p.SetVariableToRegion, "학습 영역 가로 길이 (px)");
                    AddRegionField("높이", () => p.md_TrainSideY, v => p.md_TrainSideY = Math.Max(10, v), p.SetVariableToRegion, "학습 영역 세로 길이 (px)");
                    //2026-11-23 추가: 학습 마스크
                    AddRegionHeader($"마스크 (학습 제외 영역, 빨간색) — {p.ml_MaskRects.Count}개");
                    AddNote("바니시·글씨처럼 제품마다 달라지는 부분을 학습에서 빼려면 마스크를 추가해 그 위에 맞춥니다.");
                    for (int m = 0; m < p.ml_MaskRects.Count; m++)
                    {
                        int mi = m;
                        AddNote($"마스크 {mi + 1}");
                        AddRegionField("중심 X", () => p.ml_MaskRects[mi][0], v => p.ml_MaskRects[mi][0] = v, p.SetVariableToRegion, "마스크 중심 X (px, 원본 좌표)");
                        AddRegionField("중심 Y", () => p.ml_MaskRects[mi][1], v => p.ml_MaskRects[mi][1] = v, p.SetVariableToRegion, "마스크 중심 Y (px)");
                        AddRegionField("폭", () => p.ml_MaskRects[mi][2], v => p.ml_MaskRects[mi][2] = Math.Max(1, v), p.SetVariableToRegion, "마스크 가로 길이 (px)");
                        AddRegionField("높이", () => p.ml_MaskRects[mi][3], v => p.ml_MaskRects[mi][3] = Math.Max(1, v), p.SetVariableToRegion, "마스크 세로 길이 (px)");
                        AddButton($"마스크 {mi + 1} 삭제", () => { p.RemoveMask(mi); _dirty = true; RunSelectedTool(); });
                    }

                    AddButton("마스크 영역 추가", () => { p.AddMask(); _dirty = true; RunSelectedTool(); });

                    //2026-11-23 추가: 원점 지정
                    AddRegionHeader("원점 (Origin)");
                    AddCheck("학습 영역 중심을 원점으로", () => p.mb_OriginAtCenter, v =>
                    {
                        p.SetRegionToVariable();
                        if (!v)
                        {
                            p.md_OriginX = p.md_TrainCenterX;
                            p.md_OriginY = p.md_TrainCenterY;
                        }

                        p.mb_OriginAtCenter = v;
                        p.SetVariableToRegion();
                        Dispatcher.BeginInvoke(new Action(RunSelectedTool));
                    }, "켜면 주황 학습 영역의 중심이 원점입니다.\n끄면 아래 X·Y 또는 분홍 점을 드래그해 원점을 직접 지정합니다.");
                    if (!p.mb_OriginAtCenter)
                    {
                        AddRegionField("원점 X", () => p.md_OriginX, v => p.md_OriginX = v, p.SetVariableToRegion, "패턴 원점 X (px, 원본 좌표). 학습 시 적용됩니다.");
                        AddRegionField("원점 Y", () => p.md_OriginY, v => p.md_OriginY = v, p.SetVariableToRegion, "패턴 원점 Y (px, 원본 좌표). 학습 시 적용됩니다.");
                    }

                    //2026-11-23 추가: VPP(FixturePattern)에 설정된 원점만 가져오기
                    AddButton("VPP 원점 가져오기", () => ImportPatternOriginFromVpp(p));

                    AddNote("⚠ 원점은 픽스처 기준점입니다. 원점을 바꾸고 다시 학습하면 원 찾기 원호와 C/L/R 영역이 같이 밀리므로 위치를 다시 확인하세요.");
                    AddNote("학습 영역·마스크·원점을 바꾼 뒤에는 [패턴 학습]을 다시 해야 적용됩니다.");
                    AddButton("패턴 학습", TrainPattern);
                    AddButton("이 툴 실행", RunSelectedTool);
                    break;
                }
                case ToolKind.Fixture:
                {
                    ClsUvFixture f = UvVisionHeader.moFixture[d];
                    AddCheck("패턴 회전 반영", () => f.mi_UseRotation == 1, v => f.mi_UseRotation = v ? 1 : 0,
                        "켜면 패턴의 회전각도까지 검사 영역에 반영합니다.\nVPP는 X/Y 위치만 연결했습니다 (회전 미사용).");
                    AddNote("픽스처 원점 = 패턴 학습 영역의 중심입니다. 원 찾기 원호와 C/L/R 영역은 이 원점 기준 좌표로 저장되어 패턴을 따라 움직입니다.");
                    AddNote(string.Format(CultureInfo.InvariantCulture, "현재 원점: X {0:F1}, Y {1:F1}, 회전 {2:F2}°",
                        f.md_FixX, f.md_FixY, CogMisc.RadToDeg(f.md_FixRotation)));
                    break;
                }
                case ToolKind.Circle:
                {
                    ClsUvCircle c = UvVisionHeader.moCircle[d];
                    AddNote("노란 원호 = 원을 찾는 영역(예상 위치). 드래그하거나 아래 값으로 맞춥니다.\n초록 원 = 찾은 원.");
                    AddInt("캘리퍼 수", () => c.mi_NumCalipers, v => c.mi_NumCalipers = v,
                        "원호를 따라 놓는 에지 측정 개수입니다. 많을수록 안정적이지만 느려집니다.");
                    AddDouble("탐색 길이", () => c.md_SearchLength, v => c.md_SearchLength = v,
                        "각 캘리퍼가 원호에 수직으로 에지를 찾는 길이(px)입니다.\n예상 원호와 실제 가장자리 차이보다 커야 합니다.");
                    AddDouble("투영 길이", () => c.md_ProjectionLength, v => c.md_ProjectionLength = v,
                        "캘리퍼의 폭(px)입니다. 클수록 잡음에 강하지만 휘어진 가장자리에서는 흐려집니다.");
                    AddInt("무시 개수", () => c.mi_NumToIgnore, v => c.mi_NumToIgnore = v,
                        "원을 맞출 때 가장 크게 벗어난 점을 몇 개 버릴지입니다. 바니시·찍힘 때문에 튀는 점을 걸러냅니다.");
                    AddEnum("탐색 방향", c.SearchDirectionType, () => c.mi_SearchDirection, v => c.mi_SearchDirection = v,
                        "캘리퍼가 에지를 찾는 방향입니다 (원 안쪽 → 바깥쪽 또는 반대).");
                    AddEnum("극성", c.PolarityType, () => c.mi_Edge0Polarity, v => c.mi_Edge0Polarity = v,
                        "찾을 에지의 밝기 변화 방향입니다. DarkToLight: 어두운→밝은, LightToDark: 밝은→어두운, Don'tCare: 둘 다.");
                    AddDouble("Contrast", () => c.md_ContrastThreshold, v => c.md_ContrastThreshold = v,
                        "이 값보다 약한 에지는 무시합니다.");
                    AddInt("필터 반크기", () => c.mi_FilterHalfSize, v => c.mi_FilterHalfSize = v,
                        "에지를 찾기 전에 평활하는 크기(px)입니다. 크면 잡음에 강하지만 위치가 둔해집니다.");
                    AddRegionHeader("원 찾는 영역 (노란 원호, 픽스처 기준)");
                    AddRegionField("중심 X", () => c.md_ArcCenterX, v => c.md_ArcCenterX = v, c.SetVariableToRegion, "예상 원 중심 X (픽스처 원점 기준 px)");
                    AddRegionField("중심 Y", () => c.md_ArcCenterY, v => c.md_ArcCenterY = v, c.SetVariableToRegion, "예상 원 중심 Y (픽스처 원점 기준 px)");
                    AddRegionField("반지름", () => c.md_ArcRadius, v => c.md_ArcRadius = Math.Max(10, v), c.SetVariableToRegion, "예상 원 반지름 (px)");
                    AddRegionField("시작 각도(°)", () => CogMisc.RadToDeg(c.md_ArcAngleStart), v => c.md_ArcAngleStart = CogMisc.DegToRad(v), c.SetVariableToRegion, "원호가 시작하는 각도");
                    AddRegionField("범위 각도(°)", () => CogMisc.RadToDeg(c.md_ArcAngleSpan), v => c.md_ArcAngleSpan = CogMisc.DegToRad(v), c.SetVariableToRegion, "원호가 펼쳐지는 각도");
                    AddButton("이 툴 실행", RunSelectedTool);
                    break;
                }
                case ToolKind.Blob:
                {
                    ClsUvBlob b = UvVisionHeader.moBlob[d];
                    int n = tool.BlobNum;
                    AddCheck("사용", () => b.mi_Use[n] == 1, v => b.mi_Use[n] = v ? 1 : 0, "끄면 이 영역은 검사하지 않습니다.");
                    if (n == UvVisionHeader.BLOB_RING)
                    {
                        AddNote("원 찾기 결과를 따라가는 띠 모양 영역입니다.");
                        AddDouble("SearchWidth", () => b.md_RingWidth, v => b.md_RingWidth = Math.Max(1, v),
                            "원판 가장자리에서 안쪽으로 검사할 띠의 폭(px)입니다. VPP: 150.");
                        AddDouble("시작 각도(°)", () => CogMisc.RadToDeg(b.md_RingAngleStart), v => b.md_RingAngleStart = CogMisc.DegToRad(v),
                            "띠 영역이 시작하는 각도입니다.");
                        AddDouble("범위 각도(°)", () => CogMisc.RadToDeg(b.md_RingAngleSpan), v => b.md_RingAngleSpan = CogMisc.DegToRad(v),
                            "띠 영역이 펼쳐지는 각도입니다. 360이면 원 전체입니다.");
                    }
                    else
                    {
                        AddNote("초록 영역을 드래그하거나 아래 값으로 위치·크기를 맞춥니다 (픽스처 기준이라 패턴을 따라 움직입니다).");
                        AddRegionHeader("검사 영역 (초록, 픽스처 기준)");
                        AddRegionField("중심 X", () => b.md_CenterX[n], v => b.md_CenterX[n] = v, b.SetVariableToRegion, "영역 중심 X (픽스처 원점 기준 px)");
                        AddRegionField("중심 Y", () => b.md_CenterY[n], v => b.md_CenterY[n] = v, b.SetVariableToRegion, "영역 중심 Y (픽스처 원점 기준 px)");
                        AddRegionField("폭", () => b.md_SideX[n], v => b.md_SideX[n] = Math.Max(1, v), b.SetVariableToRegion, "영역 가로 길이 (px)");
                        AddRegionField("높이", () => b.md_SideY[n], v => b.md_SideY[n] = Math.Max(1, v), b.SetVariableToRegion, "영역 세로 길이 (px)");
                        AddRegionField("회전(°)", () => CogMisc.RadToDeg(b.md_Rotation[n]), v => b.md_Rotation[n] = CogMisc.DegToRad(v), b.SetVariableToRegion, "영역 회전 각도");
                    }

                    AddEnum("분할 방식", b.SegmentationModeType, () => b.mi_SegmentationMode[n], v => b.mi_SegmentationMode[n] = v,
                        "불량 픽셀을 나누는 방법입니다. HardFixedThreshold: 아래 임계값으로 고정해 나눕니다 (VPP 값).");
                    AddEnum("극성", b.PolarityType, () => b.mi_Polarity[n], v => b.mi_Polarity[n] = v,
                        "LightBlobs: 임계값보다 밝은 픽셀을 불량으로 봅니다 (전처리 결과에서 바니시가 밝게 나옴).\nDarkBlobs: 임계값보다 어두운 픽셀을 불량으로 봅니다.");
                    AddInt("임계값", () => b.mi_Threshold[n], v => b.mi_Threshold[n] = Math.Max(0, Math.Min(255, v)),
                        "0~255. 전처리 결과 영상에서 이 밝기를 넘는 픽셀을 불량 후보로 봅니다.\n낮추면 옅은 바니시도 잡지만 과검출이 늘어납니다.");
                    AddInt("MinBlobSize", () => b.mi_MinPixels[n], v => b.mi_MinPixels[n] = Math.Max(1, v),
                        "이 픽셀 수보다 작은 덩어리는 불량으로 보지 않습니다. VPP: 150.");
                    if (b.mb_Run[n])
                    {
                        AddNote($"최근 결과: 불량 {b.mi_BlobCount[n]}개");
                    }

                    AddButton("이 툴 실행", RunSelectedTool);
                    break;
                }
                case ToolKind.Judge:
                {
                    ClsUvJudge j = UvVisionHeader.moJudge[d];
                    AddCheck("프로그램 툴로 검사 (끄면 기존 VPP)", () => j.mi_Use == 1, v => j.mi_Use = v ? 1 : 0,
                        "켜면 이 세팅으로 검사하고, 끄면 기존 uv.vpp로 검사합니다. 저장해야 적용됩니다.");
                    AddCheck("패턴 못 찾으면 NG", () => j.mi_PatternFailNG == 1, v => j.mi_PatternFailNG = v ? 1 : 0,
                        "패턴을 못 찾으면 검사 영역 위치를 알 수 없으므로 NG로 판정합니다.");
                    //2026-11-24 추가: 원점 확인 실패(정렬 불량 / 영상 불량) 판정
                    AddCheck("원점 확인 실패 시 NG", () => j.mi_OriginFailNG == 1, v => j.mi_OriginFailNG = v ? 1 : 0,
                        "하단 무늬 캘리퍼로 원점을 확인하지 못하면(정렬 불량 / 영상 불량) Blob 검사를 하지 않고 NG로 판정합니다. 끄면 OK로 넘어가므로 켜두는 것을 권장합니다.");
                    AddCheck("원 못 찾으면 NG", () => j.mi_CircleFailNG == 1, v => j.mi_CircleFailNG = v ? 1 : 0,
                        "원판 가장자리 원을 못 찾으면 NG로 판정합니다 (VPP: FindCircle not found).");
                    AddInt("허용 불량 개수", () => j.mi_AllowDefectCount, v => j.mi_AllowDefectCount = Math.Max(0, v),
                        "불량 덩어리가 이 개수 이하이면 OK입니다. VPP: 0개 (1개라도 있으면 NG).");
                    break;
                }
            }

            _isLoadingPanel = false;
        }

        //2026-11-23 추가: 학습된 패턴 화면 (VisionPro의 Train 이미지 보기와 같은 용도)
        private CogDisplay _trainedDisplay;
        private System.Windows.Forms.Integration.WindowsFormsHost _trainedHost;

        private void AddTrainedPatternView(ClsUvPattern pattern)
        {
            string state;
            if (!pattern.IsTrained)
            {
                state = "학습되지 않음 — 주황 영역을 기준 구멍에 맞추고 [패턴 학습]";
            }
            else if (pattern.ms_TrainedTime == "VPP")
            {
                state = "학습됨 (VPP에서 가져온 패턴)";
            }
            else
            {
                state = "학습됨 " + pattern.ms_TrainedTime;
            }

            ParameterPanel.Children.Add(new TextBlock
            {
                Text = "학습된 패턴: " + state,
                FontWeight = FontWeights.Bold,
                Foreground = pattern.IsTrained ? Brushes.ForestGreen : Brushes.Red,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

            _trainedDisplay = new CogDisplay { Dock = System.Windows.Forms.DockStyle.Fill };
            _trainedHost = new System.Windows.Forms.Integration.WindowsFormsHost { Child = _trainedDisplay };
            ParameterPanel.Children.Add(new Border
            {
                Height = 220,
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 8),
                Child = _trainedHost
            });

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_trainedDisplay == null || !pattern.IsTrained)
                {
                    return;
                }

                try
                {
                    _trainedDisplay.Image = pattern.GetTrainedImage();
                    _trainedDisplay.StaticGraphics.Clear();
                    foreach (ICogGraphic graphic in pattern.GetTrainedGraphics())
                    {
                        _trainedDisplay.StaticGraphics.Add(graphic, "Trained");
                    }

                    _trainedDisplay.Fit(true);
                }
                catch (Exception ex)
                {
                    AddLog("학습된 패턴을 표시하지 못했습니다: " + ex.Message);
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void DisposeTrainedDisplay()
        {
            if (_trainedDisplay != null)
            {
                _trainedDisplay.StaticGraphics.Clear();
                _trainedDisplay.Image = null;
            }

            _trainedHost?.Dispose();
            _trainedDisplay = null;
            _trainedHost = null;
        }

        private void AddHeader(string text)
        {
            ParameterPanel.Children.Add(new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
        }

        private void AddNote(string text)
        {
            ParameterPanel.Children.Add(new TextBlock { Text = text, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        }

        //2026-11-23 추가: 라벨·입력칸에 마우스를 올리면 파라미터 설명(툴팁)을 보여 준다.
        private Grid AddRow(string label, FrameworkElement control, string tip)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(tip))
            {
                text.Text = label + "  ⓘ";
                var toolTip = new ToolTip { Content = new TextBlock { Text = tip, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 } };
                grid.ToolTip = toolTip;
                ToolTipService.SetInitialShowDelay(grid, 200);
                ToolTipService.SetShowDuration(grid, 60000);
            }

            Grid.SetColumn(control, 1);
            grid.Children.Add(text);
            grid.Children.Add(control);
            ParameterPanel.Children.Add(grid);
            return grid;
        }

        private void AddInt(string label, Func<int> get, Action<int> set, string tip = null)
        {
            AddTextField(label, get().ToString(CultureInfo.InvariantCulture), text =>
            {
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)) return false;
                set(value);
                return true;
            }, tip);
        }

        private void AddDouble(string label, Func<double> get, Action<double> set, string tip = null)
        {
            AddTextField(label, get().ToString("0.###", CultureInfo.InvariantCulture), text =>
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return false;
                set(value);
                return true;
            }, tip);
        }

        //2026-11-23 추가: 영역 위치·크기를 숫자로 입력한다. 값이 바뀌면 화면 영역에 반영하고 그 툴을 다시 실행한다.
        private void AddRegionField(string label, Func<double> get, Action<double> set, Action setVariableToRegion, string tip = null)
        {
            AddTextField(label, get().ToString("0.##", CultureInfo.InvariantCulture), text =>
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return false;
                if (Math.Abs(value - get()) < 0.005) return true;   // 안 바뀌었으면 다시 실행하지 않음
                set(value);
                ApplyRegionInput(setVariableToRegion);
                return true;
            }, tip);
        }

        private void AddRegionHeader(string text)
        {
            ParameterPanel.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 2) });
        }

        private void AddTextField(string label, string initial, Func<string, bool> apply, string tip)
        {
            var box = new TextBox { Text = initial, Height = 26, VerticalContentAlignment = VerticalAlignment.Center };
            //2026-11-23 수정: 마지막으로 반영한 글자를 기억해 두고, 값이 실제로 바뀐 경우에만 변경 표시(_dirty)를 한다.
            //                 (이전에는 입력칸에서 포커스만 빠져도 LostFocus로 _dirty=true가 되어, 디스플레이를 넘길 때 변경 확인 창이 떴음)
            string lastText = (initial ?? string.Empty).Trim();
            void Commit()
            {
                if (_isLoadingPanel) return;
                string text = box.Text.Trim();
                if (text == lastText)
                {
                    box.Background = Brushes.White;
                    return;
                }

                if (apply(text))
                {
                    box.Background = Brushes.White;
                    lastText = text;
                    _dirty = true;
                }
                else
                {
                    box.Background = Brushes.MistyRose;
                }
            }

            box.LostFocus += (s, e) => Commit();
            box.KeyDown += (s, e) => { if (e.Key == Key.Enter) Commit(); };
            AddRow(label, box, tip);
        }

        private void AddCheck(string label, Func<bool> get, Action<bool> set, string tip = null)
        {
            var box = new CheckBox { IsChecked = get(), VerticalAlignment = VerticalAlignment.Center };
            box.Checked += (s, e) => { if (!_isLoadingPanel) { set(true); _dirty = true; } };
            box.Unchecked += (s, e) => { if (!_isLoadingPanel) { set(false); _dirty = true; } };
            AddRow(label, box, tip);
        }

        private void AddCombo(string label, string[] items, Func<int> get, Action<int> set, string tip = null)
        {
            var combo = new ComboBox { Height = 26 };
            foreach (string item in items) combo.Items.Add(item);
            combo.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, get()));
            combo.SelectionChanged += (s, e) => { if (!_isLoadingPanel && combo.SelectedIndex >= 0) { set(combo.SelectedIndex); _dirty = true; } };
            AddRow(label, combo, tip);
        }

        /// <summary>Cognex 열거형을 실제 DLL의 이름으로 보여 주고 정수 값으로 저장한다.</summary>
        private void AddEnum(string label, Type enumType, Func<int> get, Action<int> set, string tip = null)
        {
            if (enumType == null)
            {
                AddInt(label, get, set, tip);
                return;
            }

            var combo = new ComboBox { Height = 26 };
            var values = new List<int>();
            foreach (object value in Enum.GetValues(enumType))
            {
                values.Add(Convert.ToInt32(value));
                combo.Items.Add(Enum.GetName(enumType, value));
            }

            combo.SelectedIndex = values.IndexOf(get());
            combo.SelectionChanged += (s, e) =>
            {
                if (!_isLoadingPanel && combo.SelectedIndex >= 0)
                {
                    set(values[combo.SelectedIndex]);
                    _dirty = true;
                }
            };
            AddRow(label, combo, tip);
        }

        //2026-11-23 추가: VPP 패턴 원점을 읽어 원점 X·Y에 넣는다. 다른 파라미터는 그대로 둔다. 적용하려면 [패턴 학습]을 다시 해야 한다.
        private void ImportPatternOriginFromVpp(ClsUvPattern p)
        {
            var log = new List<string>();
            if (!UvVppImporter.ReadPatternOrigin(UvVisionHeader.ms_VppPath[_display_index], out double x, out double y, log))
            {
                foreach (string line in log) AddLog(line);
                return;
            }

            p.SetRegionToVariable();
            p.mb_OriginAtCenter = false;
            p.md_OriginX = x;
            p.md_OriginY = y;
            p.SetVariableToRegion();
            _dirty = true;
            AddLog(string.Format(CultureInfo.InvariantCulture,
                "VPP 원점을 가져왔습니다: X {0:F2}, Y {1:F2}. [패턴 학습]을 다시 해야 적용되고, [저장]해야 파일에 반영됩니다.", x, y));
            BuildParameterPanel();
            RunSelectedTool();
        }

        private void AddButton(string text, Action action)
        {
            var button = new Button { Content = text, Height = 30, Margin = new Thickness(0, 8, 0, 0) };
            button.Click += (s, e) =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    AddLog(text + " 실패: " + ex.Message);
                    MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };
            ParameterPanel.Children.Add(button);
        }

        #endregion

        #region 버튼

        //2026-11-23 추가: 현재 이미지에서 캘리퍼 원점과 패턴 원점을 둘 다 찾아, 캘리퍼 원점 + 보정 = 패턴 원점이 되게 맞춘다.
        // 그러면 어느 툴로 원점을 잡든 원 찾기 원호와 C/L/R 영역이 같은 자리에 놓인다.
        //2026-11-24 추가: 현재 이미지의 캘리퍼 결과를 기준 원점으로 저장 (저장 파일 반영은 [저장])
        private void SaveOriginReference()
        {
            if (_inputImage == null)
            {
                throw new InvalidOperationException("이미지가 없습니다. [이미지 열기]로 정상 이미지를 불러오세요.");
            }

            ClsUvOrigin o = UvVisionHeader.moOrigin[_display_index];
            bool saved = o.mb_RefSaved;
            o.mb_RefSaved = false;   // 비교 없이 1차 결과를 얻는다
            SyncRegions();
            ClsUvInspection.Excute(_display_index, _inputImage, UvRunStep.Origin, -1);
            if (!o.mb_FindResult)
            {
                o.mb_RefSaved = saved;
                throw new InvalidOperationException("캘리퍼 원점을 찾지 못했습니다: " + o.ms_FailReason);
            }

            o.SaveReference();
            _dirty = true;
            AddLog(string.Format(CultureInfo.InvariantCulture,
                "기준 원점을 저장했습니다: 띠 중심 X {0:F1}, 몸체 경계 Y {1:F1}. [저장]해야 파일에 반영됩니다.", o.md_RefX, o.md_RefY));
            RunSelectedTool();
        }

        private void MatchOriginToPattern()
        {
            if (_inputImage == null)
            {
                throw new InvalidOperationException("이미지가 없습니다. [이미지 열기]로 정상 이미지를 불러오세요.");
            }

            int d = _display_index;
            SyncRegions();
            UvInspectionResult r1 = ClsUvInspection.Excute(d, _inputImage, UvRunStep.Origin, -1);
            ClsUvOrigin o = UvVisionHeader.moOrigin[d];
            if (!o.mb_FindResult)
            {
                throw new InvalidOperationException("캘리퍼 원점을 찾지 못했습니다: " + o.ms_FailReason);
            }

            double stripX = o.md_StripCenterX, edgeY = o.md_BodyEdgeY;
            UvInspectionResult r2 = ClsUvInspection.Excute(d, _inputImage, UvRunStep.Pattern, -1);
            ClsUvPattern p = UvVisionHeader.moPattern[d];
            if (!p.mb_FindResult)
            {
                throw new InvalidOperationException("패턴을 찾지 못했습니다. 패턴이 바르게 찾는 정상 이미지에서 맞춰 주세요.");
            }

            o.md_StripCenterX = stripX;
            o.md_BodyEdgeY = edgeY;
            o.mb_FindResult = true;
            o.MatchOffsetTo(p.md_ResultX, p.md_ResultY);
            //2026-11-24 추가: 기준 원점이 없으면 이 이미지의 캘리퍼 결과를 기준 원점으로 같이 저장
            if (!o.mb_RefSaved)
            {
                o.md_RefX = stripX;
                o.md_RefY = edgeY;
                o.mb_RefSaved = true;
                AddLog(string.Format(CultureInfo.InvariantCulture, "기준 원점도 함께 저장했습니다: X {0:F1}, Y {1:F1}", stripX, edgeY));
            }

            _dirty = true;
            AddLog(string.Format(CultureInfo.InvariantCulture,
                "캘리퍼 원점을 패턴 원점에 맞췄습니다: 캘리퍼 ({0:F1}, {1:F1}) → 패턴 ({2:F1}, {3:F1}), 보정 X {4:F1}, Y {5:F1} (패턴 점수 {6:F2}). [저장]해야 파일에 반영됩니다.",
                stripX, edgeY, p.md_ResultX, p.md_ResultY, o.md_OffsetX, o.md_OffsetY, p.md_ResultScore));
            RunSelectedTool();
        }

        private void TrainPattern()
        {
            if (_inputImage == null)
            {
                throw new InvalidOperationException("학습할 이미지가 없습니다.");
            }

            int d = _display_index;
            ClsUvPreprocess preprocess = UvVisionHeader.moPreprocess[d];
            UvPreprocessImages images;
            lock (UvVisionHeader.SyncRoot)
            {
                images = preprocess.Excute(_inputImage);
                UvVisionHeader.moPattern[d].Train(images.Get(preprocess.mi_PatternImage));
            }

            _dirty = true;
            AddLog("패턴을 학습했습니다. 오른쪽 [학습된 패턴] 화면에서 학습된 윤곽을 확인하세요. 저장해야 파일에 반영됩니다.");
            RunSelectedTool();
        }

        private void OpenImageButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = "이미지|*.bmp;*.jpg;*.jpeg;*.png;*.tif;*.tiff|모든 파일|*.*" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                using (var bitmap = new System.Drawing.Bitmap(dialog.FileName))
                {
                    _inputImage = new CogImage24PlanarColor(bitmap);
                }

                AddLog("이미지: " + dialog.FileName);
                RunSelectedTool();
            }
            catch (Exception ex)
            {
                AddLog("이미지를 열지 못했습니다: " + ex.Message);
            }
        }

        private void ImportButton_Click(object sender, RoutedEventArgs e)
        {
            if (_display_index < 0)
            {
                return;
            }

            if (MessageBox.Show(this, "VPP 값으로 현재 디스플레이 설정을 덮어씁니다. 저장하기 전에는 파일이 바뀌지 않습니다.\n계속할까요?",
                    Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            ImportFromVpp(true);   //2026-11-23 수정: 사용자가 누른 가져오기만 변경으로 표시
            RunSelectedTool();
        }

        private void RunButton_Click(object sender, RoutedEventArgs e)
        {
            RunInspection();
            BuildParameterPanel();
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (_display_index < 0)
            {
                return;
            }

            try
            {
                SyncRegions();
                UvVisionHeader.SaveParameter(_display_index);
                _dirty = false;
                IsSaved = true;
                AddLog("저장했습니다: " + UvVisionHeader.GetSettingFolder(_display_index));
                MessageBox.Show(this, "저장했습니다.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AddLog("저장 실패: " + ex.Message);
                MessageBox.Show(this, "저장하지 못했습니다.\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        //2026-11-24 추가: 현재 STEP 설정(파라미터 · 기준 원점 · 원점 보정 · 학습 패턴)을 저장하고 다른 모든 UV STEP에 똑같이 적용
        private void ApplyAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_display_index < 0)
            {
                return;
            }

            var targets = new List<string>();
            for (int i = 0; i < UvVisionHeader.mi_DisplayCount; i++)
            {
                if (i != _display_index)
                {
                    targets.Add(UvVisionHeader.ms_SequenceName[i]);
                }
            }

            if (targets.Count == 0)
            {
                MessageBox.Show(this, "적용할 다른 UV STEP이 없습니다.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string message = $"현재 설정({UvVisionHeader.ms_SequenceName[_display_index]})을 저장하고 아래 STEP에 똑같이 적용합니다.\n" +
                             "(파라미터, 기준 원점, 원점 보정, 학습 패턴 포함 / 기존 설정 파일은 .bak으로 백업)\n\n" +
                             string.Join("\n", targets) + "\n\n진행할까요?";
            if (MessageBox.Show(this, message, Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                SyncRegions();
                List<string> applied = UvVisionHeader.CopySettingToAll(_display_index);
                _dirty = false;
                IsSaved = true;
                AddLog("모든 UV STEP에 적용했습니다: " + string.Join(", ", applied));
                MessageBox.Show(this, "저장하고 다음 STEP에 적용했습니다.\n" + string.Join("\n", applied), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                AddLog("모든 STEP 적용 실패: " + ex.Message);
                MessageBox.Show(this, "적용하지 못했습니다.\n" + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void UvSettingWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_dirty && _display_index >= 0)
            {
                if (MessageBox.Show(this, "저장하지 않은 변경이 있습니다. 버리고 닫을까요?",
                        Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }

                RevertDisplay(_display_index);
            }

            _display.StaticGraphics.Clear();
            _display.InteractiveGraphics.Clear();
            _display.Image = null;
            DisposeTrainedDisplay();
        }

        private void AddLog(string message)
        {
            LogTextBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            LogTextBox.ScrollToEnd();
        }

        #endregion
    }
}
