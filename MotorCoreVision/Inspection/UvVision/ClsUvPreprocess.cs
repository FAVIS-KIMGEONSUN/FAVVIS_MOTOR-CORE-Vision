//2026-11-23 추가: uv.vpp 전처리 단계 (RedChannel / GreenChannel / BlueChannel → Blue−Red, Blue−Green → MinMax → MedianFilter && Morphology)
using Cognex.VisionPro;
using Cognex.VisionPro.ImageProcessing;
using Newtonsoft.Json;
using System;

namespace FAVIS
{
    /// <summary>전처리에서 만든 영상 묶음</summary>
    public sealed class UvPreprocessImages
    {
        public CogImage24PlanarColor Color;
        public CogImage8Grey Red;
        public CogImage8Grey Green;
        public CogImage8Grey Blue;
        public CogImage8Grey BlueMinusRed;
        public CogImage8Grey BlueMinusGreen;
        public CogImage8Grey MinMax;
        /// <summary>Median·Morphology까지 끝난 영상 (Blob 입력)</summary>
        public CogImage8Grey Preprocessed;

        public CogImage8Grey Get(int imageIndex)
        {
            switch (imageIndex)
            {
                case ClsUvPreprocess.RED: return Red;
                case ClsUvPreprocess.GREEN: return Green;
                case ClsUvPreprocess.BLUE: return Blue;
                case ClsUvPreprocess.PREPROCESSED: return Preprocessed;
                default: return Red;
            }
        }
    }

    [JsonObject(MemberSerialization.OptIn)]
    public class ClsUvPreprocess
    {
        public const int RED = 0;
        public const int GREEN = 1;
        public const int BLUE = 2;
        public const int PREPROCESSED = 3;
        public static readonly string[] ms_ImageName = { "Red", "Green", "Blue", "전처리 결과" };

        private CogIPTwoImageSubtractTool CogToolSubRed;
        private CogIPTwoImageSubtractTool CogToolSubGreen;
        private CogIPTwoImageMinMaxTool CogToolMinMax;
        private CogIPOneImageTool CogToolFilter;
        private CogIPOneImageMedian3x3 CogMedian;
        private CogIPOneImageGreyMorphologyNxM CogMorphology;

        //Parameter (VPP 기본값)
        [JsonProperty] public int mi_PatternImage = RED;      // 패턴 입력 영상 (VPP: RedChannel)
        [JsonProperty] public int mi_FixtureImage = BLUE;     // 픽스처/원 찾기 입력 영상 (VPP: BlueChannel)
        [JsonProperty] public int mi_SubtractOverflow;        // CogIPTwoImageSubtract.OverflowMode (VPP: 0)
        [JsonProperty] public int mi_MinMaxOperation = 1;     // CogIPTwoImageMinMax.Operation (VPP: 1)
        [JsonProperty] public int mi_MedianUse = 1;           // Median 3x3 사용
        [JsonProperty] public int mi_MorphologyUse = 1;       // 그레이 모폴로지 NxM 사용
        [JsonProperty] public int mi_MorphologyOperation = 3; // CogIPOneImageGreyMorphologyNxM.Operation (VPP: 3)
        [JsonProperty] public int mi_MorphologyW = 3;
        [JsonProperty] public int mi_MorphologyH = 3;

        public void Initialize()
        {
            CogToolSubRed = new CogIPTwoImageSubtractTool();
            CogToolSubGreen = new CogIPTwoImageSubtractTool();
            CogToolMinMax = new CogIPTwoImageMinMaxTool();
            CogToolFilter = new CogIPOneImageTool();
            CogMedian = new CogIPOneImageMedian3x3();
            CogMorphology = new CogIPOneImageGreyMorphologyNxM();
        }

        /// <summary>세팅 창 콤보박스용 열거형 형식</summary>
        public Type SubtractOverflowType => CogEnum.GetEnumType(RunParams(CogToolSubRed), "OverflowMode");
        public Type MinMaxOperationType => CogEnum.GetEnumType(RunParams(CogToolMinMax), "Operation");
        public Type MorphologyOperationType => CogEnum.GetEnumType(CogMorphology, "Operation");

        private static object RunParams(ICogTool tool)
        {
            return CogEnum.GetObject(tool, "RunParams");
        }

        public UvPreprocessImages Excute(CogImage24PlanarColor colorImage)
        {
            if (colorImage == null)
            {
                throw new ArgumentNullException(nameof(colorImage), "전처리할 컬러 이미지가 없습니다.");
            }

            var images = new UvPreprocessImages
            {
                Color = colorImage,
                // VPP의 ImageConvert RunMode 6/7/8 = 각 채널 추출
                Red = colorImage.GetPlane(CogImagePlaneConstants.Red),
                Green = colorImage.GetPlane(CogImagePlaneConstants.Green),
                Blue = colorImage.GetPlane(CogImagePlaneConstants.Blue)
            };

            // Blue − Red
            CogEnum.Set(RunParams(CogToolSubRed), "OverflowMode", mi_SubtractOverflow);
            CogToolSubRed.InputImageA = images.Blue;
            CogToolSubRed.InputImageB = images.Red;
            CogToolSubRed.Run();
            UvToolRun.Check(CogToolSubRed, "Blue - Red");
            images.BlueMinusRed = CogToolSubRed.OutputImage as CogImage8Grey;

            // Blue − Green
            CogEnum.Set(RunParams(CogToolSubGreen), "OverflowMode", mi_SubtractOverflow);
            CogToolSubGreen.InputImageA = images.Blue;
            CogToolSubGreen.InputImageB = images.Green;
            CogToolSubGreen.Run();
            UvToolRun.Check(CogToolSubGreen, "Blue - Green");
            images.BlueMinusGreen = CogToolSubGreen.OutputImage as CogImage8Grey;

            // MinMax
            CogEnum.Set(RunParams(CogToolMinMax), "Operation", mi_MinMaxOperation);
            CogToolMinMax.InputImageA = images.BlueMinusRed;
            CogToolMinMax.InputImageB = images.BlueMinusGreen;
            CogToolMinMax.Run();
            UvToolRun.Check(CogToolMinMax, "MinMax");
            images.MinMax = CogToolMinMax.OutputImage as CogImage8Grey;

            // Median 3x3 → Grey Morphology NxM
            CogToolFilter.Operators.Clear();
            if (mi_MedianUse == 1)
            {
                CogToolFilter.Operators.Add(CogMedian);
            }

            if (mi_MorphologyUse == 1)
            {
                CogMorphology.KernelWidth = Math.Max(1, mi_MorphologyW);
                CogMorphology.KernelHeight = Math.Max(1, mi_MorphologyH);
                CogEnum.Set(CogMorphology, "Operation", mi_MorphologyOperation);
                CogToolFilter.Operators.Add(CogMorphology);
            }

            if (CogToolFilter.Operators.Count == 0)
            {
                images.Preprocessed = images.MinMax;
            }
            else
            {
                CogToolFilter.InputImage = images.MinMax;
                CogToolFilter.Run();
                UvToolRun.Check(CogToolFilter, "MedianFilter && Morphology");
                images.Preprocessed = CogToolFilter.OutputImage as CogImage8Grey;
            }

            return images;
        }
    }
}
