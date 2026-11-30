//2026-11-23 추가: uv.vpp 실행 순서와 판정(메인 스크립트 + Result 스크립트)을 코드로 옮긴 검사 실행부
using Cognex.VisionPro;
using Cognex.VisionPro.Implementation; // CogRecord
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;   //2026-11-24 추가: 패턴 대체 원점 메시지

namespace FAVIS
{
    public sealed class UvInspectionResult
    {
        public bool IsPassed;
        public string Message;
        public int DefectCount;
        public long ElapsedMs;
        /// <summary>세팅 창에서 툴 하나만 실행한 결과면 true (판정 아님)</summary>
        public bool IsStepRun;
        public ICogRecord Record;

        /// <summary>세팅 창 영상 전환용 (픽스처가 붙은 영상)</summary>
        public UvPreprocessImages Images;
        public ICogImage FixturedColor;
        public ICogImage FixturedPreprocessed;
        public List<ICogGraphic> Graphics = new List<ICogGraphic>();

        //2026-11-23 추가: 원점을 어느 툴로 잡았는지 ("캘리퍼" / "패턴(대체)" / "패턴" / 빈 문자열 = 못 찾음)
        public string OriginSource = string.Empty;
        /// <summary>원점 전처리 영상 (세팅 창 확인용)</summary>
        public CogImage8Grey OriginTexture;
    }

    //2026-11-23 추가: 세팅 창에서 툴 하나만 확인할 때 어디까지 실행할지 정한다.
    public enum UvRunStep
    {
        Preprocess = 0,   // 채널 / 빼기 / MinMax / Median·모폴로지
        Pattern = 1,      // 패턴만
        Fixture = 2,      // 패턴 → 픽스처 원점
        Circle = 3,       // 패턴 → 픽스처 → 원 찾기
        Blob = 4,         // 패턴 → 픽스처 → (원 찾기) → 지정한 Blob 하나
        All = 5,          // 전체 검사 + 판정
        Origin = 6        //2026-11-23 추가: 원점 전처리 → 하단 무늬 캘리퍼만
    }

    public static class ClsUvInspection
    {
        //2026-11-24 추가: 원점 확인 흐름 실패 메시지 (판정 조건의 '원점(패턴) 실패 시 NG' 대상)
        public const string ORIGIN_FAIL = "원점 실패";

        /// <summary>
        /// 디스플레이 하나를 검사한다. Cognex 툴이므로 STA 스레드에서 호출한다.
        /// 순서: 전처리 → 패턴 → 픽스처 → 원 찾기 → 원 영역 → Blob(원 영역, C, L, R) → 판정
        /// </summary>
        public static UvInspectionResult Excute(int iDisplay, ICogImage inputImage)
        {
            return Excute(iDisplay, inputImage, UvRunStep.All, -1);
        }

        /// <summary>
        /// 2026-11-23 추가: stopAt 단계까지만 실행하고 그 단계의 결과 그래픽만 돌려준다 (세팅 창 툴별 확인용).
        /// 앞 단계(전처리 → 패턴 → 픽스처)는 위치를 정하는 데 필요해서 실행하지만 그래픽은 그리지 않는다.
        /// </summary>
        public static UvInspectionResult Excute(int iDisplay, ICogImage inputImage, UvRunStep stopAt, int blobNum)
        {
            lock (UvVisionHeader.SyncRoot)
            {
                return ExcuteCore(iDisplay, inputImage, stopAt, blobNum);
            }
        }

        private static UvInspectionResult ExcuteCore(int iDisplay, ICogImage inputImage, UvRunStep stopAt, int blobNum)
        {
            var stopwatch = Stopwatch.StartNew();
            var result = new UvInspectionResult();
            var regions = new List<ICogGraphic>();
            var defects = new List<ICogGraphic>();
            var markers = new List<ICogGraphic>();
            string error = null;
            string stepMessage = null;
            ICogImage displayImage = inputImage;
            bool all = stopAt == UvRunStep.All;

            ClsUvPreprocess preprocess = UvVisionHeader.moPreprocess[iDisplay];
            ClsUvPattern pattern = UvVisionHeader.moPattern[iDisplay];
            ClsUvOrigin origin = UvVisionHeader.moOrigin[iDisplay];   //2026-11-23 추가
            ClsUvFixture fixture = UvVisionHeader.moFixture[iDisplay];
            ClsUvCircle circle = UvVisionHeader.moCircle[iDisplay];
            ClsUvBlob blob = UvVisionHeader.moBlob[iDisplay];
            ClsUvJudge judge = UvVisionHeader.moJudge[iDisplay];

            try
            {
                var color = inputImage as CogImage24PlanarColor;
                if (color == null)
                {
                    throw new InvalidOperationException("UV 검사에는 컬러 이미지가 필요합니다.");
                }

                // 1) 전처리
                UvPreprocessImages images = preprocess.Excute(color);
                result.Images = images;
                if (stopAt == UvRunStep.Preprocess)
                {
                    stepMessage = "전처리 완료 ([전처리 결과] 영상으로 확인)";
                    goto Finish;
                }

                //2026-11-23 추가: 2-1) 원점 = 하단 무늬 캘리퍼 먼저. 실패하면 2-2) 패턴으로 원점을 찾는다.
                bool originByCaliper = false;
                string caliperFail = null;
                if (origin.mi_Use == 1 || stopAt == UvRunStep.Origin)
                {
                    try
                    {
                        origin.Excute(images);
                    }
                    catch (Exception ex)
                    {
                        origin.mb_FindResult = false;
                        origin.ms_FailReason = ex.Message;
                    }

                    //2026-11-25 변경: [원점 전처리] 보기에는 X 캘리퍼가 실제로 쓴 영상을 보여 준다 (하단부: 원본 Green)
                    result.OriginTexture = origin.mo_XImage ?? origin.mo_TextureImage;
                    if (stopAt == UvRunStep.Origin)
                    {
                        markers.AddRange(origin.GetResultGraphics());
                        stepMessage = origin.mb_FindResult
                            //2026-11-24 변경: 왼쪽 띠 무늬 밝기와 오른쪽 띠 위치도 표시 (설정값 조정용)
                            ? $"[{origin.XSourceName}] {origin.ms_Path} → 원점 X {origin.md_ResultX:F1}, Y {origin.md_ResultY:F1} (왼쪽 띠 {origin.md_EdgeLeftX:F0}~{origin.md_EdgeRightX:F0}, 폭 {origin.md_Width:F0}, 대비 L {origin.md_ContrastLeft:F1} / R {origin.md_ContrastRight:F1}, 무늬 밝기 {origin.md_LeftTexture:F0}" +
                              (double.IsNaN(origin.md_RightEdgeLeftX) ? string.Empty : $", 오른쪽 띠 {origin.md_RightEdgeLeftX:F0}~{origin.md_RightEdgeRightX:F0}") +
                              $", 몸체 경계 Y {origin.md_BodyEdgeY:F0} 대비 {origin.md_ContrastY:F1})" +
                              (origin.mb_OffsetMatched ? string.Empty : "  ※ [패턴 원점에 맞추기] 전이라 검사에는 아직 쓰지 않음")
                            : $"[{origin.XSourceName}] 캘리퍼 원점 실패: " + origin.ms_FailReason;
                        goto Finish;
                    }

                    originByCaliper = origin.IsActive && origin.mb_FindResult;
                    if (!origin.mb_FindResult)
                    {
                        caliperFail = origin.ms_FailReason;
                    }

                    //2026-11-24 추가: 원점 확인 흐름이 실패했고 패턴 대체를 쓰지 않으면 여기서 원점 실패로 끝낸다
                    if (origin.IsActive && !origin.mb_FindResult && origin.mi_PatternFallback != 1 && stopAt != UvRunStep.Pattern)
                    {
                        //2026-11-24 변경: 실패 종류(정렬 불량 / 영상 불량 / 원점 확인 불가)를 메시지에 붙인다
                        error = ORIGIN_FAIL + (string.IsNullOrEmpty(origin.FailKindName) ? string.Empty : "(" + origin.FailKindName + ")") + ": " + caliperFail;
                        markers.AddRange(origin.GetResultGraphics());
                        goto Finish;
                    }
                }

                // 2-2) 패턴 (VPP: RedChannel → FixturePattern) - 캘리퍼가 원점을 잡았으면 생략 (패턴 툴 확인 단계는 항상 실행)
                if (!originByCaliper || stopAt == UvRunStep.Pattern)
                {
                    pattern.Excute(images.Get(preprocess.mi_PatternImage));
                    if (!pattern.mb_FindResult)
                    {
                        //2026-11-24 변경: 띠(1·2차)도 패턴(3차)도 못 찾았으면 원점 실패로 판정 ('원점 확인 실패 시 NG' 대상)
                        if (caliperFail != null && origin.IsActive && stopAt != UvRunStep.Pattern)
                        {
                            error = ORIGIN_FAIL + (string.IsNullOrEmpty(origin.FailKindName) ? string.Empty : "(" + origin.FailKindName + ")") +
                                    ": " + caliperFail + " / 패턴도 못 찾음";
                            markers.AddRange(origin.GetResultGraphics());
                        }
                        else
                        {
                            error = "FixturePattern not found";
                            if (caliperFail != null)
                            {
                                error += " (캘리퍼: " + caliperFail + ")";
                            }
                        }

                        goto Finish;
                    }

                    //2026-11-24 추가: 3차(패턴 대체) 원점도 기준 원점 ±T2 안이어야 인정한다
                    //  (정렬 불량 제품에서 패턴이 다른 곳을 잡아 거짓 OK가 되는 것을 막음. 패턴 원점 − 보정값 = 캘리퍼 기준과 같은 좌표)
                    if (caliperFail != null && origin.IsActive && origin.mb_RefSaved && stopAt != UvRunStep.Pattern)
                    {
                        double pdx = pattern.md_ResultX - origin.md_OffsetX - origin.md_RefX;
                        double pdy = pattern.md_ResultY - origin.md_OffsetY - origin.md_RefY;
                        if (Math.Abs(pdx) > origin.md_T2X || Math.Abs(pdy) > origin.md_T2Y)
                        {
                            error = ORIGIN_FAIL + "(정렬 불량): " + caliperFail +
                                    string.Format(CultureInfo.InvariantCulture, " / 패턴 원점도 기준에서 X {0:+0;-0}, Y {1:+0;-0} px (허용 ±{2:F0}, ±{3:F0})",
                                        pdx, pdy, origin.md_T2X, origin.md_T2Y);
                            markers.AddRange(origin.GetResultGraphics());
                            markers.Add(pattern.GetResultGraphic());
                            goto Finish;
                        }
                    }

                    if (all || stopAt == UvRunStep.Pattern)
                    {
                        markers.Add(pattern.GetResultGraphic());
                    }
                }

                result.OriginSource = originByCaliper
                    //2026-11-24 변경: ms_Path가 이미 "캘리퍼 …"로 시작하면 앞에 또 붙이지 않는다 ("캘리퍼 캘리퍼 OK" 중복 수정)
                    ? (origin.ms_Path.StartsWith("캘리퍼", StringComparison.Ordinal) ? origin.ms_Path : "캘리퍼 " + origin.ms_Path) + (origin.mb_Warning ? " ⚠" : string.Empty)
                    : (origin.IsActive ? "패턴(대체: " + caliperFail + ")" : "패턴");   //2026-11-24 변경: 왜 패턴으로 넘어갔는지 표시
                //2026-11-23 변경: 전체 결과에 어느 툴로 원점을 잡았는지 그린다
                //  캘리퍼: 띠 경계(초록) + 몸체 경계(분홍) + 원점(노랑) / 패턴: 패턴 매치 영역(위에서 추가) + 원점(주황)
                if (all)
                {
                    if (originByCaliper)
                    {
                        markers.AddRange(origin.GetResultGraphics());
                    }
                    else
                    {
                        markers.Add(new CogPointMarker
                        {
                            X = pattern.md_ResultX,
                            Y = pattern.md_ResultY,
                            SizeInScreenPixels = 40,
                            Color = CogColorConstants.Orange,
                            SelectedSpaceName = "#"
                        });
                    }

                    //2026-11-23 변경: 영상 위 원점 글씨(노랑/주황)는 표시하지 않는다. 원점 툴은 하단 결과 줄 "원점: …"으로 확인.
                }

                if (stopAt == UvRunStep.Pattern)
                {
                    stepMessage = $"패턴: 점수 {pattern.md_ResultScore:F2}, X {pattern.md_ResultX:F1}, Y {pattern.md_ResultY:F1}";
                    goto Finish;
                }

                // 3) 픽스처 (VPP: Pose X/Y → FixtureC)
                if (originByCaliper)
                {
                    fixture.SetOrigin(origin.md_ResultX, origin.md_ResultY, 0);   //2026-11-23 추가: 캘리퍼 원점
                }
                else
                {
                    fixture.SetOrigin(pattern);
                }

                displayImage = fixture.Excute(color);
                result.FixturedColor = displayImage;
                if (stopAt == UvRunStep.Fixture)
                {
                    markers.Add(CreateOriginMarker());
                    stepMessage = $"픽스처 원점 ({result.OriginSource}): X {fixture.md_FixX:F1}, Y {fixture.md_FixY:F1}";
                    goto Finish;
                }

                // 4) 원 찾기 (VPP: BlueChannel → FixtureC → FindCircle)
                bool needCircle = all || stopAt == UvRunStep.Circle ||
                    (stopAt == UvRunStep.Blob && blobNum == UvVisionHeader.BLOB_RING);
                if (needCircle)
                {
                    var circleImage = fixture.Excute(images.Get(preprocess.mi_FixtureImage)) as CogImage8Grey;
                    circle.Excute(circleImage);
                    if (circle.mb_FindResult)
                    {
                        blob.SetRingFromCircle(circle);
                    }
                    else if (all ? judge.mi_CircleFailNG == 1 : true)
                    {
                        error = "FindCircle not found";
                    }

                    if (stopAt == UvRunStep.Circle)
                    {
                        // 원 찾기 단계를 확인할 때만 찾은 원을 그린다 (전체 검사 결과에는 그리지 않음).
                        markers.Add(circle.GetResultGraphic());
                        if (circle.mb_FindResult)
                        {
                            stepMessage = $"원: 중심 ({circle.md_ResultCenterX:F1}, {circle.md_ResultCenterY:F1}), 반지름 {circle.md_ResultRadius:F1}";
                        }

                        goto Finish;
                    }
                }

                // 5) Blob (VPP: MedianFilter && Morphology → Blob, C, L, R)
                var blobImage = fixture.Excute(images.Preprocessed) as CogImage8Grey;
                result.FixturedPreprocessed = blobImage;
                for (int i = 0; i < UvVisionHeader.MAX_BLOB_COUNT; i++)
                {
                    if (!all && i != blobNum)
                    {
                        continue;
                    }

                    if (i == UvVisionHeader.BLOB_RING && !circle.mb_FindResult)
                    {
                        continue;
                    }

                    blob.Excute(blobImage, i, defects);
                    //2026-11-23 변경: 툴 하나만 볼 때 C/L/R 사각 영역은 편집용 영역만 보이게 하고 결과 복사본은 그리지 않는다
                    //(드래그로 옮긴 뒤 이전 위치의 영역이 남아 보이던 문제)
                    bool editableRect = !all && i != UvVisionHeader.BLOB_RING;
                    if (blob.mb_Run[i] && !editableRect)
                    {
                        regions.Add(blob.GetRegionGraphic(i));
                    }
                }

                if (stopAt == UvRunStep.Blob && blobNum >= 0)
                {
                    stepMessage = blob.mb_Run[blobNum]
                        ? $"Blob {UvVisionHeader.ms_BlobName[blobNum]}: 불량 {blob.mi_BlobCount[blobNum]}개"
                        : $"Blob {UvVisionHeader.ms_BlobName[blobNum]}: 실행 안 함 (사용 꺼짐 또는 원 못 찾음)";
                }

            Finish:
                //2026-11-24 변경: 패턴 실패는 '패턴 못 찾으면 NG', 원점 실패는 '원점 확인 실패 시 NG'(기본 켜짐)로 따로 판정한다.
                //  (전에는 원점 실패도 패턴 설정에 묶여 있어서, 그 설정이 꺼져 있으면 Blob 검사 없이 OK가 될 수 있었음)
                if (all && error != null && error.StartsWith("FixturePattern not found", StringComparison.Ordinal) && judge.mi_PatternFailNG != 1)
                {
                    error = null;
                }

                if (all && error != null && error.StartsWith(ORIGIN_FAIL, StringComparison.Ordinal) && judge.mi_OriginFailNG != 1)
                {
                    error = null;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            // 그래픽: 영역 → 불량 → 패턴/원 표시 (VPP 스크립트 순서)
            result.Graphics.AddRange(regions);
            result.Graphics.AddRange(defects);
            result.Graphics.AddRange(markers);
            result.Graphics.RemoveAll(g => g == null);
            if (error != null)
            {
                var label = new CogGraphicLabel();
                label.SetXYText(100, 100, error);
                label.Color = CogColorConstants.Red;
                label.SelectedSpaceName = "#";
                result.Graphics.Add(label);
            }

            result.DefectCount = defects.Count;
            result.IsPassed = error == null && defects.Count <= judge.mi_AllowDefectCount;
            result.IsStepRun = !all;
            if (all)
            {
                result.Message = error ?? (result.IsPassed ? "OK" : $"NG (불량 {defects.Count}개)");
                //2026-11-24 추가: 원점이 틀어짐 경고(T1~T2)로 통과했으면 자동 검사 로그에서 알 수 있게 남긴다
                if (error == null && origin != null && origin.IsActive && origin.mb_FindResult && origin.mb_Warning)
                {
                    result.Message += " (원점 경고: " + origin.ms_Path + ")";
                }
                //2026-11-24 추가: 띠로 못 찾고 패턴(3차)으로 원점을 잡아 통과했으면 표시
                else if (error == null && origin != null && origin.IsActive && !origin.mb_FindResult && result.OriginSource.StartsWith("패턴", StringComparison.Ordinal))
                {
                    result.Message += " (원점 경고: " + result.OriginSource + ")";
                }
            }
            else
            {
                result.Message = error ?? stepMessage ?? "완료";
            }

            result.Record = CreateRecord(displayImage, result.Graphics);
            result.ElapsedMs = stopwatch.ElapsedMilliseconds;
            return result;
        }

        /// <summary>픽스처 원점(@\FixtureC의 0,0) 표시</summary>
        private static ICogGraphic CreateOriginMarker()
        {
            var marker = new CogPointMarker
            {
                X = 0,
                Y = 0,
                SizeInScreenPixels = 40,
                Color = CogColorConstants.Magenta,
                SelectedSpaceName = "@\\" + ClsUvFixture.FixtureSpaceName
            };
            return marker;
        }

        /// <summary>기존 VPP 스크립트 ModifyLastRunRecord와 같은 형태의 결과 레코드</summary>
        private static ICogRecord CreateRecord(ICogImage image, IEnumerable<ICogGraphic> graphics)
        {
            var record = new CogRecord("Result.OutputImage", image.GetType(), CogRecordUsageConstants.Result, false, image, "Result.OutputImage");
            int index = 0;
            foreach (ICogGraphic graphic in graphics)
            {
                record.SubRecords.Add(new CogRecord("G" + (++index), graphic.GetType(), CogRecordUsageConstants.Result, false, graphic, "script"));
            }

            return record;
        }
    }
}
