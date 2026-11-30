//2026-11-23 추가: uv.vpp Blob / C / L / R 단계 (+ CalcRadialScale 스크립트)
// [Blob 번호] 0: 원 영역(원 찾기 결과를 따라감), 1: C, 2: L, 3: R (픽스처 좌표계 사각 영역)
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace FAVIS
{
    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvBlob
    {
        private const int N = UvVisionHeader.MAX_BLOB_COUNT;
        private const string RegionSpace = "@\\" + ClsUvFixture.FixtureSpaceName;

        private CogBlobTool[] CogToolBlob = new CogBlobTool[N];
        private CogRectangleAffine[] CogRegionRect = new CogRectangleAffine[N];
        private CogCircularAnnulusSection CogRegionRing;

        //Parameter [Blob 번호]
        [JsonProperty] public int[] mi_Use = new int[N];
        [JsonProperty] public int[] mi_SegmentationMode = new int[N];   // CogBlobSegmentationParams.Mode (VPP: 2)
        [JsonProperty] public int[] mi_Polarity = new int[N];           // CogBlobSegmentationParams.Polarity
        [JsonProperty] public int[] mi_Threshold = new int[N];          // HardFixedThreshold
        [JsonProperty] public int[] mi_MinPixels = new int[N];          // ConnectivityMinPixels (VPP: MinBlobSize 150)

        // 사각 영역 (C, L, R, 픽스처 좌표계)
        [JsonProperty] public double[] md_CenterX = new double[N];
        [JsonProperty] public double[] md_CenterY = new double[N];
        [JsonProperty] public double[] md_SideX = new double[N];
        [JsonProperty] public double[] md_SideY = new double[N];
        [JsonProperty] public double[] md_Rotation = new double[N];
        [JsonProperty] public double[] md_Skew = new double[N];

        // 원 영역 (VPP SearchWidth, 원호 각도)
        [JsonProperty] public double md_RingWidth = 150;
        [JsonProperty] public double md_RingAngleStart;
        [JsonProperty] public double md_RingAngleSpan = Math.PI * 2;

        //Result
        public int[] mi_BlobCount = new int[N];
        public bool[] mb_Run = new bool[N];

        public Type SegmentationModeType => CogEnum.GetEnumType(CogToolBlob[0].RunParams.SegmentationParams, "Mode");
        public Type PolarityType => CogEnum.GetEnumType(CogToolBlob[0].RunParams.SegmentationParams, "Polarity");
        public CogCircularAnnulusSection RingRegion => CogRegionRing;
        public CogRectangleAffine GetRectRegion(int iBlobNum) => CogRegionRect[iBlobNum];

        public void Initialize()
        {
            for (int i = 0; i < N; i++)
            {
                CogToolBlob[i] = new CogBlobTool();
                mi_Use[i] = 1;
                mi_SegmentationMode[i] = CogEnum.Get(CogToolBlob[i].RunParams.SegmentationParams, "Mode");
                mi_Polarity[i] = CogEnum.Get(CogToolBlob[i].RunParams.SegmentationParams, "Polarity");
                mi_Threshold[i] = 30;
                mi_MinPixels[i] = 150;

                CogRegionRect[i] = new CogRectangleAffine
                {
                    GraphicDOFEnable = CogRectangleAffineDOFConstants.All,
                    Interactive = true,
                    SelectedSpaceName = RegionSpace,
                    Color = CogColorConstants.Green
                };
                md_CenterX[i] = (i - 2) * 1000;
                md_CenterY[i] = -600;
                md_SideX[i] = 300;
                md_SideY[i] = 400;
            }

            CogRegionRing = new CogCircularAnnulusSection
            {
                SelectedSpaceName = RegionSpace,
                Color = CogColorConstants.Green
            };
            SetVariableToRegion();
        }

        public void ValidateParameter()
        {
            for (int i = 0; i < N; i++)
            {
                if (mi_MinPixels[i] < 1) mi_MinPixels[i] = 1;
                if (md_SideX[i] < 1) md_SideX[i] = 100;
                if (md_SideY[i] < 1) md_SideY[i] = 100;
            }

            if (md_RingWidth < 1) md_RingWidth = 1;
            SetVariableToRegion();
        }

        public void SetVariableToRegion()
        {
            for (int i = 1; i < N; i++)
            {
                CogRegionRect[i].SetCenterLengthsRotationSkew(md_CenterX[i], md_CenterY[i], md_SideX[i], md_SideY[i], md_Rotation[i], md_Skew[i]);
            }

            CogRegionRing.AngleStart = md_RingAngleStart;
            CogRegionRing.AngleSpan = md_RingAngleSpan;
        }

        public void SetRegionToVariable()
        {
            for (int i = 1; i < N; i++)
            {
                md_CenterX[i] = CogRegionRect[i].CenterX;
                md_CenterY[i] = CogRegionRect[i].CenterY;
                md_SideX[i] = CogRegionRect[i].SideXLength;
                md_SideY[i] = CogRegionRect[i].SideYLength;
                md_Rotation[i] = CogRegionRect[i].Rotation;
                md_Skew[i] = CogRegionRect[i].Skew;
            }
        }

        /// <summary>
        /// 원 찾기 결과로 원 영역을 만든다.
        /// VPP 링크: FindCircle.CenterX/Y/Radius → Blob.Region, CalcRadialScale: (Radius − SearchWidth) / Radius
        /// </summary>
        public void SetRingFromCircle(ClsUvCircle circle)
        {
            CogRegionRing.CenterX = circle.md_ResultCenterX;
            CogRegionRing.CenterY = circle.md_ResultCenterY;
            CogRegionRing.Radius = circle.md_ResultRadius;
            CogRegionRing.RadialScale = circle.md_ResultRadius > 0
                ? (circle.md_ResultRadius - md_RingWidth) / circle.md_ResultRadius
                : 1.0;
            CogRegionRing.AngleStart = md_RingAngleStart;
            CogRegionRing.AngleSpan = md_RingAngleSpan;
        }

        /// <summary>Blob 하나를 실행하고 불량 외곽선을 defects에 더한다.</summary>
        /// <param name="image">픽스처를 붙인 전처리 영상 (VPP: MedianFilter && Morphology 출력)</param>
        public void Excute(CogImage8Grey image, int iBlobNum, List<ICogGraphic> defects)
        {
            mb_Run[iBlobNum] = false;
            mi_BlobCount[iBlobNum] = 0;
            if (mi_Use[iBlobNum] != 1)
            {
                return;
            }

            CogBlobTool tool = CogToolBlob[iBlobNum];
            CogBlobSegmentationParams segmentation = tool.RunParams.SegmentationParams;
            CogEnum.Set(segmentation, "Mode", mi_SegmentationMode[iBlobNum]);
            CogEnum.Set(segmentation, "Polarity", mi_Polarity[iBlobNum]);
            segmentation.HardFixedThreshold = Math.Max(0, Math.Min(255, mi_Threshold[iBlobNum]));
            tool.RunParams.ConnectivityMinPixels = Math.Max(1, mi_MinPixels[iBlobNum]);

            // 예시 프로그램과 같이 영역 객체를 그대로 툴에 넘긴다 (좌표계 @\FixtureC 유지)
            tool.Region = iBlobNum == UvVisionHeader.BLOB_RING
                ? (ICogRegion)CogRegionRing
                : CogRegionRect[iBlobNum];
            tool.InputImage = image;
            tool.Run();
            UvToolRun.Check(tool, "Blob " + UvVisionHeader.ms_BlobName[iBlobNum]);
            mb_Run[iBlobNum] = true;

            CogBlobResults results = tool.Results;
            if (results == null)
            {
                return;
            }

            CogBlobResultCollection blobs = results.GetBlobs();
            mi_BlobCount[iBlobNum] = blobs.Count;
            for (int i = 0; i < blobs.Count; i++)
            {
                CogPolygon polygon = blobs[i].GetBoundary();
                polygon.Color = CogColorConstants.Red;
                defects.Add(polygon);
            }
        }

        /// <summary>검사 영역 그래픽 (VPP 스크립트 AddRegionGraphic과 같이 실행 후 영역을 복사해 그린다)</summary>
        public ICogGraphic GetRegionGraphic(int iBlobNum)
        {
            ICogGraphic source = iBlobNum == UvVisionHeader.BLOB_RING
                ? (ICogGraphic)CogRegionRing
                : CogRegionRect[iBlobNum];
            var copy = source.CopyBase(CogCopyShapeConstants.BasicGraphics) as ICogGraphicInteractive;
            if (copy == null)
            {
                return null;
            }

            copy.Color = CogColorConstants.DarkGreen;
            copy.Interactive = false;
            return copy;
        }

        public CogBlobTool GetTool(int iBlobNum) => CogToolBlob[iBlobNum];
    }
}
