//2026-11-23 추가: 기존 uv.vpp의 설정값과 학습 패턴을 프로그램 툴 변수로 가져온다 (처음 세팅할 때 한 번 사용)
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.ImageProcessing;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.ToolBlock;
using System;
using System.Collections.Generic;

namespace FAVIS
{
    public static class UvVppImporter
    {
        public static void Import(int iDisplay, string vppPath, ICollection<string> log)
        {
            object loaded = CogSerializer.LoadObjectFromFile(vppPath);
            var block = loaded as CogToolBlock;
            if (block == null)
            {
                (loaded as IDisposable)?.Dispose();
                throw new InvalidOperationException("VPP 파일이 CogToolBlock이 아닙니다: " + vppPath);
            }

            using (block)
            {
                lock (UvVisionHeader.SyncRoot)
                {
                    ImportPreprocess(block, UvVisionHeader.moPreprocess[iDisplay], log);
                    ImportPattern(block, UvVisionHeader.moPattern[iDisplay], log);
                    ImportCircle(block, UvVisionHeader.moCircle[iDisplay], log);
                    ImportBlob(block, UvVisionHeader.moBlob[iDisplay], log);
                }
            }
        }

        //2026-11-23 추가: VPP 패턴(FixturePattern)의 원점(Pattern.Origin)만 읽는다. 다른 설정은 건드리지 않음.
        public static bool ReadPatternOrigin(string vppPath, out double originX, out double originY, ICollection<string> log)
        {
            originX = 0;
            originY = 0;
            object loaded = CogSerializer.LoadObjectFromFile(vppPath);
            var block = loaded as CogToolBlock;
            if (block == null)
            {
                (loaded as IDisposable)?.Dispose();
                throw new InvalidOperationException("VPP 파일이 CogToolBlock이 아닙니다: " + vppPath);
            }

            using (block)
            {
                var tool = Find<CogPMAlignTool>(block, "FixturePattern", log);
                if (tool?.Pattern == null)
                {
                    log?.Add("VPP 패턴이 없어 원점을 읽지 못했습니다.");
                    return false;
                }

                originX = tool.Pattern.Origin.TranslationX;
                originY = tool.Pattern.Origin.TranslationY;
                return true;
            }
        }

        private static T Find<T>(CogToolBlock block, string name, ICollection<string> log) where T : class, ICogTool
        {
            foreach (ICogTool tool in block.Tools)
            {
                if (string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase) && tool is T typed)
                {
                    return typed;
                }
            }

            log?.Add($"VPP에 '{name}' 툴이 없어 기본값을 유지합니다.");
            return null;
        }

        private static int ReadInput(CogToolBlock block, string name, int fallback)
        {
            try
            {
                object value = block.Inputs[name].Value;
                return value == null ? fallback : Convert.ToInt32(value);
            }
            catch
            {
                return fallback;
            }
        }

        private static void ImportPreprocess(CogToolBlock block, ClsUvPreprocess target, ICollection<string> log)
        {
            var subRed = Find<CogIPTwoImageSubtractTool>(block, "Blue - Red Image sub", log);
            if (subRed != null)
            {
                target.mi_SubtractOverflow = CogEnum.Get(CogEnum.GetObject(subRed, "RunParams"), "OverflowMode", target.mi_SubtractOverflow);
            }

            var minMax = Find<CogIPTwoImageMinMaxTool>(block, "SubImage MinMaxTool1", log);
            if (minMax != null)
            {
                target.mi_MinMaxOperation = CogEnum.Get(CogEnum.GetObject(minMax, "RunParams"), "Operation", target.mi_MinMaxOperation);
            }

            var filter = Find<CogIPOneImageTool>(block, "MedianFilter&& Morphology", log);
            if (filter != null)
            {
                target.mi_MedianUse = 0;
                target.mi_MorphologyUse = 0;
                for (int k = 0; k < filter.Operators.Count; k++)
                {
                    object op = filter.Operators[k];
                    if (op is CogIPOneImageMedian3x3)
                    {
                        target.mi_MedianUse = 1;
                    }
                    else if (op is CogIPOneImageGreyMorphologyNxM morphology)
                    {
                        target.mi_MorphologyUse = 1;
                        target.mi_MorphologyOperation = CogEnum.Get(morphology, "Operation", target.mi_MorphologyOperation);
                        target.mi_MorphologyW = morphology.KernelWidth;
                        target.mi_MorphologyH = morphology.KernelHeight;
                    }
                }
            }

            log?.Add($"전처리: Median={target.mi_MedianUse}, Morphology={target.mi_MorphologyUse} ({target.mi_MorphologyW}x{target.mi_MorphologyH})");
        }

        private static void ImportPattern(CogToolBlock block, ClsUvPattern target, ICollection<string> log)
        {
            var tool = Find<CogPMAlignTool>(block, "FixturePattern", log);
            if (tool == null)
            {
                return;
            }

            CogPMAlignRunParams runParams = tool.RunParams;
            target.md_AcceptThreshold = runParams.AcceptThreshold;
            target.md_ContrastThreshold = runParams.ContrastThreshold;
            target.mi_AngleZoneMode = CogEnum.Get(runParams.ZoneAngle, "Configuration");
            target.md_AngleLow = CogMisc.RadToDeg(runParams.ZoneAngle.Low);
            target.md_AngleHigh = CogMisc.RadToDeg(runParams.ZoneAngle.High);
            target.mi_ScaleZoneMode = CogEnum.Get(runParams.ZoneScale, "Configuration");
            target.md_ScaleLow = runParams.ZoneScale.Low;
            target.md_ScaleHigh = runParams.ZoneScale.High;

            if (tool.SearchRegion is CogRectangleAffine search)
            {
                target.md_SearchCenterX = search.CenterX;
                target.md_SearchCenterY = search.CenterY;
                target.md_SearchSideX = search.SideXLength;
                target.md_SearchSideY = search.SideYLength;
                target.md_SearchRotation = search.Rotation;
                target.md_SearchSkew = search.Skew;
            }

            if (tool.Pattern != null && tool.Pattern.TrainRegion is CogRectangleAffine train)
            {
                target.md_TrainCenterX = train.CenterX;
                target.md_TrainCenterY = train.CenterY;
                target.md_TrainSideX = train.SideXLength;
                target.md_TrainSideY = train.SideYLength;
                target.md_TrainRotation = train.Rotation;
                target.md_TrainSkew = train.Skew;
            }

            //2026-11-23 추가: VPP 패턴의 원점도 가져온다 (직접 지정 모드로 전환)
            if (tool.Pattern != null)
            {
                target.mb_OriginAtCenter = false;
                target.md_OriginX = tool.Pattern.Origin.TranslationX;
                target.md_OriginY = tool.Pattern.Origin.TranslationY;
                log?.Add(string.Format("패턴: VPP 원점 X {0:F2}, Y {1:F2}", target.md_OriginX, target.md_OriginY));
            }

            if (tool.Pattern != null && tool.Pattern.Trained)
            {
                target.SetPattern((CogPMAlignPattern)CogSerializer.DeepCopyObject(tool.Pattern));
                log?.Add("패턴: VPP의 학습 패턴을 가져왔습니다.");
            }
            else
            {
                log?.Add("패턴: VPP 패턴이 학습되어 있지 않습니다. 세팅 창에서 학습하세요.");
            }

            target.SetVariableToRegion();
        }

        private static void ImportCircle(CogToolBlock block, ClsUvCircle target, ICollection<string> log)
        {
            var tool = Find<CogFindCircleTool>(block, "FindCircle", log);
            if (tool == null)
            {
                return;
            }

            CogFindCircle runParams = tool.RunParams;
            target.mi_NumCalipers = runParams.NumCalipers;
            target.md_SearchLength = runParams.CaliperSearchLength;
            target.md_ProjectionLength = runParams.CaliperProjectionLength;
            target.mi_NumToIgnore = runParams.NumToIgnore;
            target.mi_SearchDirection = CogEnum.Get(runParams, "CaliperSearchDirection");
            target.mi_Edge0Polarity = CogEnum.Get(runParams.CaliperRunParams, "Edge0Polarity");
            target.md_ContrastThreshold = runParams.CaliperRunParams.ContrastThreshold;
            target.mi_FilterHalfSize = runParams.CaliperRunParams.FilterHalfSizeInPixels;

            CogCircularArc arc = runParams.ExpectedCircularArc;
            if (arc != null)
            {
                target.md_ArcCenterX = arc.CenterX;
                target.md_ArcCenterY = arc.CenterY;
                target.md_ArcRadius = arc.Radius;
                target.md_ArcAngleStart = arc.AngleStart;
                target.md_ArcAngleSpan = arc.AngleSpan;
            }

            target.SetVariableToRegion();
        }

        private static void ImportBlob(CogToolBlock block, ClsUvBlob target, ICollection<string> log)
        {
            int minBlobSize = ReadInput(block, "MinBlobSize", 150);
            target.md_RingWidth = ReadInput(block, "SearchWidth", (int)target.md_RingWidth);

            string[] names = { "Blob", "C", "L", "R" };
            for (int i = 0; i < UvVisionHeader.MAX_BLOB_COUNT; i++)
            {
                target.mi_MinPixels[i] = minBlobSize;
                var tool = Find<CogBlobTool>(block, names[i], log);
                if (tool == null)
                {
                    target.mi_Use[i] = 0;
                    continue;
                }

                target.mi_Use[i] = 1;
                CogBlobSegmentationParams segmentation = tool.RunParams.SegmentationParams;
                target.mi_SegmentationMode[i] = CogEnum.Get(segmentation, "Mode");
                target.mi_Polarity[i] = CogEnum.Get(segmentation, "Polarity");
                target.mi_Threshold[i] = segmentation.HardFixedThreshold;

                if (i == UvVisionHeader.BLOB_RING && tool.Region is CogCircularAnnulusSection ring)
                {
                    target.md_RingAngleStart = ring.AngleStart;
                    target.md_RingAngleSpan = ring.AngleSpan;
                }
                else if (tool.Region is CogRectangleAffine rect)
                {
                    target.md_CenterX[i] = rect.CenterX;
                    target.md_CenterY[i] = rect.CenterY;
                    target.md_SideX[i] = rect.SideXLength;
                    target.md_SideY[i] = rect.SideYLength;
                    target.md_Rotation[i] = rect.Rotation;
                    target.md_Skew[i] = rect.Skew;
                    if (!string.Equals(rect.SelectedSpaceName, "@\\FixtureC", StringComparison.OrdinalIgnoreCase))
                    {
                        log?.Add($"주의: VPP '{names[i]}' 영역 좌표계가 {rect.SelectedSpaceName}입니다. 프로그램에서는 픽스처(@\\FixtureC) 기준으로 씁니다.");
                    }
                }
            }

            target.ValidateParameter();
            log?.Add($"Blob: MinBlobSize={minBlobSize}, SearchWidth={target.md_RingWidth}");
        }
    }
}
