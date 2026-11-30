//2026-11-23 추가: uv.vpp FixturePattern(PMAlign, PatQuick) + FixtureC(Fixture) 단계
using Cognex.VisionPro;
using Cognex.VisionPro.CalibFix;
using Cognex.VisionPro.PMAlign;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;

namespace FAVIS
{
    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvPattern
    {
        private CogPMAlignTool CogToolPattern;
        private CogRectangleAffine CogRegionSearch;
        private CogRectangleAffine CogRegionTrain;
        private readonly List<CogRectangleAffine> CogRegionMasks = new List<CogRectangleAffine>();
        private CogPointMarker CogOriginMarker;

        //Parameter (VPP 기본값)
        [JsonProperty] public double md_AcceptThreshold = 0.5;
        [JsonProperty] public double md_ContrastThreshold = 10;
        [JsonProperty] public int mi_AngleZoneMode;          // CogPMAlignZoneAngle.Configuration (VPP: 0)
        [JsonProperty] public double md_AngleLow = -45;      // deg
        [JsonProperty] public double md_AngleHigh = 45;      // deg
        [JsonProperty] public int mi_ScaleZoneMode;          // CogPMAlignZoneScale.Configuration (VPP: 0)
        [JsonProperty] public double md_ScaleLow = 0.8;
        [JsonProperty] public double md_ScaleHigh = 1.2;
        [JsonProperty] public bool mb_IgnorePolarity = true;
        [JsonProperty] public string ms_TrainedTime = "";

        //2026-11-23 추가: 학습 마스크 (학습에서 제외할 사각 영역, 원본 좌표) — 영역마다 [중심X, 중심Y, 폭, 높이, 회전(rad)]
        [JsonProperty] public List<double[]> ml_MaskRects = new List<double[]>();

        //2026-11-23 추가: 패턴 원점. mb_OriginAtCenter = true면 학습 영역 중심, false면 md_OriginX/Y (원본 좌표)
        [JsonProperty] public bool mb_OriginAtCenter = true;
        [JsonProperty] public double md_OriginX = 1287;
        [JsonProperty] public double md_OriginY = 1154;     //2026-11-23 추가: 마지막 학습 시각 (VPP에서 가져온 패턴은 "VPP")

        // 검색 영역 (원본 좌표)
        [JsonProperty] public double md_SearchCenterX = 1287;
        [JsonProperty] public double md_SearchCenterY = 1154;
        [JsonProperty] public double md_SearchSideX = 2605;
        [JsonProperty] public double md_SearchSideY = 537;
        [JsonProperty] public double md_SearchRotation;
        [JsonProperty] public double md_SearchSkew;

        // 학습 영역 (원본 좌표)
        [JsonProperty] public double md_TrainCenterX = 1287;
        [JsonProperty] public double md_TrainCenterY = 1154;
        [JsonProperty] public double md_TrainSideX = 300;
        [JsonProperty] public double md_TrainSideY = 300;
        [JsonProperty] public double md_TrainRotation;
        [JsonProperty] public double md_TrainSkew;

        //Result
        public bool mb_FindResult;
        public double md_ResultX;
        public double md_ResultY;
        public double md_ResultRotation;
        public double md_ResultScore;

        public CogRectangleAffine SearchRegion => CogRegionSearch;
        public CogRectangleAffine TrainRegion => CogRegionTrain;
        public bool IsTrained => CogToolPattern.Pattern != null && CogToolPattern.Pattern.Trained;

        //2026-11-23 추가: 세팅 창 "학습된 패턴" 화면용.
        // Cognex 버전마다 함수 이름이 조금 달라 이름으로 찾아 호출한다.
        /// <summary>학습된 패턴 영상. 없으면 학습에 쓴 원본 영상.</summary>
        public ICogImage GetTrainedImage()
        {
            CogPMAlignPattern pattern = CogToolPattern.Pattern;
            if (pattern == null || !pattern.Trained)
            {
                return null;
            }

            try
            {
                var method = pattern.GetType().GetMethod("GetTrainedPatternImage", Type.EmptyTypes);
                if (method?.Invoke(pattern, null) is ICogImage trained)
                {
                    return trained;
                }
            }
            catch
            {
                // 아래 원본 영상으로 대신한다.
            }

            return pattern.TrainImage;
        }

        /// <summary>학습된 윤곽선(특징점) 그래픽. 지원하지 않으면 학습 영역 사각형.</summary>
        public List<ICogGraphic> GetTrainedGraphics()
        {
            var graphics = new List<ICogGraphic>();
            CogPMAlignPattern pattern = CogToolPattern.Pattern;
            if (pattern == null || !pattern.Trained)
            {
                return graphics;
            }

            foreach (string name in new[] { "CreateGraphicsFine", "CreateGraphicsCoarse" })
            {
                try
                {
                    var method = pattern.GetType().GetMethod(name, new[] { typeof(CogColorConstants) });
                    if (method?.Invoke(pattern, new object[] { CogColorConstants.Green }) is System.Collections.IEnumerable items)
                    {
                        foreach (object item in items)
                        {
                            if (item is ICogGraphic graphic)
                            {
                                graphics.Add(graphic);
                            }
                        }

                        if (graphics.Count > 0)
                        {
                            return graphics;
                        }
                    }
                }
                catch
                {
                    // 다음 방법으로 시도
                }
            }

            if (pattern.TrainRegion is ICogGraphic region)
            {
                ICogGraphic copy = region.CopyBase(CogCopyShapeConstants.BasicGraphics);
                if (copy is ICogGraphicInteractive interactive)
                {
                    interactive.Color = CogColorConstants.Orange;
                    interactive.Interactive = false;
                }

                graphics.Add(copy);
            }

            return graphics;
        }

        public Type AngleZoneType => CogEnum.GetEnumType(CogToolPattern.RunParams.ZoneAngle, "Configuration");
        public Type ScaleZoneType => CogEnum.GetEnumType(CogToolPattern.RunParams.ZoneScale, "Configuration");

        public void Initialize()
        {
            CogToolPattern = new CogPMAlignTool();
            CogRegionSearch = CreateRegion(CogColorConstants.Blue);
            CogRegionTrain = CreateRegion(CogColorConstants.Orange);
            CogOriginMarker = new CogPointMarker
            {
                Interactive = true,
                GraphicDOFEnable = CogPointMarkerDOFConstants.All,
                SizeInScreenPixels = 30,
                Color = CogColorConstants.Magenta
            };
            SetVariableToRegion();
        }

        public IReadOnlyList<CogRectangleAffine> MaskRegions => CogRegionMasks;
        public CogPointMarker OriginMarker => CogOriginMarker;

        /// <summary>학습 영역 안쪽에 마스크(제외) 영역을 하나 추가한다.</summary>
        public void AddMask()
        {
            SetRegionToVariable();
            ml_MaskRects.Add(new[] { md_TrainCenterX, md_TrainCenterY, Math.Max(10, md_TrainSideX / 4), Math.Max(10, md_TrainSideY / 4), 0.0 });
            SetVariableToRegion();
        }

        public void RemoveMask(int index)
        {
            SetRegionToVariable();
            if (index >= 0 && index < ml_MaskRects.Count)
            {
                ml_MaskRects.RemoveAt(index);
            }

            SetVariableToRegion();
        }

        /// <summary>학습에 쓸 원점 (원본 좌표)</summary>
        public double OriginX => mb_OriginAtCenter ? md_TrainCenterX : md_OriginX;
        public double OriginY => mb_OriginAtCenter ? md_TrainCenterY : md_OriginY;

        private static CogRectangleAffine CreateRegion(CogColorConstants color)
        {
            return new CogRectangleAffine
            {
                GraphicDOFEnable = CogRectangleAffineDOFConstants.All,
                Interactive = true,
                Color = color
            };
        }

        public void SetVariableToRegion()
        {
            CogRegionSearch.SetCenterLengthsRotationSkew(md_SearchCenterX, md_SearchCenterY, md_SearchSideX, md_SearchSideY, md_SearchRotation, md_SearchSkew);
            CogRegionTrain.SetCenterLengthsRotationSkew(md_TrainCenterX, md_TrainCenterY, md_TrainSideX, md_TrainSideY, md_TrainRotation, md_TrainSkew);

            if (ml_MaskRects == null)
            {
                ml_MaskRects = new List<double[]>();
            }

            ml_MaskRects.RemoveAll(m => m == null || m.Length < 4);
            while (CogRegionMasks.Count < ml_MaskRects.Count)
            {
                CogRegionMasks.Add(CreateRegion(CogColorConstants.Red));
            }

            if (CogRegionMasks.Count > ml_MaskRects.Count)
            {
                CogRegionMasks.RemoveRange(ml_MaskRects.Count, CogRegionMasks.Count - ml_MaskRects.Count);
            }

            for (int i = 0; i < ml_MaskRects.Count; i++)
            {
                double[] m = ml_MaskRects[i];
                CogRegionMasks[i].SetCenterLengthsRotationSkew(m[0], m[1], Math.Max(1, m[2]), Math.Max(1, m[3]), m.Length > 4 ? m[4] : 0, 0);
            }

            CogOriginMarker.X = OriginX;
            CogOriginMarker.Y = OriginY;
        }

        public void SetRegionToVariable()
        {
            md_SearchCenterX = CogRegionSearch.CenterX;
            md_SearchCenterY = CogRegionSearch.CenterY;
            md_SearchSideX = CogRegionSearch.SideXLength;
            md_SearchSideY = CogRegionSearch.SideYLength;
            md_SearchRotation = CogRegionSearch.Rotation;
            md_SearchSkew = CogRegionSearch.Skew;

            md_TrainCenterX = CogRegionTrain.CenterX;
            md_TrainCenterY = CogRegionTrain.CenterY;
            md_TrainSideX = CogRegionTrain.SideXLength;
            md_TrainSideY = CogRegionTrain.SideYLength;
            md_TrainRotation = CogRegionTrain.Rotation;
            md_TrainSkew = CogRegionTrain.Skew;

            for (int i = 0; i < CogRegionMasks.Count && i < ml_MaskRects.Count; i++)
            {
                CogRectangleAffine r = CogRegionMasks[i];
                ml_MaskRects[i] = new[] { r.CenterX, r.CenterY, r.SideXLength, r.SideYLength, r.Rotation };
            }

            if (!mb_OriginAtCenter)
            {
                md_OriginX = CogOriginMarker.X;
                md_OriginY = CogOriginMarker.Y;
            }
        }

        /// <summary>학습 영역으로 패턴을 학습한다 (PatQuick). 원점은 학습 영역 중심.</summary>
        public void Train(CogImage8Grey image)
        {
            if (image == null)
            {
                throw new ArgumentNullException(nameof(image), "학습할 이미지가 없습니다.");
            }

            SetRegionToVariable();
            var pattern = new CogPMAlignPattern();
            CogEnum.Set(pattern, "TrainAlgorithm",
                CogEnum.ValueOf(pattern, "TrainAlgorithm", "PatQuick", CogEnum.Get(pattern, "TrainAlgorithm")));
            pattern.IgnorePolarity = mb_IgnorePolarity;
            pattern.TrainImage = image;
            pattern.TrainRegion = CogRegionTrain;
            //2026-11-23 변경: 원점을 직접 지정할 수 있게 함 (원래: 항상 학습 영역 중심)
            pattern.Origin.TranslationX = OriginX;
            pattern.Origin.TranslationY = OriginY;
            //2026-11-23 추가: 마스크 영역은 학습에서 제외 (마스크 영상 0 = 제외, 255 = 사용)
            if (ml_MaskRects.Count > 0)
            {
                pattern.TrainImageMask = CreateTrainMask(image);
            }

            pattern.Train();
            CogToolPattern.Pattern = pattern;
            ms_TrainedTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        }

        /// <summary>학습 마스크 영상: 전체 255, 마스크 사각형 안쪽 0</summary>
        private CogImage8Grey CreateTrainMask(CogImage8Grey image)
        {
            int width = image.Width;
            int height = image.Height;
            var mask = new CogImage8Grey(width, height);
            ICogImage8PixelMemory memory = mask.Get8GreyPixelMemory(CogImageDataModeConstants.ReadWrite, 0, 0, width, height);
            try
            {
                var row = new byte[width];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++) row[x] = 255;

                    foreach (double[] m in ml_MaskRects)
                    {
                        double cx = m[0], cy = m[1], hw = m[2] / 2, hh = m[3] / 2, rot = m.Length > 4 ? m[4] : 0;
                        double cos = Math.Cos(rot), sin = Math.Sin(rot);
                        double reach = Math.Sqrt(hw * hw + hh * hh);
                        if (y < cy - reach || y > cy + reach) continue;

                        int x0 = Math.Max(0, (int)Math.Floor(cx - reach));
                        int x1 = Math.Min(width - 1, (int)Math.Ceiling(cx + reach));
                        for (int x = x0; x <= x1; x++)
                        {
                            double dx = x - cx, dy = y - cy;
                            double u = dx * cos + dy * sin;     // 사각형 X축 방향 성분
                            double v = -dx * sin + dy * cos;    // 사각형 Y축 방향 성분
                            if (Math.Abs(u) <= hw && Math.Abs(v) <= hh) row[x] = 0;
                        }
                    }

                    System.Runtime.InteropServices.Marshal.Copy(row, 0, memory.Scan0 + y * memory.Stride, width);
                }
            }
            finally
            {
                memory.Dispose();
            }

            return mask;
        }

        /// <summary>VPP에서 가져온 학습 패턴을 그대로 쓴다.</summary>
        public void SetPattern(CogPMAlignPattern pattern)
        {
            ms_TrainedTime = "VPP";
            if (pattern != null)
            {
                CogToolPattern.Pattern = pattern;
                mb_IgnorePolarity = pattern.IgnorePolarity;
            }
        }

        public void SavePattern(string path)
        {
            if (IsTrained)
            {
                CogSerializer.SaveObjectToFile(CogToolPattern.Pattern, path);
            }
        }

        public void LoadPattern(string path)
        {
            if (!File.Exists(path))
            {
                return;
            }

            if (CogSerializer.LoadObjectFromFile(path) is CogPMAlignPattern pattern)
            {
                CogToolPattern.Pattern = pattern;
            }

            SetVariableToRegion();
        }

        public void Excute(CogImage8Grey image)
        {
            mb_FindResult = false;
            md_ResultScore = 0;
            if (!IsTrained)
            {
                throw new InvalidOperationException("패턴이 학습되지 않았습니다.");
            }

            CogPMAlignRunParams runParams = CogToolPattern.RunParams;
            runParams.AcceptThreshold = md_AcceptThreshold;
            runParams.ContrastThreshold = md_ContrastThreshold;
            CogEnum.Set(runParams.ZoneAngle, "Configuration", mi_AngleZoneMode);
            runParams.ZoneAngle.Low = CogMisc.DegToRad(md_AngleLow);
            runParams.ZoneAngle.High = CogMisc.DegToRad(md_AngleHigh);
            CogEnum.Set(runParams.ZoneScale, "Configuration", mi_ScaleZoneMode);
            runParams.ZoneScale.Low = md_ScaleLow;
            runParams.ZoneScale.High = md_ScaleHigh;

            CogToolPattern.InputImage = image;
            //2026-11-23 변경: 검색 영역이 영상 밖으로 나가면 PMAlign이 "영역이 이미지 밖" 에러를 내므로 영상 안으로 잘라서 쓴다.
            CogToolPattern.SearchRegion = ClipToImage(CogRegionSearch, image);
            CogToolPattern.Run();
            UvToolRun.Check(CogToolPattern, "FixturePattern");

            if (CogToolPattern.Results == null || CogToolPattern.Results.Count == 0)
            {
                return;
            }

            CogPMAlignResult best = CogToolPattern.Results[0];
            CogTransform2DLinear pose = best.GetPose();
            md_ResultX = pose.TranslationX;
            md_ResultY = pose.TranslationY;
            md_ResultRotation = pose.Rotation;
            md_ResultScore = best.Score;
            mb_FindResult = true;
        }

        /// <summary>회전·기울기가 없는 사각 영역을 영상 범위로 자른다. 회전된 영역은 그대로 쓴다.</summary>
        private static CogRectangleAffine ClipToImage(CogRectangleAffine region, ICogImage image)
        {
            if (image == null || Math.Abs(region.Rotation) > 1e-6 || Math.Abs(region.Skew) > 1e-6)
            {
                return region;
            }

            double x0 = Math.Max(0, region.CenterX - region.SideXLength / 2);
            double y0 = Math.Max(0, region.CenterY - region.SideYLength / 2);
            double x1 = Math.Min(image.Width, region.CenterX + region.SideXLength / 2);
            double y1 = Math.Min(image.Height, region.CenterY + region.SideYLength / 2);
            if (x1 - x0 < 2 || y1 - y0 < 2)
            {
                throw new InvalidOperationException("패턴 검색 영역이 영상 밖에 있습니다. 검색 영역(파란 영역)을 다시 맞추세요.");
            }

            if (x0 == region.CenterX - region.SideXLength / 2 && x1 == region.CenterX + region.SideXLength / 2 &&
                y0 == region.CenterY - region.SideYLength / 2 && y1 == region.CenterY + region.SideYLength / 2)
            {
                return region;
            }

            var clipped = new CogRectangleAffine();
            clipped.SetCenterLengthsRotationSkew((x0 + x1) / 2, (y0 + y1) / 2, x1 - x0, y1 - y0, 0, 0);
            return clipped;
        }

        public ICogGraphic GetResultGraphic()
        {
            if (!mb_FindResult || CogToolPattern.Results == null || CogToolPattern.Results.Count == 0)
            {
                return null;
            }

            return CogToolPattern.Results[0].CreateResultGraphics(CogPMAlignResultGraphicConstants.MatchRegion);
        }
    }

    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvFixture
    {
        public const string FixtureSpaceName = "FixtureC";
        private CogFixtureTool CogToolFixture;

        //Parameter
        [JsonProperty] public int mi_UseRotation;   // VPP: 패턴 X/Y만 연결 (회전 미사용)

        //Result
        public double md_FixX;
        public double md_FixY;
        public double md_FixRotation;

        public void Initialize()
        {
            // 픽스처 좌표계 이름은 툴 이름을 따른다 (VPP: @\FixtureC)
            CogToolFixture = new CogFixtureTool { Name = FixtureSpaceName };
            CogToolFixture.RunParams.GetType().GetProperty("FixturedSpaceName")?.SetValue(CogToolFixture.RunParams, FixtureSpaceName);

            //2026-11-23 추가: 같은 영상에 다른 디스플레이(다른 픽스처 툴 인스턴스)가 이미 @\FixtureC를 붙여 둔 경우
            //                 "이 픽스처 도구가 만들지 않은 좌표 공간을 수정했습니다" 오류가 나므로 중복 처리를 '호환(Compatibility)'으로 둔다.
            //                 (설정 창에서 같은 이미지로 STEP#1 → STEP#2로 넘길 때 발생, VPP 기본 툴과 같은 동작)
            foreach (object target in new object[] { CogToolFixture, CogToolFixture.RunParams })
            {
                int compatibility = CogEnum.ValueOf(target, "FixturedSpaceNameDuplicateHandling", "Compatibility", -1);
                if (compatibility >= 0)
                {
                    CogEnum.Set(target, "FixturedSpaceNameDuplicateHandling", compatibility);
                }
            }
        }

        /// <summary>패턴 결과로 픽스처 원점을 정한다 (VPP 링크: Pose.TranslationX/Y → UnfixturedFromFixturedTransform)</summary>
        public void SetOrigin(ClsUvPattern pattern)
        {
            md_FixX = pattern.md_ResultX;
            md_FixY = pattern.md_ResultY;
            md_FixRotation = mi_UseRotation == 1 ? pattern.md_ResultRotation : 0;

            var transform = new CogTransform2DLinear();
            transform.TranslationX = md_FixX;
            transform.TranslationY = md_FixY;
            transform.Rotation = md_FixRotation;
            CogToolFixture.RunParams.UnfixturedFromFixturedTransform = transform;
        }

        //2026-11-23 추가: 하단 무늬 캘리퍼(ClsUvOrigin)로 찾은 원점을 픽스처 원점으로 쓴다 (회전 없음)
        public void SetOrigin(double x, double y, double rotation)
        {
            md_FixX = x;
            md_FixY = y;
            md_FixRotation = mi_UseRotation == 1 ? rotation : 0;

            var transform = new CogTransform2DLinear();
            transform.TranslationX = md_FixX;
            transform.TranslationY = md_FixY;
            transform.Rotation = md_FixRotation;
            CogToolFixture.RunParams.UnfixturedFromFixturedTransform = transform;
        }

        /// <summary>영상에 @\FixtureC 좌표계를 붙인다.</summary>
        public ICogImage Excute(ICogImage image)
        {
            CogToolFixture.InputImage = image;
            CogToolFixture.Run();
            UvToolRun.Check(CogToolFixture, "FixtureC");
            return CogToolFixture.OutputImage;
        }
    }
}
