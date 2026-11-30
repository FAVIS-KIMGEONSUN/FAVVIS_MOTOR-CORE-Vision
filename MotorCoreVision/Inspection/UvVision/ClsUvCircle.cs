//2026-11-23 추가: uv.vpp FindCircle 단계 (픽스처 영상에서 원판 가장자리 원을 찾는다)
using Cognex.VisionPro;
using Cognex.VisionPro.Caliper;
using Newtonsoft.Json;
using System;

namespace FAVIS
{
    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvCircle
    {
        private CogFindCircleTool CogToolCircle;
        private CogCircularArc CogRegionArc;

        //Parameter (VPP 기본값)
        [JsonProperty] public int mi_NumCalipers = 50;
        [JsonProperty] public double md_SearchLength = 150;
        [JsonProperty] public double md_ProjectionLength = 10;
        [JsonProperty] public int mi_NumToIgnore = 10;
        [JsonProperty] public int mi_SearchDirection;        // CogFindCircle.CaliperSearchDirection (VPP: 0)
        [JsonProperty] public int mi_Edge0Polarity = 1;      // CogCaliper.Edge0Polarity (VPP: 1)
        [JsonProperty] public double md_ContrastThreshold = 10;
        [JsonProperty] public int mi_FilterHalfSize = 50;

        // 예상 원호 (픽스처 좌표계, VPP 기본값)
        [JsonProperty] public double md_ArcCenterX = -20.69;
        [JsonProperty] public double md_ArcCenterY = -4941.25;
        [JsonProperty] public double md_ArcRadius = 4938.17;
        [JsonProperty] public double md_ArcAngleStart = 1.3300582409001436;   // rad
        [JsonProperty] public double md_ArcAngleSpan = 0.4906085284104702;    // rad

        //Result
        public bool mb_FindResult;
        public double md_ResultCenterX;
        public double md_ResultCenterY;
        public double md_ResultRadius;

        public CogCircularArc ArcRegion => CogRegionArc;
        public Type SearchDirectionType => CogEnum.GetEnumType(CogToolCircle.RunParams, "CaliperSearchDirection");
        public Type PolarityType => CogEnum.GetEnumType(CogToolCircle.RunParams.CaliperRunParams, "Edge0Polarity");

        public void Initialize()
        {
            CogToolCircle = new CogFindCircleTool();
            CogRegionArc = new CogCircularArc
            {
                Interactive = true,
                GraphicDOFEnable = CogCircularArcDOFConstants.All,
                Color = CogColorConstants.Yellow   //2026-11-23 변경: 원 찾는 영역(예상 원호) = 노랑
            };
            SetVariableToRegion();
        }

        public void SetVariableToRegion()
        {
            CogRegionArc.SetCenterRadiusAngleStartAngleSpan(md_ArcCenterX, md_ArcCenterY, md_ArcRadius, md_ArcAngleStart, md_ArcAngleSpan);
        }

        public void SetRegionToVariable()
        {
            md_ArcCenterX = CogRegionArc.CenterX;
            md_ArcCenterY = CogRegionArc.CenterY;
            md_ArcRadius = CogRegionArc.Radius;
            md_ArcAngleStart = CogRegionArc.AngleStart;
            md_ArcAngleSpan = CogRegionArc.AngleSpan;
        }

        /// <param name="fixturedImage">픽스처를 붙인 영상 (VPP: FixtureC.OutputImage)</param>
        public void Excute(CogImage8Grey fixturedImage)
        {
            mb_FindResult = false;

            CogFindCircle runParams = CogToolCircle.RunParams;
            runParams.NumCalipers = Math.Max(3, mi_NumCalipers);
            runParams.CaliperSearchLength = md_SearchLength;
            runParams.CaliperProjectionLength = md_ProjectionLength;
            runParams.NumToIgnore = Math.Max(0, mi_NumToIgnore);
            CogEnum.Set(runParams, "CaliperSearchDirection", mi_SearchDirection);
            CogEnum.Set(runParams.CaliperRunParams, "Edge0Polarity", mi_Edge0Polarity);
            runParams.CaliperRunParams.ContrastThreshold = md_ContrastThreshold;
            runParams.CaliperRunParams.FilterHalfSizeInPixels = Math.Max(1, mi_FilterHalfSize);

            var arc = new CogCircularArc();
            arc.SetCenterRadiusAngleStartAngleSpan(CogRegionArc.CenterX, CogRegionArc.CenterY, CogRegionArc.Radius, CogRegionArc.AngleStart, CogRegionArc.AngleSpan);
            runParams.ExpectedCircularArc = arc;

            CogToolCircle.InputImage = fixturedImage;
            CogToolCircle.Run();
            UvToolRun.Check(CogToolCircle, "FindCircle");

            CogCircle circle = CogToolCircle.Results?.GetCircle();
            if (circle == null)
            {
                return;
            }

            md_ResultCenterX = circle.CenterX;
            md_ResultCenterY = circle.CenterY;
            md_ResultRadius = circle.Radius;
            mb_FindResult = true;
        }

        public ICogGraphic GetResultGraphic()
        {
            CogCircle circle = mb_FindResult ? CogToolCircle.Results?.GetCircle() : null;
            if (circle == null)
            {
                return null;
            }

            var graphic = new CogCircle();
            graphic.SetCenterRadius(circle.CenterX, circle.CenterY, circle.Radius);
            graphic.SelectedSpaceName = circle.SelectedSpaceName;
            graphic.Color = CogColorConstants.Green;   //2026-11-23 변경: 찾은 원 = 초록 (Blob 영역과 같은 색)
            return graphic;
        }
    }

    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvJudge
    {
        //Parameter
        [JsonProperty] public int mi_Use = 1;                 // 1: 프로그램 툴로 검사, 0: 기존 VPP로 검사
        [JsonProperty] public int mi_PatternFailNG = 1;      // 패턴 못 찾으면 NG
        [JsonProperty] public int mi_CircleFailNG = 1;       // 원 못 찾으면 NG (VPP: "FindCircle not found")
        [JsonProperty] public int mi_OriginFailNG = 1;       //2026-11-24 추가: 원점(하단 무늬 캘리퍼) 확인 실패 시 NG (정렬 불량 / 영상 불량)
        [JsonProperty] public int mi_AllowDefectCount;       // 허용 불량 개수 (VPP: 0개)
    }
}
