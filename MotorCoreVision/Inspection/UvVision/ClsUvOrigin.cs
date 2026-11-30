//2026-11-23 추가: 하단 무늬(세로 띠)로 원점을 먼저 찾는 툴. 실패하면 기존 패턴(FixturePattern)으로 원점을 찾는다.
// 순서:
//   1) 원점 전처리: Blue → 그레이 모폴로지 팽창 − 침식(무늬 강조) → 닫기 NxM → Median 3x3
//      (줄무늬가 있는 띠만 밝은 막대로 남고 바탕은 어두워진다. sample 이미지 기준 띠 ≈ 100~135, 바탕 ≈ 4)
//   2) X 캘리퍼: 전처리 영상에서 띠를 가로질러 상승 에지(DarkToLight)와 하강 에지(LightToDark)를 찾아
//      폭이 [예상 폭 ± 허용]인 쌍을 고르고, 그 가운데를 원점 X로 쓴다.
//   3) Y 캘리퍼: 원본 Blue 영상에서 띠 중심선을 따라 위 → 아래로 몸체 윗면 경계(밝음 → 어두움)를 찾아 원점 Y로 쓴다.
//   4) 원점 = (X, Y) + 보정값. 보정값은 [패턴 원점에 맞추기]로 기존 패턴 원점과 같은 점이 되게 맞춘다.
using Cognex.VisionPro;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.ImageProcessing;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace FAVIS
{
    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvOrigin
    {
        // ---- 사용 / 입력 ----
        [JsonProperty] public int mi_Use = 1;                       // 1: 캘리퍼로 원점 먼저 찾기, 0: 패턴만 사용
        [JsonProperty] public int mi_SourceImage = ClsUvPreprocess.BLUE;

        // ---- 원점 전처리 ----
        //2026-11-23 추가: 엣지(무늬) 강조 방식. 0: 모폴로지 그라디언트(팽창 − 침식), 1: Sobel 엣지 크기(CogSobelEdgeTool)
        [JsonProperty] public int mi_EdgeMethod = EDGE_SOBEL;
        public const int EDGE_MORPHOLOGY = 0;
        public const int EDGE_SOBEL = 1;
        /// <summary>마지막 전처리에서 실제로 쓴 방식 (Sobel을 못 쓰면 모폴로지로 대신함)</summary>
        public string ms_EdgeMethodUsed = string.Empty;
        [JsonProperty] public int mi_GradientSize = 3;              // 팽창 − 침식 커널 (무늬 강조)
        [JsonProperty] public int mi_CloseSize = 15;                // 닫기 커널 (무늬를 덩어리로)
        [JsonProperty] public int mi_MedianUse = 1;

        //2026-11-25 추가: 띠 극성 (하단부 대응)
        //  0: 무늬 띠 (상단부) - 매끈한 몸체 사이에 무늬가 있는 홈. 원점 전처리 영상에서 밝은 막대 = [상승 → 하강] 쌍
        //  1: 매끈한 홈 (하단부) - 몸체 전체가 적층 무늬이고 홈 안쪽만 매끈하고 어둡다 = [하강 → 상승] 쌍
        //  설정 파일에 값이 없으면 0(기존 동작)
        [JsonProperty] public int mi_StripPolarity = STRIP_TEXTURE;
        public const int STRIP_TEXTURE = 0;
        public const int STRIP_GROOVE = 1;
        public bool IsGroove => mi_StripPolarity == STRIP_GROOVE;

        //2026-11-25 추가: X 캘리퍼(띠 경계)를 찾을 영상. 0 Red, 1 Green, 2 Blue, 3 원점 전처리(기존 동작)
        //  하단부(매끈한 홈)는 원본 Green에서 홈 경계가 가장 잘 보인다 (하단부 6장 실측: Green 6/6, Blue 4/6)
        [JsonProperty] public int mi_XSourceImage = X_SOURCE_TEXTURE;
        public const int X_SOURCE_TEXTURE = 3;

        /// <summary>2026-11-25 추가: 마지막 실행에서 X 캘리퍼에 쓴 영상 (세팅 창 [원점 전처리] 보기용)</summary>
        public CogImage8Grey mo_XImage;

        /// <summary>2026-11-25 추가: X 입력 영상 이름 (결과 줄 표시용)</summary>
        public string XSourceName
        {
            get
            {
                switch (mi_XSourceImage)
                {
                    case ClsUvPreprocess.RED: return "원본 Red";
                    case ClsUvPreprocess.GREEN: return "원본 Green";
                    case ClsUvPreprocess.BLUE: return "원본 Blue";
                    default: return ms_EdgeMethodUsed;
                }
            }
        }

        //2026-11-25 추가: 하단부(매끈한 홈) 권장값. 하단부 6장(2·4·6·8·10·12_Hik_1) 조건 비교 결과
        //  - X: 원본 Green이 6/6 정확, 분리도(진짜 경계 대비 / 가장 강한 가짜 후보) 3.6. Sobel·모폴로지 전처리는 24조건 모두 1~3장 오검출
        //  - X 영역은 몸체 경계 바로 아래(Y 1450~1750)가 무늬 대비가 커서 기존(1700~1900)보다 좋음 (분리도 2.1 → 3.6)
        //  - Contrast: 진짜 경계 최소 약 8.7, 가짜 후보 최대 약 3.6 → 6
        //  - Y: Green, 몸체 경계 1333~1338, 경계 대비 104 이상 / 다른 경계 51 이하 → 30
        //  기준 원점·보정값·패턴은 바꾸지 않는다 (정상 이미지에서 [기준 원점 저장]을 따로 눌러야 함)
        public void ApplyGroovePreset()
        {
            mi_Use = 1;
            mi_StripPolarity = STRIP_GROOVE;
            mi_XSourceImage = ClsUvPreprocess.GREEN;
            md_XCenterX = 1300;
            md_XCenterY = 1600;
            md_XSearchLength = 800;
            md_XProjectionLength = 300;
            mi_XFilterHalfSize = 6;
            md_XContrast = 6;
            md_ExpectedWidth = 200;
            md_WidthTolerance = 30;
            mi_PairUse = 0;
            mi_YSourceImage = ClsUvPreprocess.GREEN;
            md_YCenterY = 1340;
            md_YSearchLength = 160;
            md_YProjectionLength = 80;
            mi_YFilterHalfSize = 4;
            md_YContrast = 30;
            mi_YPolarity = -1;
            SetVariableToRegion();
        }

        // ---- X 캘리퍼 (전처리 영상, 띠 양쪽 경계) ----
        [JsonProperty] public double md_XCenterX = 1300;
        [JsonProperty] public double md_XCenterY = 1800;
        [JsonProperty] public double md_XSearchLength = 800;        // 탐색 길이 (가로)
        [JsonProperty] public double md_XProjectionLength = 200;    // 투영 길이 (세로)
        [JsonProperty] public double md_XContrast = 15;         // sample 1.png 실측: 정상 띠 경계 20~35
        [JsonProperty] public int mi_XFilterHalfSize = 4;
        [JsonProperty] public double md_ExpectedWidth = 200;        // 띠 폭 (px)
        [JsonProperty] public double md_WidthTolerance = 30;

        // ---- Y 캘리퍼 (원본 영상, 몸체 윗면 경계) ----
        //2026-11-23 추가: Y(상하 경계)를 찾을 영상을 따로 고른다. 0 Red, 1 Green, 2 Blue, 3 원점 전처리
        [JsonProperty] public int mi_YSourceImage = ClsUvPreprocess.BLUE;
        public const int Y_SOURCE_TEXTURE = 3;
        [JsonProperty] public double md_YCenterY = 1410;            // 탐색 중심 Y (X는 찾은 띠 중심을 따라감)
        [JsonProperty] public double md_YSearchLength = 220;        // 탐색 길이 (세로)
        [JsonProperty] public double md_YProjectionLength = 80;     // 투영 길이 (가로)
        [JsonProperty] public double md_YContrast = 8;   //2026-11-24 변경(sample 48장 점검): 10 → 8 (정상 몸체 경계 최소 대비 약 12)
        [JsonProperty] public int mi_YFilterHalfSize = 4;
        [JsonProperty] public int mi_YPolarity = -1;                // CogCaliper.Edge0Polarity 값. -1: LightToDark(밝음→어두움, 위→아래)

        // ---- 원점 보정 (캘리퍼 원점 → 픽스처 원점) ----
        [JsonProperty] public double md_OffsetX;
        [JsonProperty] public double md_OffsetY;
        // 보정값을 [패턴 원점에 맞추기]로 정했는지. 정하기 전에는 검사에서 캘리퍼 원점을 쓰지 않는다
        // (보정 없이 쓰면 원 찾기 원호와 C/L/R 영역이 기존 패턴 원점 기준과 어긋나기 때문).
        [JsonProperty] public bool mb_OffsetMatched;

        /// <summary>검사에서 캘리퍼 원점을 쓰는지 (사용 + 보정 완료)</summary>
        public bool IsActive => mi_Use == 1 && mb_OffsetMatched;

        //2026-11-24 추가: 원점 확인 흐름 (기준 원점 비교 → 재검색 → 오른쪽 띠 검증)
        [JsonProperty] public bool mb_RefSaved;
        [JsonProperty] public double md_RefX;                       // 기준 원점 (보정 전: 띠 중심 X)
        [JsonProperty] public double md_RefY;                       // 기준 원점 (보정 전: 몸체 경계 Y)
        [JsonProperty] public double md_T1X = 80;                   // 이 안이면 바로 OK. //2026-11-24 변경(sample 48장 점검): 30 → 80 (정상 제품 X 편차 -57~+68)
        [JsonProperty] public double md_T1Y = 30;   //2026-11-24 변경(sample 48장 점검): 20 → 30 (정상 제품 Y 편차 -27~+21)
        [JsonProperty] public double md_T2X = 150;                  // 최대 허용 틀어짐 (넘으면 정렬 불량)
        [JsonProperty] public double md_T2Y = 60;
        //2026-11-24 변경: 재검색(역확인①) / 오른쪽 띠 확인(역확인②) 대신 두 띠 동시 검출 → 왼쪽 띠만 → 패턴 순서로 변경
        [JsonProperty] public int mi_PairUse = 1;                   // 1차: 두 띠(왼쪽 + 오른쪽)를 짝으로 찾기. 끄면 왼쪽 띠만 찾음
        [JsonProperty] public double md_LeftTextureLevel = 80;      // 왼쪽 띠로 인정할 최소 무늬 밝기. 실제 설정(Green, 필터 10) 실측 32.png 138, 14.png 106 → sample 환산 왼쪽 108~141, 옅은 띠 ≤ 48
        [JsonProperty] public double md_RightOffset = 556;          // 왼쪽 띠 중심 → 오른쪽 띠 중심 (px). //2026-11-24 변경(sample 48장 점검): 558 → 556 (실측 553~558)
        [JsonProperty] public double md_RightWidth = 162;   //2026-11-24 변경(sample 48장 점검): 170 → 162 (실측 156~169)
        [JsonProperty] public double md_RightTolerance = 25;        // 예측 위치와 허용 차이. //2026-11-24 변경(sample 48장 점검): 40 → 25 (실측 차이 5 이내)
        [JsonProperty] public double md_RightContrast = 5;   //2026-11-24 변경(sample 48장 점검): 10 → 5 (오른쪽 띠 대비 6~25로 약함. 10이면 정상 7·8·18·24번이 확인 실패, 5에서 엉뚱한 위치 통과 0/273)
        [JsonProperty] public double md_StripPresentLevel = 20;     // 영상 불량/정렬 불량 구분 밝기. //2026-11-24 점검: 실제 설정 환산 흐림 33~48, 정렬 불량 5~7 → 20 유지
        [JsonProperty] public int mi_PatternFallback = 1;           // 원점 실패 시 패턴으로 대체 (3차). //2026-11-24 변경: 기본 사용 (패턴 원점도 기준 원점 ±T2 안이어야 인정)

        public const int FAIL_NONE = 0, FAIL_ALIGN = 1, FAIL_IMAGE = 2, FAIL_VERIFY = 3;

        //2026-11-24 추가: 실패 종류 이름 (자동 검사 결과 메시지용)
        public string FailKindName
        {
            get
            {
                switch (mi_FailKind)
                {
                    case FAIL_ALIGN: return "정렬 불량";
                    case FAIL_IMAGE: return "영상 불량";
                    case FAIL_VERIFY: return "원점 확인 불가";
                    default: return string.Empty;
                }
            }
        }
        public int mi_FailKind;
        public bool mb_Warning;
        public string ms_Path = string.Empty;
        public bool mb_PairFound;          //2026-11-24 추가: 1차(두 띠)로 찾았는지
        public double md_LeftTexture;      //2026-11-24 추가: 찾은 왼쪽 띠 무늬 밝기
        public double md_RightStripX = double.NaN;
        public double md_RightEdgeLeftX = double.NaN;    //2026-11-24 추가: 오른쪽 띠 양쪽 경계 (그래픽용)
        public double md_RightEdgeRightX = double.NaN;
        public double md_StripLevel;

        // ---- 결과 ----
        public bool mb_FindResult;
        public string ms_FailReason;
        public double md_ResultX;          // 보정 후 원점
        public double md_ResultY;
        public double md_EdgeLeftX;
        public double md_EdgeRightX;
        public double md_StripCenterX;     // 보정 전
        public double md_BodyEdgeY;        // 보정 전
        public double md_Width;
        public double md_ContrastLeft;
        public double md_ContrastRight;
        public double md_ContrastY;
        public CogImage8Grey mo_TextureImage;

        private CogIPOneImageTool CogToolDilate;
        private CogIPOneImageTool CogToolErode;
        private CogIPTwoImageSubtractTool CogToolGradient;
        private CogIPOneImageTool CogToolClose;
        private CogIPOneImageGreyMorphologyNxM CogDilate;
        private CogIPOneImageGreyMorphologyNxM CogErode;
        private CogIPOneImageGreyMorphologyNxM CogClose;
        private CogIPOneImageMedian3x3 CogMedian;
        private CogCaliperTool CogToolCaliperX;
        private CogCaliperTool CogToolCaliperY;

        private CogRectangleAffine CogRegionX;
        private CogRectangleAffine CogRegionY;

        public void Initialize()
        {
            CogToolDilate = new CogIPOneImageTool();
            CogToolErode = new CogIPOneImageTool();
            CogToolGradient = new CogIPTwoImageSubtractTool();
            CogToolClose = new CogIPOneImageTool();
            CogDilate = new CogIPOneImageGreyMorphologyNxM();
            CogErode = new CogIPOneImageGreyMorphologyNxM();
            CogClose = new CogIPOneImageGreyMorphologyNxM();
            CogMedian = new CogIPOneImageMedian3x3();
            CogToolCaliperX = new CogCaliperTool();
            CogToolCaliperY = new CogCaliperTool();

            CogRegionX = new CogRectangleAffine
            {
                GraphicDOFEnable = CogRectangleAffineDOFConstants.All,
                Interactive = true,
                Color = CogColorConstants.Cyan
            };
            CogRegionY = new CogRectangleAffine
            {
                GraphicDOFEnable = CogRectangleAffineDOFConstants.All,
                Interactive = true,
                Color = CogColorConstants.Orange
            };
            SetVariableToRegion();
        }

        /// <summary>세팅 창 콤보박스용 캘리퍼 극성 열거형</summary>
        public Type PolarityType => CogEnum.GetEnumType(CogToolCaliperY.RunParams, "Edge0Polarity");

        /// <summary>Y 극성: 저장값이 -1이면 LightToDark</summary>
        public int YPolarityValue
        {
            get { return mi_YPolarity >= 0 ? mi_YPolarity : CogEnum.ValueOf(CogToolCaliperY.RunParams, "Edge0Polarity", "LightToDark", 2); }
            set { mi_YPolarity = value; }
        }

        /// <summary>X 캘리퍼 영역 (하늘색, 띠를 가로지름)</summary>
        public CogRectangleAffine RegionX => CogRegionX;

        /// <summary>Y 캘리퍼 영역 (주황, 몸체 윗면 경계). 가로 위치는 마지막으로 찾은 띠 중심을 따라간다.</summary>
        public CogRectangleAffine RegionY => CogRegionY;

        public void SetVariableToRegion()
        {
            CogRegionX.SetCenterLengthsRotationSkew(md_XCenterX, md_XCenterY,
                Math.Max(10, md_XSearchLength), Math.Max(5, md_XProjectionLength), 0, 0);
            double yCenterX = mb_FindResult ? md_StripCenterX : md_XCenterX;
            // 화면 편집용 Y 영역은 세로로 긴 사각형으로 보여 준다 (실행 시에는 90° 회전한 캘리퍼 영역을 따로 만든다).
            CogRegionY.SetCenterLengthsRotationSkew(yCenterX, md_YCenterY,
                Math.Max(5, md_YProjectionLength), Math.Max(10, md_YSearchLength), 0, 0);
        }

        public void SetRegionToVariable()
        {
            md_XCenterX = CogRegionX.CenterX;
            md_XCenterY = CogRegionX.CenterY;
            md_XSearchLength = CogRegionX.SideXLength;
            md_XProjectionLength = CogRegionX.SideYLength;
            md_YCenterY = CogRegionY.CenterY;
            md_YProjectionLength = CogRegionY.SideXLength;
            md_YSearchLength = CogRegionY.SideYLength;
        }

        /// <summary>원점 전처리 영상 (무늬 강조): 엣지 강조(Sobel 또는 모폴로지 그라디언트) → 닫기 NxM → Median</summary>
        public CogImage8Grey MakeTexture(CogImage8Grey source)
        {
            if (mi_EdgeMethod == EDGE_SOBEL)
            {
                try
                {
                    ICogImage sobel = RunSobel(source);
                    if (!(sobel is CogImage8Grey))
                    {
                        throw new InvalidOperationException("Sobel 결과가 8비트 영상이 아님 (" + sobel.GetType().Name + ")");
                    }

                    CogImage8Grey texture = CloseAndMedian(sobel);
                    ms_EdgeMethodUsed = "Sobel";
                    return texture;
                }
                catch (Exception ex)
                {
                    // Sobel을 못 쓰면 모폴로지 그라디언트로 대신한다 (설정 창 결과 줄에 이유 표시)
                    ms_EdgeMethodUsed = "모폴로지 (Sobel 실패: " + ex.Message + ")";
                    return CloseAndMedian(RunMorphologyGradient(source));
                }
            }

            ms_EdgeMethodUsed = "모폴로지";
            return CloseAndMedian(RunMorphologyGradient(source));
        }

        //2026-11-23 추가: Sobel 엣지 크기 영상. CogSobelEdgeTool의 결과 영상 이름이 버전마다 달라 리플렉션으로 찾는다.
        private object CogToolSobel;

        private ICogImage RunSobel(CogImage8Grey source)
        {
            if (CogToolSobel == null)
            {
                Type type = typeof(CogIPOneImageTool).Assembly.GetType("Cognex.VisionPro.ImageProcessing.CogSobelEdgeTool");
                if (type == null)
                {
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        foreach (Type t in SafeTypes(assembly))
                        {
                            if (t.Name == "CogSobelEdgeTool") { type = t; break; }
                        }

                        if (type != null) break;
                    }
                }

                if (type == null)
                {
                    throw new InvalidOperationException("CogSobelEdgeTool 없음");
                }

                CogToolSobel = Activator.CreateInstance(type);
            }

            var tool = (ICogTool)CogToolSobel;
            tool.GetType().GetProperty("InputImage").SetValue(tool, source);
            tool.Run();
            if (tool.RunStatus.Result != CogToolResultConstants.Accept)
            {
                throw new InvalidOperationException(tool.RunStatus.Message);
            }

            // 결과 영상 찾기: 이름에 Magnitude가 들어간 영상 → 그 밖의 출력 영상
            ICogImage image = FindImage(tool, "Magnitude") ?? FindImage(CogEnum.GetObject(tool, "Result"), "Magnitude") ??
                              FindImage(tool, "Output") ?? FindImage(CogEnum.GetObject(tool, "Result"), null);
            if (image == null)
            {
                throw new InvalidOperationException("Sobel 결과 영상을 찾지 못함");
            }

            return image;
        }

        private static IEnumerable<Type> SafeTypes(System.Reflection.Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch
            {
                return new Type[0];
            }
        }

        private static ICogImage FindImage(object target, string nameContains)
        {
            if (target == null)
            {
                return null;
            }

            foreach (var property in target.GetType().GetProperties())
            {
                if (property.GetIndexParameters().Length == 0 && typeof(ICogImage).IsAssignableFrom(property.PropertyType) &&
                    property.Name != "InputImage" && (nameContains == null || property.Name.Contains(nameContains)))
                {
                    if (property.GetValue(target) is ICogImage image) return image;
                }
            }

            foreach (var method in target.GetType().GetMethods())
            {
                if (method.GetParameters().Length == 0 && typeof(ICogImage).IsAssignableFrom(method.ReturnType) &&
                    (nameContains == null || method.Name.Contains(nameContains)))
                {
                    if (method.Invoke(target, null) is ICogImage image) return image;
                }
            }

            return null;
        }

        private ICogImage RunMorphologyGradient(CogImage8Grey source)
        {
            int dilate = CogEnum.ValueOf(CogDilate, "Operation", "Dilate", -1);
            int erode = CogEnum.ValueOf(CogErode, "Operation", "Erode", -1);
            int close = CogEnum.ValueOf(CogClose, "Operation", "Close", -1);
            if (dilate < 0 || erode < 0 || close < 0)
            {
                throw new InvalidOperationException("그레이 모폴로지 Dilate/Erode/Close 연산을 찾지 못했습니다.");
            }

            int g = Math.Max(1, mi_GradientSize);
            CogDilate.KernelWidth = g; CogDilate.KernelHeight = g; CogEnum.Set(CogDilate, "Operation", dilate);
            CogErode.KernelWidth = g; CogErode.KernelHeight = g; CogEnum.Set(CogErode, "Operation", erode);

            CogToolDilate.Operators.Clear();
            CogToolDilate.Operators.Add(CogDilate);
            CogToolDilate.InputImage = source;
            CogToolDilate.Run();
            UvToolRun.Check(CogToolDilate, "원점 전처리(팽창)");

            CogToolErode.Operators.Clear();
            CogToolErode.Operators.Add(CogErode);
            CogToolErode.InputImage = source;
            CogToolErode.Run();
            UvToolRun.Check(CogToolErode, "원점 전처리(침식)");

            // 팽창 − 침식 = 국소 밝기 범위 (무늬가 있으면 크다)
            object runParams = CogEnum.GetObject(CogToolGradient, "RunParams");
            CogEnum.Set(runParams, "OverflowMode", CogEnum.ValueOf(runParams, "OverflowMode", "Bounded", CogEnum.Get(runParams, "OverflowMode")));
            CogToolGradient.InputImageA = CogToolDilate.OutputImage;
            CogToolGradient.InputImageB = CogToolErode.OutputImage;
            CogToolGradient.Run();
            UvToolRun.Check(CogToolGradient, "원점 전처리(빼기)");
            return CogToolGradient.OutputImage;
        }

        private CogImage8Grey CloseAndMedian(ICogImage edge)
        {
            int close = CogEnum.ValueOf(CogClose, "Operation", "Close", -1);

            int c = Math.Max(1, mi_CloseSize);
            CogClose.KernelWidth = c; CogClose.KernelHeight = c; CogEnum.Set(CogClose, "Operation", close);
            CogToolClose.Operators.Clear();
            CogToolClose.Operators.Add(CogClose);
            if (mi_MedianUse == 1)
            {
                CogToolClose.Operators.Add(CogMedian);
            }

            CogToolClose.InputImage = edge;
            CogToolClose.Run();
            UvToolRun.Check(CogToolClose, "원점 전처리(닫기)");
            return CogToolClose.OutputImage as CogImage8Grey;
        }

        /// <summary>원점을 찾는다. 성공하면 true. 실패 이유는 ms_FailReason.</summary>
        public bool Excute(UvPreprocessImages images)
        {
            bool ok = ExcuteCore(images.Get(mi_SourceImage), images);
            WriteDebugLog(ok);
            return ok;
        }

        //2026-11-23 추가(임시 진단): 실행 결과를 실행 폴더의 OriginCaliper_debug.csv에 한 줄씩 남긴다. 기준값 정한 뒤 삭제 예정.
        private void WriteDebugLog(bool ok)
        {
            try
            {
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "OriginCaliper_debug.csv");
                if (!System.IO.File.Exists(path))
                {
                    System.IO.File.AppendAllText(path, "time,ok,leftX,rightX,width,contrastL,contrastR,edgeY,contrastY,reason\r\n");
                }

                System.IO.File.AppendAllText(path, string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{0:HH:mm:ss.fff},{1},{2:F1},{3:F1},{4:F1},{5:F2},{6:F2},{7:F1},{8:F2},\"{9}\"\r\n",
                    DateTime.Now, ok ? 1 : 0, md_EdgeLeftX, md_EdgeRightX, md_Width, md_ContrastLeft, md_ContrastRight,
                    md_BodyEdgeY, md_ContrastY, (ms_FailReason ?? string.Empty).Replace("\"", "'")));
            }
            catch
            {
            }
        }

        //2026-11-24 변경: 원점 확인 흐름 (두 띠 동시 검출 방식으로 변경)
        //  ① 1차: 넓은 영역(왼쪽 띠 영역 + 띠 간격)에서 [왼쪽 띠 + 띠 간격만큼 오른쪽의 오른쪽 띠] 짝을 찾는다
        //  ② 2차: 짝이 없으면 왼쪽 띠 하나만 찾는다 (왼쪽 띠는 폭과 무늬 밝기로 혼자서도 구별됨.
        //         오른쪽 띠는 비슷한 옅은 띠가 다른 곳에도 있어 혼자서는 원점으로 쓰지 않는다)
        //  → 찾으면 기준 원점과 비교 (≤T1 OK, T1~T2 OK(경고), >T2 정렬 불량)
        //  ③ 둘 다 실패하면 원점 실패 (띠 무늬가 보이면 영상 불량, 안 보이면 정렬 불량)
        //     → 패턴 대체를 켜 두면 ClsUvInspection에서 패턴으로 원점을 찾는다 (3차)
        private bool ExcuteCore(CogImage8Grey source, UvPreprocessImages images)
        {
            md_EdgeLeftX = md_EdgeRightX = md_Width = md_ContrastLeft = md_ContrastRight = md_BodyEdgeY = md_ContrastY = 0;
            md_RightStripX = md_RightEdgeLeftX = md_RightEdgeRightX = double.NaN;
            md_StripLevel = 0;
            md_LeftTexture = 0;
            mb_PairFound = false;
            mb_FindResult = false;
            mb_Warning = false;
            mi_FailKind = FAIL_NONE;
            ms_Path = string.Empty;
            ms_FailReason = null;
            mo_TextureImage = null;
            if (source == null)
            {
                ms_FailReason = "원점 입력 영상 없음";
                mi_FailKind = FAIL_IMAGE;
                return false;
            }

            //2026-11-25 변경: 원점 전처리(Sobel/모폴로지)는 X나 Y가 실제로 쓸 때만 만든다 (하단부 원본 Green이면 생략해 시간 절약)
            mo_XImage = null;
            if (mi_XSourceImage == X_SOURCE_TEXTURE || mi_YSourceImage == Y_SOURCE_TEXTURE)
            {
                mo_TextureImage = MakeTexture(source);
            }
            else
            {
                ms_EdgeMethodUsed = "전처리 생략";
            }

            //2026-11-25 추가: X 캘리퍼 영상 선택 (기본: 원점 전처리)
            CogImage8Grey xImage = mi_XSourceImage == X_SOURCE_TEXTURE ? mo_TextureImage : images.Get(mi_XSourceImage);
            mo_XImage = xImage;
            if (xImage == null)
            {
                ms_FailReason = "X 캘리퍼 입력 영상 없음";
                mi_FailKind = FAIL_IMAGE;
                return false;
            }

            bool groove = IsGroove;

            // 탐색 영역: 왼쪽 띠 영역(X 캘리퍼 영역) + 오른쪽으로 띠 간격만큼 넓힘
            bool pairUse = mi_PairUse == 1;
            double leftX0 = md_XCenterX - md_XSearchLength / 2;
            double leftX1 = md_XCenterX + md_XSearchLength / 2;
            double wideX1 = leftX1 + (pairUse ? md_RightOffset : 0);
            var wide = new CogRectangleAffine();
            wide.SetCenterLengthsRotationSkew((leftX0 + wideX1) / 2, md_XCenterY, Math.Max(10, wideX1 - leftX0), Math.Max(5, md_XProjectionLength), 0, 0);

            double edgeContrast = pairUse ? Math.Min(md_XContrast, md_RightContrast) : md_XContrast;
            var risings = RunEdges(CogToolCaliperX, xImage, wide, "DarkToLight", edgeContrast, mi_XFilterHalfSize, MAX_EDGES);
            var fallings = RunEdges(CogToolCaliperX, xImage, wide, "LightToDark", edgeContrast, mi_XFilterHalfSize, MAX_EDGES);
            int profileX0;
            double[] columns = ColumnMeans(xImage, wide, out profileX0);

            //2026-11-25 추가: 띠 극성에 따라 띠 왼쪽/오른쪽 경계의 밝기 방향을 바꾼다
            //  무늬 띠: 왼쪽 = 상승(어두움→밝음), 오른쪽 = 하강 / 매끈한 홈: 왼쪽 = 하강(밝음→어두움), 오른쪽 = 상승
            List<Edge> leftEdges = groove ? fallings : risings;
            List<Edge> rightEdges = groove ? risings : fallings;

            // 왼쪽 띠 후보: 폭 + 경계 대비 + 무늬 밝기 + 왼쪽 띠 영역 안
            int widthOnly = 0;
            double widthOnlyMaxTexture = 0;
            var lefts = new List<StripResult>();
            foreach (StripResult s in FindStrips(leftEdges, rightEdges, md_ExpectedWidth, md_WidthTolerance, md_XContrast))
            {
                if (s.CenterX < leftX0 || s.CenterX > leftX1)
                {
                    continue;
                }

                s.Texture = StripMean(columns, profileX0, s);
                //2026-11-25 변경: 무늬 밝기 확인은 무늬 띠(상단부)에서만. 매끈한 홈은 안쪽이 원래 어둡다
                if (!groove && s.Texture < md_LeftTextureLevel)
                {
                    widthOnly++;
                    widthOnlyMaxTexture = Math.Max(widthOnlyMaxTexture, s.Texture);
                    continue;
                }

                lefts.Add(s);
            }

            StripResult chosen = null;
            StripResult chosenRight = null;
            if (pairUse && lefts.Count > 0)
            {
                // ① 1차: 두 띠 짝
                double bestScore = double.MinValue;
                foreach (StripResult r in FindStrips(leftEdges, rightEdges, md_RightWidth, md_WidthTolerance, md_RightContrast))
                {
                    foreach (StripResult l in lefts)
                    {
                        if (Math.Abs(r.CenterX - l.CenterX - md_RightOffset) > md_RightTolerance)
                        {
                            continue;
                        }

                        double score = l.Score + r.Score;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            chosen = l;
                            chosenRight = r;
                        }
                    }
                }
            }

            if (chosenRight != null)
            {
                mb_PairFound = true;
                md_RightStripX = chosenRight.CenterX;
                md_RightEdgeLeftX = chosenRight.Left.X;
                md_RightEdgeRightX = chosenRight.Right.X;
                ms_Path = $"두 띠 (간격 {chosenRight.CenterX - chosen.CenterX:F0})";
            }
            else if (lefts.Count > 0)
            {
                // ② 2차: 왼쪽 띠 하나만 (경계 대비가 가장 큰 것. 기준에 가까운 것을 고르면 띠 안쪽 약한 경계를 잡아 ±13px 틀어짐 - sample 시험)
                chosen = lefts[0];
                foreach (StripResult l in lefts)
                {
                    if (l.Score > chosen.Score)
                    {
                        chosen = l;
                    }
                }

                ms_Path = pairUse ? "왼쪽 띠만 (오른쪽 띠 미확인)" : "왼쪽 띠";
                mb_Warning = pairUse;
            }
            else if (groove)
            {
                //2026-11-25 추가: 매끈한 홈(하단부)은 무늬 밝기로 영상 불량/정렬 불량을 나눌 수 없어 경계 개수와 함께 표시한다
                ms_FailReason = $"홈 경계를 못 찾음 (하강 {fallings.Count}, 상승 {risings.Count}, Contrast {md_XContrast}, 폭 {md_ExpectedWidth:F0}±{md_WidthTolerance:F0}) - 영상 흐림 또는 제품 정렬 불량";
                mi_FailKind = FAIL_IMAGE;
                return false;
            }
            else
            {
                // ③ 원점 실패: 띠 무늬 자체가 보이는지로 영상 불량 / 정렬 불량을 나눈다
                md_StripLevel = ProfileMax(columns, profileX0, leftX0, leftX1);
                string widthNote = widthOnly > 0
                    ? $", 폭은 맞지만 무늬가 옅은 띠 {widthOnly}개(무늬 밝기 최대 {widthOnlyMaxTexture:F0} < {md_LeftTextureLevel:F0})"
                    : string.Empty;
                if (md_StripLevel >= md_StripPresentLevel)
                {
                    ms_FailReason = $"영상 불량: 무늬는 보이나(밝기 {md_StripLevel:F0}) 왼쪽 띠 경계를 못 찾음" + widthNote;
                    mi_FailKind = FAIL_IMAGE;
                }
                else
                {
                    ms_FailReason = $"제품 정렬 불량: 왼쪽 띠 영역에 띠 없음 (밝기 {md_StripLevel:F0} < {md_StripPresentLevel:F0})" + widthNote;
                    mi_FailKind = FAIL_ALIGN;
                }

                return false;
            }

            SetEdges(chosen);
            md_LeftTexture = chosen.Texture;

            // 기준 원점과 비교 (X)
            if (mb_RefSaved)
            {
                double dx = chosen.CenterX - md_RefX;
                if (Math.Abs(dx) > md_T2X)
                {
                    ms_FailReason = $"제품 정렬 불량: 기준에서 X {dx:+0;-0} px 틀어짐 (허용 ±{md_T2X:F0}, {ms_Path})";
                    mi_FailKind = FAIL_ALIGN;
                    return false;
                }

                if (Math.Abs(dx) > md_T1X)
                {
                    mb_Warning = true;
                    ms_Path += $", X {dx:+0;-0}px";
                }
            }
            else
            {
                ms_Path += ", 기준 원점 미저장";
            }

            // ---- Y: 띠 중심선 위의 상하 경계 ----
            var regionY = new CogRectangleAffine();
            regionY.SetCenterLengthsRotationSkew(md_StripCenterX, md_YCenterY,
                Math.Max(10, md_YSearchLength), Math.Max(5, md_YProjectionLength), Math.PI / 2, 0);   // 캘리퍼 탐색 방향 = +Y(아래)
            string polarity = mi_YPolarity < 0 ? "LightToDark" : null;
            CogImage8Grey yImage = mi_YSourceImage == Y_SOURCE_TEXTURE ? mo_TextureImage : images.Get(mi_YSourceImage);
            var edgesY = RunEdges(CogToolCaliperY, yImage, regionY, polarity, md_YContrast, mi_YFilterHalfSize, 1, mi_YPolarity);
            if (edgesY.Count == 0)
            {
                ms_FailReason = $"몸체 경계 없음 (Y 영역 {md_YCenterY:F0}±{md_YSearchLength / 2:F0}, Contrast {md_YContrast})";
                mi_FailKind = FAIL_IMAGE;
                return false;
            }

            md_BodyEdgeY = edgesY[0].Y;
            md_ContrastY = edgesY[0].Contrast;
            if (mb_RefSaved)
            {
                double dy = md_BodyEdgeY - md_RefY;
                if (Math.Abs(dy) > md_T2Y)
                {
                    ms_FailReason = $"제품 정렬 불량: 기준에서 Y {dy:+0;-0} px 틀어짐 (허용 ±{md_T2Y:F0})";
                    mi_FailKind = FAIL_ALIGN;
                    return false;
                }

                //2026-11-24 변경: X 경고가 있어도 Y 틀어짐을 같이 표시
                if (Math.Abs(dy) > md_T1Y)
                {
                    mb_Warning = true;
                    ms_Path += $", Y {dy:+0;-0}px";
                }
            }

            md_ResultX = md_StripCenterX + md_OffsetX;
            md_ResultY = md_BodyEdgeY + md_OffsetY;
            mb_FindResult = true;
            return true;
        }

        private const int MAX_EDGES = 80;   //2026-11-24 추가: 넓은 영역 + 낮은 대비라 경계 후보를 넉넉히 받는다

        private void SetEdges(StripResult s)
        {
            md_EdgeLeftX = s.Left.X;
            md_EdgeRightX = s.Right.X;
            md_ContrastLeft = s.Left.Contrast;
            md_ContrastRight = s.Right.Contrast;
            md_Width = s.Right.X - s.Left.X;
            md_StripCenterX = s.CenterX;
        }

        private sealed class StripResult
        {
            public Edge Left;
            public Edge Right;
            public double Score;
            public double Texture;   //2026-11-24 추가: 띠 안쪽 무늬 밝기 (원점 전처리 영상 평균)
            public double CenterX => (Left.X + Right.X) / 2;
        }

        //2026-11-24 변경: 영역 안의 [상승 에지 → 하강 에지] 쌍 중 폭과 대비가 맞는 띠를 모두 돌려준다 (짝 찾기용)
        private static List<StripResult> FindStrips(List<Edge> risings, List<Edge> fallings, double expectedWidth, double tolerance, double minContrast)
        {
            var list = new List<StripResult>();
            foreach (Edge l in risings)
            {
                if (l.Contrast < minContrast)
                {
                    continue;
                }

                foreach (Edge r in fallings)
                {
                    double width = r.X - l.X;
                    if (r.Contrast < minContrast || width <= 0 || Math.Abs(width - expectedWidth) > tolerance)
                    {
                        continue;
                    }

                    list.Add(new StripResult
                    {
                        Left = l,
                        Right = r,
                        Score = Math.Min(l.Contrast, r.Contrast) * (1 - 0.5 * Math.Abs(width - expectedWidth) / Math.Max(1, tolerance))
                    });
                }
            }

            return list;
        }

        //2026-11-24 추가: 띠 안쪽(양쪽 경계에서 10px 안) 평균 무늬 밝기
        private static double StripMean(double[] columns, int x0, StripResult s)
        {
            if (columns == null || columns.Length == 0)
            {
                return 0;
            }

            int a = Math.Max(0, (int)Math.Ceiling(s.Left.X) + 10 - x0);
            int b = Math.Min(columns.Length - 1, (int)Math.Floor(s.Right.X) - 10 - x0);
            if (b < a)
            {
                return 0;
            }

            double sum = 0;
            for (int i = a; i <= b; i++) sum += columns[i];
            return sum / (b - a + 1);
        }

        /// <summary>2026-11-24 변경: 가로 밝기 곡선(세로 평균)에서 [x0, x1] 구간의 15px 평균 최대값 (띠 무늬가 보이는지 판단용)</summary>
        private static double ProfileMax(double[] columns, int profileX0, double x0, double x1)
        {
            if (columns == null)
            {
                return 0;
            }

            int a = Math.Max(0, (int)x0 - profileX0);
            int b = Math.Min(columns.Length, (int)x1 - profileX0);
            double max = 0;
            for (int x = a; x + 15 <= b; x += 3)
            {
                double v = 0;
                for (int k = 0; k < 15; k++) v += columns[x + k];
                max = Math.Max(max, v / 15.0);
            }

            return max;
        }

        /// <summary>2026-11-24 추가: 영역을 세로로 평균한 가로 밝기 곡선 (x0 = 곡선 첫 칸의 영상 X)</summary>
        private static double[] ColumnMeans(CogImage8Grey image, CogRectangleAffine region, out int x0)
        {
            x0 = 0;
            try
            {
                x0 = Math.Max(0, (int)(region.CenterX - region.SideXLength / 2));
                int y0 = Math.Max(0, (int)(region.CenterY - region.SideYLength / 2));
                int w = Math.Min(image.Width - x0, (int)region.SideXLength);
                int h = Math.Min(image.Height - y0, (int)region.SideYLength);
                if (w <= 0 || h <= 0)
                {
                    return null;
                }

                //2026-11-24 수정: ICogImage8PixelMemory는 IDisposable이 아니라 using 대신 finally에서 Dispose
                ICogImage8PixelMemory memory = image.Get8GreyPixelMemory(CogImageDataModeConstants.Read, x0, y0, w, h);
                try
                {
                    var row = new byte[w];
                    var sum = new double[w];
                    for (int y = 0; y < h; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(memory.Scan0 + y * memory.Stride, row, 0, w);
                        for (int x = 0; x < w; x++) sum[x] += row[x];
                    }

                    for (int x = 0; x < w; x++) sum[x] /= h;
                    return sum;
                }
                finally
                {
                    memory.Dispose();
                }
            }
            catch
            {
                return null;
            }
        }

        private CogRectangleAffine RegionForX()
        {
            var region = new CogRectangleAffine();
            region.SetCenterLengthsRotationSkew(md_XCenterX, md_XCenterY,
                Math.Max(10, md_XSearchLength), Math.Max(5, md_XProjectionLength), 0, 0);   // 캘리퍼 탐색 방향 = +X(오른쪽)
            return region;
        }

        /// <summary>마지막 캘리퍼 실행 상태 (진단용)</summary>
        public static string ms_LastCaliperStatus;

        private sealed class Edge
        {
            public double X;
            public double Y;
            public double Contrast;
        }

        /// <summary>단일 에지 모드로 캘리퍼를 실행해 에지 목록(점수 순)을 돌려준다.</summary>
        private static List<Edge> RunEdges(CogCaliperTool tool, CogImage8Grey image, CogRectangleAffine region,
            string polarityName, double contrast, int filterHalfSize, int maxResults, int polarityValue = -1)
        {
            CogCaliper rp = tool.RunParams;
            CogEnum.Set(rp, "EdgeMode", CogEnum.ValueOf(rp, "EdgeMode", "SingleEdge", CogEnum.Get(rp, "EdgeMode")));
            int polarity = polarityName != null
                ? CogEnum.ValueOf(rp, "Edge0Polarity", polarityName, CogEnum.Get(rp, "Edge0Polarity"))
                : polarityValue;
            CogEnum.Set(rp, "Edge0Polarity", polarity);
            rp.ContrastThreshold = contrast;
            rp.FilterHalfSizeInPixels = Math.Max(1, filterHalfSize);
            rp.MaxResults = Math.Max(1, maxResults);

            tool.InputImage = image;
            tool.Region = region;
            tool.Run();

            var list = new List<Edge>();
            //2026-11-23 추가: 실패 원인을 화면에 보이도록 마지막 캘리퍼 상태를 남긴다
            ms_LastCaliperStatus = tool.RunStatus.Result + (string.IsNullOrEmpty(tool.RunStatus.Message) ? string.Empty : " " + tool.RunStatus.Message) +
                $", 결과 {(tool.Results == null ? 0 : tool.Results.Count)}개";
            if (tool.RunStatus.Result != CogToolResultConstants.Accept || tool.Results == null)
            {
                return list;
            }

            for (int i = 0; i < tool.Results.Count; i++)
            {
                CogCaliperResult r = tool.Results[i];
                list.Add(new Edge
                {
                    X = r.PositionX,
                    Y = r.PositionY,
                    Contrast = ReadContrast(r)
                });
            }

            return list;
        }

        private static double ReadContrast(CogCaliperResult result)
        {
            try
            {
                object edge = CogEnum.GetObject(result, "Edge0");
                object value = CogEnum.GetObject(edge, "Contrast");
                return value != null ? Math.Abs(Convert.ToDouble(value)) : result.Score;
            }
            catch
            {
                return result.Score;
            }
        }

        /// <summary>결과 그래픽: 띠 경계(초록), 몸체 경계 점(분홍), 원점(노랑 십자). 픽셀 좌표("#")로 그려 픽스처 영상 위에서도 제자리에 보인다.</summary>
        public List<ICogGraphic> GetResultGraphics()
        {
            var list = new List<ICogGraphic>();
            if (md_Width > 0)
            {
                foreach (double x in new[] { md_EdgeLeftX, md_EdgeRightX })
                {
                    var line = new CogLineSegment { Color = CogColorConstants.Green, LineWidthInScreenPixels = 2, SelectedSpaceName = "#" };
                    line.SetStartEnd(x, md_XCenterY - md_XProjectionLength / 2 - 150, x, md_XCenterY + md_XProjectionLength / 2);
                    list.Add(line);
                }
            }

            //2026-11-24 추가: 기준 원점(주황 +), 오른쪽 띠 경계(분홍 세로선)
            if (mb_RefSaved)
            {
                list.Add(new CogPointMarker { X = md_RefX + md_OffsetX, Y = md_RefY + md_OffsetY, SizeInScreenPixels = 30, Color = CogColorConstants.Orange, SelectedSpaceName = "#" });
            }

            //2026-11-24 변경: 1차에서 버린 띠(빨강 선)는 두 띠 동시 검출로 바뀌며 없어짐

            //2026-11-24 변경: 오른쪽 띠는 중심선이 아니라 찾은 양쪽 경계를 그린다 (왼쪽 띠와 같은 방식, 색만 분홍)
            if (!double.IsNaN(md_RightEdgeLeftX))
            {
                foreach (double x in new[] { md_RightEdgeLeftX, md_RightEdgeRightX })
                {
                    var right = new CogLineSegment { Color = CogColorConstants.Magenta, LineWidthInScreenPixels = 2, SelectedSpaceName = "#" };
                    right.SetStartEnd(x, md_XCenterY - md_XProjectionLength / 2 - 150, x, md_XCenterY + md_XProjectionLength / 2);
                    list.Add(right);
                }
            }

            if (mb_FindResult)
            {
                var edge = new CogLineSegment { Color = CogColorConstants.Magenta, LineWidthInScreenPixels = 2, SelectedSpaceName = "#" };
                edge.SetStartEnd(md_EdgeLeftX - 40, md_BodyEdgeY, md_EdgeRightX + 40, md_BodyEdgeY);
                list.Add(edge);
                list.Add(new CogPointMarker
                {
                    X = md_ResultX,
                    Y = md_ResultY,
                    SizeInScreenPixels = 40,
                    Color = CogColorConstants.Yellow,
                    SelectedSpaceName = "#"
                });
            }

            return list;
        }

        //2026-11-24 추가: 현재 캘리퍼 결과(보정 전)를 기준 원점으로 저장
        public void SaveReference()
        {
            if (md_Width <= 0 || md_BodyEdgeY <= 0)
            {
                throw new InvalidOperationException("캘리퍼 원점을 먼저 찾아야 합니다. " + ms_FailReason);
            }

            //2026-11-24 추가: 기준은 두 띠를 모두 찾은 정상 이미지로만 저장한다
            if (mi_PairUse == 1 && !mb_PairFound)
            {
                throw new InvalidOperationException("이 이미지에서는 오른쪽 띠를 찾지 못했습니다. 두 띠가 모두 보이는 정상 이미지에서 저장하세요.");
            }

            md_RefX = md_StripCenterX;
            md_RefY = md_BodyEdgeY;
            mb_RefSaved = true;
        }

        /// <summary>현재 결과에서 패턴 원점과 같은 점이 되도록 보정값을 정한다.</summary>
        public void MatchOffsetTo(double originX, double originY)
        {
            if (!mb_FindResult)
            {
                throw new InvalidOperationException("캘리퍼 원점을 먼저 찾아야 합니다. " + ms_FailReason);
            }

            md_OffsetX = originX - md_StripCenterX;
            md_OffsetY = originY - md_BodyEdgeY;
            mb_OffsetMatched = true;
            md_ResultX = originX;
            md_ResultY = originY;
        }
    }
}
