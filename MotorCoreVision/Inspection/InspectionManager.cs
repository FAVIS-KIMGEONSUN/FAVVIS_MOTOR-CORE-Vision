using Cognex.VisionPro;
using Cognex.VisionPro.ToolBlock;
using DeeDiimSensors.DSProcessingTool;
using DSProcessingTool.ViewModel;
using OpenCvSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Media3D;

namespace FAVIS
{
    public sealed class InspectionManager : IDisposable
    {
        private bool _isVisionPro;

        private ProcessPathResolver _pathResolver;
        private ImageCollection _inputImage;

        private Cognex.VisionPro.ToolBlock.CogToolBlock _toolBlock;
        private readonly IReadOnlyDictionary<string, CogToolBlock> _tools;
        private readonly IReadOnlyDictionary<string, DSDMProcessing> _dicProcesses;
        private string _sequenceName;

        private readonly Dictionary<string, DSDMProcessing> _processes =
            new Dictionary<string, DSDMProcessing>(StringComparer.Ordinal);
        private DSDMProcessing _maskProcess;
        private DSDMProcessing _holeProcess;
        private readonly List<DSDMProcessing> _globalProcess = new List<DSDMProcessing>();
        private readonly List<DSDMProcessing> _localProcess = new List<DSDMProcessing>();

        private readonly List<ImageCollection> _maskResult = new List<ImageCollection>();
        private readonly List<ImageCollection> _holeResult = new List<ImageCollection>();
        private readonly List<ImageCollection> _globalResult = new List<ImageCollection>();
        private readonly List<ImageCollection> _localResult = new List<ImageCollection>();

        private readonly List<ImageCollection> _maskDisplay = new List<ImageCollection>();
        private readonly List<ImageCollection> _holeDisplay = new List<ImageCollection>();
        private readonly List<ImageCollection> _globalDisplay = new List<ImageCollection>();
        private readonly List<ImageCollection> _localDisplay = new List<ImageCollection>();

        private int _runStarted;
        private bool _isDisposed;
        private bool _isProcessConfigurationValid;

        public IReadOnlyList<ImageCollection> MaskResult => _maskResult.AsReadOnly();
        public IReadOnlyList<ImageCollection> HoleResult => _holeResult.AsReadOnly();
        public IReadOnlyList<ImageCollection> GlobalResult => _globalResult.AsReadOnly();
        public IReadOnlyList<ImageCollection> LocalResult => _localResult.AsReadOnly();
        public IReadOnlyList<ImageCollection> MaskDisplay => _maskDisplay.AsReadOnly();
        public IReadOnlyList<ImageCollection> HoleDisplay => _holeDisplay.AsReadOnly();
        public IReadOnlyList<ImageCollection> GlobalDisplay => _globalDisplay.AsReadOnly();
        public IReadOnlyList<ImageCollection> LocalDisplay => _localDisplay.AsReadOnly();
        public string SequenceName => _sequenceName;

        //2026-11-24 추가: VisionPro(vpp)가 아닌 시퀀스(SIDE)는 표면 검사로 판정한다
        public bool IsSurfaceInspection => !_isVisionPro;

        //2026-11-28 추가: 내경 PC(#65B)의 시퀀스는 외부 표면 검사 대신 내경 검사(InternalSurfaceInspect)로 판정한다
        public bool IsInternalSurfaceInspection => !_isVisionPro && InternalSurfaceInspectService.IsInternalSequenceName(_sequenceName);

        public ImageCollection InputImage
        {
            get => _inputImage;
            set
            {
                ThrowIfDisposed();
                if (_inputImage != value)
                {
                    ImageCollection previousInputImage = _inputImage;
                    _inputImage = value;
                    previousInputImage?.Dispose();
                    previousInputImage = null;
                }
            }
        }

        public InspectionManager(
            ProcessPathResolver pathResolver,
            ImageCollection images,
            IReadOnlyDictionary<string, CogToolBlock> tools,
            IReadOnlyDictionary<string, DSDMProcessing> dicProcesses,
            string sequenceName)
        {
            _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
            _tools = tools ?? throw new ArgumentNullException(nameof(tools));
            _dicProcesses = dicProcesses ?? throw new ArgumentNullException(nameof(dicProcesses));
            _sequenceName = sequenceName ?? throw new ArgumentNullException(nameof(sequenceName));
            _inputImage = images;
            _isVisionPro = _pathResolver.IsVisionPro;

            try
            {
                RunOnStaThread(() =>
                {
                    if (_isVisionPro)
                    {
                        UpdateToolBlock();
                        return true;
                    }

                    //2026-11-24 변경: SIDE는 디딤 JSON을 읽지 않음
                    return true;
                });
                _isProcessConfigurationValid = true;
            }
            catch
            {
                _inputImage?.Dispose();
                _inputImage = null;
                throw;
            }
        }

        public void Configure(ProcessPathResolver pathResolver, string sequenceName, bool forceReload = false)
        {
            if (pathResolver == null)
            {
                throw new ArgumentNullException(nameof(pathResolver));
            }

            if (sequenceName == null)
            {
                throw new ArgumentNullException(nameof(sequenceName));
            }

            ThrowIfDisposed();
            if (Interlocked.CompareExchange(ref _runStarted, 0, 0) != 0)
            {
                throw new InvalidOperationException(
                    "검사 실행 중에는 InspectionManager 설정을 변경할 수 없습니다.");
            }

            if (!forceReload &&
                _isProcessConfigurationValid &&
                string.Equals(_sequenceName, sequenceName, StringComparison.Ordinal) &&
                (!_isVisionPro ||
                    (_tools.TryGetValue(sequenceName, out CogToolBlock cachedTool) &&
                     ReferenceEquals(_toolBlock, cachedTool))) &&
                _processes.All(process =>
                    _dicProcesses.TryGetValue(process.Key, out DSDMProcessing cachedProcess) &&
                    ReferenceEquals(process.Value, cachedProcess)) &&
                AreSameResolver(_pathResolver, pathResolver))
            {
                return;
            }

            RunOnStaThread(() =>
            {
                _isProcessConfigurationValid = false;
                ClearAll(_maskResult);
                ClearAll(_holeResult);
                ClearAll(_globalResult);
                ClearAll(_localResult);
                ClearAll(_maskDisplay);
                ClearAll(_holeDisplay);
                ClearAll(_globalDisplay);
                ClearAll(_localDisplay);
                ClearProcessReferences();

                _pathResolver = pathResolver;
                _sequenceName = sequenceName;
                _isVisionPro = pathResolver.IsVisionPro;
                _toolBlock = null;
                if (_isVisionPro)
                {
                    UpdateToolBlock();
                }
                else
                {
                    //2026-11-24 변경: SIDE는 디딤 JSON을 읽지 않음
                }

                _isProcessConfigurationValid = true;
                return true;
            });
        }

        private static bool AreSameResolver(
            ProcessPathResolver left,
            ProcessPathResolver right)
        {
            return AreSamePaths(left.Mask, right.Mask) &&
                AreSamePaths(left.Hole, right.Hole) &&
                AreSamePaths(left.Global, right.Global) &&
                AreSamePaths(left.Local, right.Local);
        }

        private static bool AreSamePaths(
            IReadOnlyList<ResolvedProcessPath> left,
            IReadOnlyList<ResolvedProcessPath> right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null || left.Count != right.Count)
            {
                return false;
            }

            for (int index = 0; index < left.Count; index++)
            {
                if (!string.Equals(left[index].Path, right[index].Path, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private void UpdateToolBlock()
        {
            if (!_tools.TryGetValue(_sequenceName, out _toolBlock) || _toolBlock == null)
            {
                throw new InvalidOperationException(
                    $"시퀀스 '{_sequenceName}'의 ToolBlock이 App.tools에 로드되지 않았습니다.");
            }
        }

        /// <summary>
        /// App에서 관리하는 시퀀스의 Process 참조를 연결한다.
        /// </summary>
        /// <exception cref="InvalidOperationException">Mask Process 경로가 설정되지 않은 경우</exception>
        private void UpdateProcess()
        {
            if (_pathResolver.Mask.Count == 0)
            {
                throw new InvalidOperationException("Mask Process 경로가 설정되지 않았습니다.");
            }

            try
            {
                _maskProcess = GetProcess(_pathResolver.Mask[0]);

                foreach (ResolvedProcessPath processPath in _pathResolver.Global)
                {
                    _globalProcess.Add(GetProcess(processPath));
                }

                foreach (ResolvedProcessPath processPath in _pathResolver.Local)
                {
                    _localProcess.Add(GetProcess(processPath));
                }
            }
            catch
            {
                ClearProcessReferences();
                throw;
            }
        }

        public ImageCollection RunMask()
        {
            ThrowIfDisposed();
            return RunOnStaThread(RunMaskCore);
        }

        public ImageCollection RunHole()
        {
            ThrowIfDisposed();
            return RunOnStaThread(RunHoleCore);
        }

        public IReadOnlyList<ImageCollection> RunGlobal()
        {
            ThrowIfDisposed();
            return RunOnStaThread(() =>
            {
                RunGlobalCore();
                return _globalResult.AsReadOnly();
            });
        }

        public ImageCollection RunGlobal(int processIndex)
        {
            ThrowIfDisposed();
            return RunOnStaThread(() => RunGlobalCore(processIndex));
        }

        public IReadOnlyList<ImageCollection> RunLocal()
        {
            ThrowIfDisposed();
            return RunOnStaThread(() =>
            {
                RunLocalCore();
                return _localResult.AsReadOnly();
            });
        }

        public ImageCollection RunLocal(int processIndex)
        {
            ThrowIfDisposed();
            return RunOnStaThread(() => RunLocalCore(processIndex));
        }

        public InspectionRunResult Run()
        {
            ThrowIfDisposed();
            BeginRun();
            try
            {
                return RunOnStaThread(RunCore);
            }
            finally
            {
                EndRun();
            }
        }

        public bool Judge()
        {
            return false;
        }

        public SelectedProcessInspectionResult RunSelected(ProcessPathGroup group, int processIndex)
        {
            ThrowIfDisposed();
            BeginRun();
            try
            {
                return RunOnStaThread(() =>
                {
                    if (_isVisionPro)
                        return RunSelectedToolBlock();

                    //2026-11-24 변경: SIDE는 디딤 Process 대신 표면 검사 결과(합성 이미지)를 돌려준다
                    //2026-11-28 변경: 내경 시퀀스는 내경 검사
                    bool isInternal = IsInternalSurfaceInspection;
                    InspectionRunResult surface = isInternal ? RunInternalSurfaceInspect() : RunSurfaceInspect();
                    return new SelectedProcessInspectionResult(
                        ProcessPathGroup.Global,
                        0,
                        isInternal ? "InternalSurfaceInspect" : "SurfaceInspect",
                        surface.DisplayImages ?? new List<ImageFormat>().AsReadOnly());
                });
            }
            finally
            {
                EndRun();
            }
        }

        private SelectedProcessInspectionResult RunSelectedToolBlock()
        {
            //2026-11-23 추가: 세팅 창에서 저장한 UV 설정이 있으면 VPP 대신 프로그램 툴로 검사
            UvInspectionResult uvResult = TryRunUvTools();
            if (uvResult != null)
            {
                return new SelectedProcessInspectionResult(uvResult.Record);
            }

            RunToolBlock();

            ICogRecord record = null;

            if (_toolBlock.RunStatus.Result == CogToolResultConstants.Accept)
            {
                var mainRecord = _toolBlock.CreateLastRunRecord();
                if (mainRecord.SubRecords.Count > 0)
                {
                    record = mainRecord.SubRecords[mainRecord.SubRecords.Count - 1];
                }
            }

            return new SelectedProcessInspectionResult(record);
        }

        //2026-11-23 추가: 프로그램 내장 UV 툴 검사. 설정이 없거나 '프로그램 툴로 검사'가 꺼져 있으면 null (기존 VPP로 검사)
        private UvInspectionResult TryRunUvTools()
        {
            int display = UvVisionHeader.GetActiveDisplay(_sequenceName);
            if (display < 0)
            {
                return null;
            }

            if (_inputImage == null || _inputImage.Count == 0)
            {
                throw new InvalidOperationException("UV 검사 입력 이미지가 비어 있습니다.");
            }

            UvInspectionResult result = ClsUvInspection.Excute(display, _inputImage.ToCognexImage());
            Debug.WriteLine($"[UV:{_sequenceName}] {result.Message}, Defects={result.DefectCount}, {result.ElapsedMs}ms");
            return result;
        }

        private bool RunToolBlock()
        {
            UpdateToolBlock();
            if (_inputImage == null || _inputImage.Count == 0)
            {
                throw new InvalidOperationException("ToolBlock 검사 입력 이미지가 비어 있습니다.");
            }

            _toolBlock.Inputs["InputImage"].Value = _inputImage.ToCognexImage();
            _toolBlock.Run();

            bool isPass = _toolBlock.RunStatus.Result == CogToolResultConstants.Accept;

            // Defects 출력은 ArrayList가 아니라 CogGraphicCollection일 수 있으므로
            // ICollection으로 읽는다. (as ArrayList는 null이 되어 항상 NG가 된다.)
            object defectsValue = _toolBlock.Outputs["Defects"].Value;
            System.Collections.ICollection defects = defectsValue as System.Collections.ICollection;
            Debug.WriteLine(
                $"[ToolBlock:{_sequenceName}] RunStatus={_toolBlock.RunStatus.Result}, " +
                $"Message={_toolBlock.RunStatus.Message}, " +
                $"DefectsType={defectsValue?.GetType().Name ?? "null"}, " +
                $"DefectsCount={(defects != null ? defects.Count.ToString() : "n/a")}");

            isPass &= defects != null && defects.Count <= 0;

            return isPass;
        }

        private void BeginRun()
        {
            if (Interlocked.CompareExchange(ref _runStarted, 1, 0) != 0)
            {
                throw new InvalidOperationException("InspectionManager에서 다른 검사가 실행 중입니다.");
            }
        }

        private void EndRun()
        {
            Interlocked.Exchange(ref _runStarted, 0);
        }

        private static TResult RunOnStaThread<TResult>(Func<TResult> operation)
        {
            System.Windows.Threading.Dispatcher dispatcher =
                Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                return dispatcher.CheckAccess()
                    ? operation()
                    : dispatcher.Invoke(operation);
            }

            TResult result = default(TResult);
            Exception runException = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = operation();
                }
                catch (Exception ex)
                {
                    runException = ex;
                }
            })
            {
                IsBackground = true,
                Name = "InspectionManager"
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (runException != null)
            {
                ExceptionDispatchInfo.Capture(runException).Throw();
            }

            return result;
        }

        private InspectionRunResult RunCore()
        {
            if (_isVisionPro)
            {
                //2026-11-23 추가: 프로그램 내장 UV 툴 우선
                UvInspectionResult uvResult = TryRunUvTools();
                if (uvResult != null)
                {
                    return new InspectionRunResult(uvResult.Record, uvResult.IsPassed);
                }

                bool passed = RunToolBlock();
                ICogRecord record = null;
                var mainRecrod = _toolBlock?.CreateLastRunRecord();
                if (mainRecrod != null && mainRecrod.SubRecords.Count > 0)
                {
                    record = mainRecrod.SubRecords[mainRecrod.SubRecords.Count - 1];
                }
                return new InspectionRunResult(record, passed);
            }

            //2026-11-24 변경: 디딤 경로 대신 표면 검사 사용
            //2026-11-28 변경: 내경 시퀀스는 내경 검사(InternalSurfaceInspect)
            return IsInternalSurfaceInspection ? RunInternalSurfaceInspect() : RunSurfaceInspect();
        }

        private SelectedProcessInspectionResult RunSelectedCore(
            ProcessPathGroup group,
            int processIndex)
        {
            switch (group)
            {
                case ProcessPathGroup.Mask:
                    ImageCollection mask = RunMaskCore();
                    return CreateSelectedResult(group, processIndex, mask);

                case ProcessPathGroup.Hole:
                    ImageCollection hole = RunHoleCore();
                    return CreateSelectedResult(group, processIndex, hole);
                case ProcessPathGroup.Global:
                    //RunMaskAndHole();
                    return CreateSelectedResult(
                        group,
                        processIndex,
                        RunGlobalCore(processIndex));
                case ProcessPathGroup.Local:
                    return CreateSelectedResult(
                        group,
                        processIndex,
                        RunLocalCore(processIndex));
                default:
                    throw new ArgumentOutOfRangeException(nameof(group), group, "알 수 없는 Process 그룹입니다.");
            }
        }

        private SelectedProcessInspectionResult CreateSelectedResult(
            ProcessPathGroup group,
            int processIndex,
            ImageCollection images)
        {
            IReadOnlyList<ResolvedProcessPath> paths = _pathResolver[group];
            return new SelectedProcessInspectionResult(
                group,
                processIndex,
                paths[processIndex].Path,
                new List<ImageFormat>(images).AsReadOnly());
        }

        private void RunMaskAndHole()
        {
            RunMaskCore();
            if (_holeProcess != null)
            {
                RunHoleCore();
            }
        }

        private ImageCollection RunMaskCore()
        {
            ClearAll(_maskResult);
            ClearAll(_maskDisplay);
            ClearAll(_globalResult);
            ClearAll(_globalDisplay);
            ClearAll(_localResult);
            ClearAll(_localDisplay);
            List<ImageFormat> outputImages = ExecuteProcess(
                _maskProcess,
                _inputImage.ToList(),
                _pathResolver.Mask[0]);
            ImageCollection result = new ImageCollection(outputImages);

            StoreResult(_maskResult, _maskDisplay, 0, result);
            return result;
        }

        private ImageCollection RunHoleCore()
        {
            ClearAll(_holeResult); ClearAll(_holeDisplay);
            ClearAll(_globalResult); ClearAll(_globalDisplay);
            ClearAll(_localResult); ClearAll(_localDisplay);
            if (_holeProcess == null)
            {
                return null;
            }

            List<ImageFormat> outputImages = ExecuteProcess(
                _holeProcess,
                _inputImage.ToImageFormatList(),
                _pathResolver.Hole[0]);
            ImageCollection result = new ImageCollection(outputImages);

            StoreResult(_holeResult, _holeDisplay, 0, result);
            return result;
        }

        private void RunGlobalCore()
        {
            ValidateResultInput(GetFinalMaskResult(), "Mask/Hole");

            ClearAll(_globalResult);
            ClearAll(_globalDisplay);
            ClearAll(_localResult);
            ClearAll(_localDisplay);

            for (int index = 0; index < _globalProcess.Count; index++)
            {
                RunGlobalCore(index);
            }
        }

        private ImageCollection RunGlobalCore(int processIndex)
        {
            ValidateProcessIndex(processIndex, _globalProcess.Count, nameof(processIndex));
            ImageCollection input = GetFinalMaskResult();
            ClearAt(_globalResult, processIndex); ClearAt(_globalDisplay, processIndex);
            ClearAt(_localResult, processIndex); ClearAt(_localDisplay, processIndex);

            List<ImageFormat> outputImages = ExecuteProcess(
                _globalProcess[processIndex],
                input.ToList(),
                _pathResolver.Global[processIndex]);
            ImageCollection result = new ImageCollection(outputImages);
            StoreResult(_globalResult, _globalDisplay, processIndex, result);
            return result;
        }

        private void RunLocalCore()
        {
            
            ClearAll(_localResult);
            ClearAll(_localDisplay);

            for (int index = 0; index < _globalProcess.Count; index++)
            {
                RunLocalCore(index);
            }
        }

        private ImageCollection RunLocalCore(int processIndex)
        {
            ValidateProcessIndex(processIndex, _localProcess.Count, nameof(processIndex));

            ImageCollection input = GetResultAt(_globalResult, processIndex, $"Local Process {processIndex}를 실행하기 전에 해당 Global Process를 실행해야 합니다.");
            
            ClearAt(_localResult, processIndex); 
            ClearAt(_localDisplay, processIndex);

            List<ImageFormat> outputImages = ExecuteProcess(
                _localProcess[processIndex],
                input.ToList(),
                _pathResolver.Local[processIndex]);
            WriteResultBlobInfo(processIndex, outputImages);
            ImageCollection result = new ImageCollection(outputImages);
            StoreResult(_localResult, _localDisplay, processIndex, result);
            return result;
        }

        private static void WriteResultBlobInfo(
            int processIndex,
            IEnumerable<ImageFormat> resultImages)
        {
            int imageIndex = 0;
            foreach (ImageFormat resultImage in resultImages)
            {
                imageIndex++;

                if (resultImage == null)
                {
                    Debug.WriteLine(
                        $"[RunLocalCore] Process={processIndex}, ImageIndex={imageIndex}, Image=null");
                    continue;
                }

                string imageName = resultImage.ResultName ?? resultImage.Name;
                var blobGroups = resultImage.reult?.ResultBlobInfo;
                if (blobGroups == null)
                {
                    Debug.WriteLine(
                        $"[RunLocalCore] Process={processIndex}, ImageIndex={imageIndex}, " +
                        $"Image={imageName}, ResultBlobInfo=null");
                    continue;
                }

                Debug.WriteLine(
                    $"[RunLocalCore] Process={processIndex}, ImageIndex={imageIndex}, Image={imageName}, " +
                    $"ResultBlobInfo groups={blobGroups.Count}");

                for (int groupIndex = 0; groupIndex < blobGroups.Count; groupIndex++)
                {
                    List<DSProcessingTool.ViewModel.Resultdata.ResultDataInfo> blobGroup =
                        blobGroups[groupIndex];
                    if (blobGroup == null)
                    {
                        continue;
                    }

                    for (int blobIndex = 0; blobIndex < blobGroup.Count; blobIndex++)
                    {
                        DSProcessingTool.ViewModel.Resultdata.ResultDataInfo blob =
                            blobGroup[blobIndex];
                        if (blob == null)
                        {
                            continue;
                        }

                        Debug.WriteLine(
                            $"[RunLocalCore] Process={processIndex}, ImageIndex={imageIndex}, " +
                            $"Image={imageName}, " +
                            $"ResultBlobInfo[{groupIndex}][{blobIndex}]: " +
                            $"ROI=({blob.ROI.X},{blob.ROI.Y},{blob.ROI.Width},{blob.ROI.Height}), " +
                            $"Length={blob.Length}, Thickness={blob.Thickness}, Area={blob.Area}, " +
                            $"Names=[{string.Join(", ", blob.Names ?? new string[0])}], " +
                            $"Min=[{string.Join(", ", blob.Min ?? new int[0])}], " +
                            $"Max=[{string.Join(", ", blob.Max ?? new int[0])}], " +
                            $"Std=[{string.Join(", ", blob.Std ?? new double[0])}], " +
                            $"Avg=[{string.Join(", ", blob.Avg ?? new double[0])}], " +
                            $"Ratio=[{string.Join(", ", blob.Ratio ?? new double[0])}], " +
                            $"ProcessRatio=[{string.Join(", ", blob.ProcessRatio ?? new double[0])}], " +
                            $"WeightedSum=[{string.Join(", ", blob.WeightedSum ?? new double[0])}], " +
                            $"Scalemax=[{string.Join(", ", blob.Scalemax ?? new double[0])}]");
                    }
                }
            }
        }

        private ImageCollection GetFinalMaskResult()
        {
            return GetResultAt(
                _maskResult,
                0,
                "Global/Local Process를 실행하기 전에 Mask Process를 실행해야 합니다.");
        }

        private static List<ImageFormat> CreateProcessInputs(
            ImageCollection images,
            string stageName)
        {
            List<ImageFormat> inputs = images.CopyWithoutDisplayImage();
            if (inputs.Count == 0)
            {
                throw new InvalidOperationException(
                    $"{stageName} Process 결과에 다음 단계로 전달할 이미지가 없습니다.");
            }

            return inputs;
        }

        private static List<ImageFormat> ExecuteProcess(
            DSDMProcessing process,
            List<ImageFormat> inputImages,
            ResolvedProcessPath processPath)
        {
            List<ImageFormat> outputImages = null;
            try
            {
                //process.SetImage(inputImages);
                //process.GetProcessCudaMemory(out ulong memory);
                //process.ShowDialog();

                process.AlgorithmRunStart(inputImages, out outputImages, null, null, null, false);
                if (outputImages == null)
                {
                    throw new InvalidOperationException("Process 실행 결과 이미지 목록이 null입니다.");
                }

                return outputImages;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"{processPath.Group}[{processPath.Index}] Process 실행 실패: {processPath.Path}",
                    ex);
            }
            finally
            {
                //DisposeImageFormats(inputImages, outputImages);
            }
        }

        private static void DisposeImageFormats(
            IEnumerable<ImageFormat> first,
            IEnumerable<ImageFormat> second = null)
        {
            var disposed = new HashSet<ImageFormat>(ImageFormatReferenceComparer.Instance);
            foreach (IEnumerable<ImageFormat> images in new[] { first, second })
            {
                if (images == null)
                {
                    continue;
                }

                foreach (ImageFormat image in images)
                {
                    if (image != null && disposed.Add(image))
                    {
                        image.Dispose();
                    }
                }
            }
        }

        private static ImageCollection CreateDisplayCollection(ImageCollection result)
        {
            var displayImages = new ImageCollection();
            try
            {
                foreach (int index in result.Indexes)
                {
                    ImageFormat image;
                    string imageName;
                    if (result.TryGetImage(index, out image) &&
                        result.TryGetImageName(index, out imageName) &&
                        imageName.StartsWith("DISPLAY", StringComparison.OrdinalIgnoreCase))
                    {
                        displayImages.Add(index, image, imageName);
                    }
                }

                return displayImages;
            }
            catch
            {
                displayImages.Dispose();
                throw;
            }
        }

        private static void StoreResult(
            List<ImageCollection> results,
            List<ImageCollection> displays,
            int index,
            ImageCollection result)
        {
            ImageCollection display = null;
            try
            {
                display = CreateDisplayCollection(result);
                EnsureResultIndex(results, index);
                EnsureResultIndex(displays, index);
                results[index]?.Dispose();
                displays[index]?.Dispose();
                results[index] = result;
                displays[index] = display;
            }
            catch
            {
                result.Dispose();
                display?.Dispose();
                throw;
            }
        }

        private static void EnsureResultIndex(List<ImageCollection> results, int index)
        {
            while (results.Count <= index)
            {
                results.Add(null);
            }
        }

        private static ImageCollection GetResultAt(List<ImageCollection> results, int index, string errorMessage)
        {
            if (index < 0 || index >= results.Count || results[index] == null)
            {
                throw new InvalidOperationException(errorMessage);
            }

            return results[index];
        }

        private static void ClearAt(List<ImageCollection> imageList, int index)
        {
            if (index < imageList.Count)
            {
                imageList[index]?.Dispose();
                imageList[index] = null;
            }
        }

        private static void ClearAll(List<ImageCollection> imageList)
        {
            for (int i = 0; i < imageList.Count; i++)
            {
                ClearAt(imageList, i);
            }
        }

        private static void ValidateResultInput(ImageCollection images, string stageName)
        {
            if (images == null || images.Count == 0)
            {
                throw new InvalidOperationException(
                    $"{stageName} Process 결과가 비어 있어 다음 단계를 실행할 수 없습니다.");
            }
        }

        private static void ValidateProcessIndex(int index, int count, string parameterName)
        {
            if (index < 0 || index >= count)
            {
                throw new ArgumentOutOfRangeException(
                    parameterName,
                    index,
                    "선택한 Process 인덱스가 설정 범위를 벗어났습니다.");
            }
        }

        //2026-11-24 추가: SIDE 검사는 디딤 JSON 대신 외부 표면 검사(SurfaceInspect)를 사용한다.
        //  작업 파일은 고정 이름으로 덮어쓰므로 장시간 가동해도 디스크가 늘지 않는다.
        //  결과 이미지는 원본 전체 크기 밝기 영상에 결함 표시 부분만 덮어써서 메인 화면과 저장 파일에 쓴다.
        private const int SurfaceInspectTimeoutMs = 20000;
        private static readonly object SurfaceWorkLock = new object();

        /// <summary>표면 검사 결과 이미지를 저장할 폴더 (null이면 저장 안 함). InspectionService가 제품번호·스텝 기준으로 지정한다.</summary>
        public string SurfaceSaveDirectory { get; set; }

        /// <summary>결과 이미지 저장 방식 (촬영 이미지 저장 설정과 동일)</summary>
        public ImageSaveMode SurfaceSaveMode { get; set; } = ImageSaveMode.All;

        private InspectionRunResult RunSurfaceInspect()
        {
            if (_inputImage == null || _inputImage.Count == 0)
            {
                throw new InvalidOperationException("표면 검사 입력 이미지가 비어 있습니다.");
            }

            int rgIndex = -1;
            int inIndex = -1;
            foreach (int index in _inputImage.Indexes)
            {
                string name;
                if (!_inputImage.TryGetImageName(index, out name) || string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (name.IndexOf("RG2", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    rgIndex = index;
                }
                else if (name.IndexOf("IN2", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    inIndex = index;
                }
            }

            if (rgIndex < 0 || inIndex < 0)
            {
                throw new InvalidOperationException("표면 검사에는 RG2(밝기)와 IN2(깊이) 영상이 모두 필요합니다.");
            }

            string workDir = Path.Combine(Path.GetDirectoryName(SurfaceInspectService.ExePath) ?? string.Empty, "Work");
            Directory.CreateDirectory(workDir);
            //2026-11-28 변경: 입력 영상은 BMP 고정 (무손실, 저장 가장 빠름). 서버는 파일 내용으로 읽고, 파일명 토큰(_RG2/_IN2)은 그대로 유지한다.
            string inputExt = SurfaceInspectService.InputExtension;
            string intensityPath = Path.Combine(workDir, "intensity_RG2" + inputExt);
            string depthPath = Path.Combine(workDir, "depth_IN2" + inputExt);
            string resultPng = Path.Combine(workDir, "result.png");
            string resultCsv = Path.Combine(workDir, "result.csv");

            lock (SurfaceWorkLock)
            {
                //2026-11-25 추가: 구간별 시간 측정 (저장 / 서버 검사 / 합성·저장)
                Stopwatch swSurface = Stopwatch.StartNew();
                SaveSurfaceImage(_inputImage, rgIndex, intensityPath);
                SaveSurfaceImage(_inputImage, inIndex, depthPath);
                long saveInputMs = swSurface.ElapsedMilliseconds;
                swSurface.Restart();

                //2026-11-24 수정: Task.Run은 Task<T>를 그대로 반환하므로 Unwrap 불필요 (빌드 오류 CS1929)
                Task<SurfaceInspect.Client.InspectResult> task =
                    Task.Run(() => SurfaceInspectService.InspectAsync(intensityPath, depthPath, resultPng, resultCsv));
                if (!task.Wait(SurfaceInspectTimeoutMs))
                {
                    throw new TimeoutException("표면 검사 응답 시간 초과 (" + SurfaceInspectTimeoutMs + " ms)");
                }

                SurfaceInspect.Client.InspectResult result = task.Result;
                long inspectMs = swSurface.ElapsedMilliseconds;
                swSurface.Restart();
                Debug.WriteLine($"[SurfaceInspect:{_sequenceName}] Judge={result.Judge}, Message={result.Message}");

                if (result.Judge == SurfaceInspect.Client.InspectJudge.OK ||
                    result.Judge == SurfaceInspect.Client.InspectJudge.NG)
                {
                    bool passed = result.Judge == SurfaceInspect.Client.InspectJudge.OK;

                    //2026-11-24 추가: 결과 이미지를 원본 전체 크기에 합성 → 메인 화면 표시 + 스텝 폴더 저장
                    using (Mat composite = BuildSurfaceComposite(_inputImage, rgIndex, resultPng))
                    {
                        if (composite == null)
                        {
                            Debug.WriteLine($"[SurfaceInspect:{_sequenceName}] 결과 이미지 합성 실패: {resultPng}");
                            return new InspectionRunResult(null, null, null, null, passed);
                        }

                        SaveSurfaceResult(composite, passed);   //2026-11-28 변경: RG2_result.jpg 로 저장
                        InspectionRunResult surfaceRun = new InspectionRunResult(null, null, null, LoadSurfaceDisplay(composite), passed);
                        Debug.WriteLine($"[SurfaceInspect:{_sequenceName}] 시간(ms) 입력저장={saveInputMs}, 서버검사={inspectMs}, 합성/저장={swSurface.ElapsedMilliseconds}");
                        //2026-11-25 추가: 검증용 - 마지막 검사 시간을 파일 1줄로 덮어쓴다 (확인 후 삭제 가능)
                        try
                        {
                            File.WriteAllText(Path.Combine(workDir, "last_timing.txt"),
                                $"{DateTime.Now:HH:mm:ss.fff} {_sequenceName} 입력={inputExt} 입력저장={saveInputMs}ms 서버검사={inspectMs}ms 합성/저장={swSurface.ElapsedMilliseconds}ms" + Environment.NewLine);
                        }
                        catch { }
                        return surfaceRun;
                    }
                }

                throw new InvalidOperationException("표면 검사 오류: " + result.Message);
            }
        }

        //2026-11-28 추가: 내경 검사 (InternalSurfaceInspect). REF(밝기) + RGN(깊이) 한 쌍을 서버에 보내고 결과 영상을 표시/저장한다.
        //  입력 영상: 이름에 REF가 들어간 첫 영상(예: 1_REF, 8_REF 중 1_REF) + 이름에 RGN이 들어간 영상(예: 9_RGN)
        //  작업 파일은 고정 이름으로 덮어쓰므로 디스크가 늘지 않는다 (표면 검사와 같은 방식).
        private static readonly object InternalWorkLock = new object();

        private InspectionRunResult RunInternalSurfaceInspect()
        {
            if (_inputImage == null || _inputImage.Count == 0)
            {
                throw new InvalidOperationException("내경 검사 입력 이미지가 비어 있습니다.");
            }

            int refIndex = -1;
            int rgnIndex = -1;
            foreach (int index in _inputImage.Indexes.OrderBy(i => i))
            {
                string name;
                if (!_inputImage.TryGetImageName(index, out name) || string.IsNullOrEmpty(name))
                {
                    continue;
                }

                if (refIndex < 0 && name.IndexOf("REF", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    refIndex = index;
                }
                else if (rgnIndex < 0 && name.IndexOf("RGN", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    rgnIndex = index;
                }
            }

            if (refIndex < 0 || rgnIndex < 0)
            {
                throw new InvalidOperationException("내경 검사에는 REF(밝기)와 RGN(깊이) 영상이 모두 필요합니다.");
            }

            string workDir = Path.Combine(Path.GetDirectoryName(InternalSurfaceInspectService.ExePath) ?? string.Empty, "Work");
            Directory.CreateDirectory(workDir);
            // 입력 영상은 BMP 고정 (표면 검사와 같음). 결과 영상은 안내서와 같이 JPG로 요청한다.
            string inputExt = SurfaceInspectService.InputExtension;
            string refPath = Path.Combine(workDir, "input_REF" + inputExt);
            string rgnPath = Path.Combine(workDir, "input_RGN" + inputExt);
            string resultImage = Path.Combine(workDir, "result.jpg");
            string resultCsv = Path.Combine(workDir, "result.csv");

            lock (InternalWorkLock)
            {
                Stopwatch sw = Stopwatch.StartNew();
                // 이전 결과가 남아 있으면 이번 결과로 착각할 수 있으므로 먼저 지운다
                foreach (string old in Directory.EnumerateFiles(workDir, "result*"))
                {
                    try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }

                SaveSurfaceImage(_inputImage, refIndex, refPath);
                SaveSurfaceImage(_inputImage, rgnIndex, rgnPath);
                long saveInputMs = sw.ElapsedMilliseconds;
                sw.Restart();

                Task<InternalSurfaceInspect.Client.InspectResult> task =
                    Task.Run(() => InternalSurfaceInspectService.InspectAsync(refPath, rgnPath, resultImage, resultCsv, _sequenceName));
                if (!task.Wait(SurfaceInspectTimeoutMs))
                {
                    throw new TimeoutException("내경 검사 응답 시간 초과 (" + SurfaceInspectTimeoutMs + " ms)");
                }

                InternalSurfaceInspect.Client.InspectResult result = task.Result;
                long inspectMs = sw.ElapsedMilliseconds;
                sw.Restart();
                Debug.WriteLine($"[InternalSurfaceInspect:{_sequenceName}] 면={InternalSurfaceInspectService.ResolveSurface(_sequenceName)}, Judge={result.Judge}, Message={result.Message}, 입력저장={saveInputMs}ms, 서버검사={inspectMs}ms");

                if (result.Judge != InternalSurfaceInspect.Client.InspectJudge.OK &&
                    result.Judge != InternalSurfaceInspect.Client.InspectJudge.NG)
                {
                    throw new InvalidOperationException("내경 검사 오류: " + result.Message);
                }

                bool passed = result.Judge == InternalSurfaceInspect.Client.InspectJudge.OK;
                if (string.IsNullOrEmpty(result.ResultImageRef))
                {
                    Debug.WriteLine($"[InternalSurfaceInspect:{_sequenceName}] 결과 영상이 없습니다: {resultImage}");
                    return new InspectionRunResult(null, null, null, null, passed);
                }

                using (Mat overlay = Cv2.ImRead(result.ResultImageRef, ImreadModes.Color))
                {
                    if (overlay.Empty())
                    {
                        Debug.WriteLine($"[InternalSurfaceInspect:{_sequenceName}] 결과 영상을 읽지 못했습니다: {result.ResultImageRef}");
                        return new InspectionRunResult(null, null, null, null, passed);
                    }

                    //2026-11-28 변경: 서버가 만든 JPG를 다시 압축하지 않고 그대로 복사해서 저장 (REF_result.jpg / RGN_result.jpg)
                    SaveInternalResultFile(result.ResultImageRef, "REF_result", passed);
                    SaveInternalResultFile(result.ResultImageRgn, "RGN_result", passed);
                    InspectionRunResult run = new InspectionRunResult(null, null, null, LoadSurfaceDisplay(overlay), passed);
                    Debug.WriteLine($"[InternalSurfaceInspect:{_sequenceName}] 표시/저장={sw.ElapsedMilliseconds}ms");
                    return run;
                }
            }
        }

        //2026-11-28 추가: 내경 결과 영상(REF / RGN)을 스텝 폴더에 복사 (고정 이름 + 서버 파일 확장자(jpg), 재검사하면 덮어씀)
        private void SaveInternalResultFile(string source, string baseName, bool passed)
        {
            if (string.IsNullOrEmpty(source) || !File.Exists(source) ||
                string.IsNullOrWhiteSpace(SurfaceSaveDirectory) || !ShouldSaveSurfaceResult(passed))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(SurfaceSaveDirectory);
                File.Copy(source, Path.Combine(SurfaceSaveDirectory, baseName + Path.GetExtension(source)), true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[InternalSurfaceInspect] " + baseName + " 저장 오류: " + ex.Message);
            }
        }

        //2026-11-24 추가: 표면 검사 결과(crop 영역 또는 전체 영역)를 원본 전체 크기 밝기 영상 위에 덮어쓴다.
        private static Mat BuildSurfaceComposite(ImageCollection images, int rgIndex, string resultPng)
        {
            ImageFormat intensity;
            if (!File.Exists(resultPng) || !images.TryGetImage(rgIndex, out intensity) || intensity == null)
            {
                return null;
            }

            Mat composite = new Mat();
            using (Mat source = intensity.ToMat())
            {
                if (source.Empty())
                {
                    composite.Dispose();
                    return null;
                }

                if (source.Channels() == 1)
                {
                    Cv2.CvtColor(source, composite, ColorConversionCodes.GRAY2BGR);
                }
                else
                {
                    source.CopyTo(composite);
                }
            }

            using (Mat result = Cv2.ImRead(resultPng, ImreadModes.Color))
            {
                if (result.Empty())
                {
                    composite.Dispose();
                    return null;
                }

                OpenCvSharp.Rect crop = ReadSurfaceCrop(composite.Width, composite.Height);
                if (result.Width == composite.Width && result.Height == composite.Height)
                {
                    result.CopyTo(composite);
                }
                else if (result.Width == crop.Width && result.Height == crop.Height)
                {
                    using (Mat target = new Mat(composite, crop))
                    {
                        result.CopyTo(target);
                    }
                }
                else
                {
                    Debug.WriteLine($"[SurfaceInspect] 결과 크기({result.Width}x{result.Height})가 원본/Crop 크기와 맞지 않습니다.");
                    composite.Dispose();
                    return null;
                }
            }

            return composite;
        }

        //2026-11-24 추가: 표면 검사 설정(SurfaceInspect_v3.ini)의 Crop 영역을 읽는다. 설정이 없거나 꺼져 있으면 전체 영역.
        private static OpenCvSharp.Rect ReadSurfaceCrop(int fullWidth, int fullHeight)
        {
            var whole = new OpenCvSharp.Rect(0, 0, fullWidth, fullHeight);
            string iniPath = Path.Combine(Path.GetDirectoryName(SurfaceInspectService.ExePath) ?? string.Empty, "SurfaceInspect_v3.ini");
            if (!File.Exists(iniPath))
            {
                return whole;
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(iniPath))
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    values[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }

            string enabled;
            if (!values.TryGetValue("Crop.Enabled", out enabled) ||
                !string.Equals(enabled, "True", StringComparison.OrdinalIgnoreCase))
            {
                return whole;
            }

            int x, y, w, h;
            if (!TryReadIni(values, "Crop.X", out x) || !TryReadIni(values, "Crop.Y", out y) ||
                !TryReadIni(values, "Crop.Width", out w) || !TryReadIni(values, "Crop.Height", out h))
            {
                return whole;
            }

            if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > fullWidth || y + h > fullHeight)
            {
                return whole;
            }

            return new OpenCvSharp.Rect(x, y, w, h);
        }

        private static bool TryReadIni(Dictionary<string, string> values, string key, out int value)
        {
            value = 0;
            string text;
            return values.TryGetValue(key, out text) && int.TryParse(text, out value);
        }

        //2026-11-24 추가: 결과 이미지를 스텝 폴더에 저장. 파일 이름은 고정(RG2_result.png)이라 재검사하면 덮어쓴다 (폴더 용량이 늘지 않음).
        //2026-11-28 변경: 결과 이미지는 JPG(품질 95)로 저장한다. 파일 이름을 받는다 (표면 검사 RG2_result.jpg)
        private void SaveSurfaceResult(Mat composite, bool passed, string fileName = "RG2_result.jpg")
        {
            if (string.IsNullOrWhiteSpace(SurfaceSaveDirectory) || !ShouldSaveSurfaceResult(passed))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(SurfaceSaveDirectory);
                string path = Path.Combine(
                    SurfaceSaveDirectory,
                    fileName);
                if (!Cv2.ImWrite(path, composite, new ImageEncodingParam(ImwriteFlags.JpegQuality, SurfaceInspectService.ResultJpegQuality)))
                {
                    Debug.WriteLine("[SurfaceInspect] 결과 이미지 저장 실패: " + path);
                }
            }
            catch (Exception ex)
            {
                // 저장 실패가 검사 결과를 막지 않도록 로그만 남긴다
                Debug.WriteLine("[SurfaceInspect] 결과 이미지 저장 오류: " + ex.Message);
            }
        }

        private bool ShouldSaveSurfaceResult(bool passed)
        {
            switch (SurfaceSaveMode)
            {
                case ImageSaveMode.All:
                    return true;
                case ImageSaveMode.OkOnly:
                    return passed;
                case ImageSaveMode.NgOnly:
                    return !passed;
                default:
                    return false;
            }
        }

        //2026-11-25 변경: 디스플레이에는 결과 합성 이미지 한 장만 넘긴다 (촬영 이미지 썸네일은 표시하지 않음)
        //  한 장이면 화면 아래 썸네일 줄이 숨겨져서 결과 이미지가 더 크게 보인다. (복사본이라 원본은 바로 해제해도 됨)
        private static IReadOnlyList<ImageFormat> LoadSurfaceDisplay(Mat composite)
        {
            if (composite == null || composite.Empty())
            {
                return null;
            }

            using (var collection = new ImageCollection())
            {
                //2026-11-24 수정: ImageCollection 인덱스는 1 이상이어야 함 (0이면 ArgumentOutOfRangeException)
                collection.Add(1, composite, "SURFACE_RESULT");
                ImageFormat image;
                if (!collection.TryGetImage(1, out image) || image == null)
                {
                    return null;
                }

                var result = new ImageFormat(image, true);
                result.ResultName = "SURFACE_RESULT";
                return new List<ImageFormat> { result }.AsReadOnly();
            }
        }

        private static void SaveSurfaceImage(ImageCollection images, int index, string path)
        {
            ImageFormat image;
            if (!images.TryGetImage(index, out image) || image == null || image.array == null || image.array.Length == 0)
            {
                throw new InvalidOperationException("표면 검사 영상이 비어 있습니다: " + path);
            }

            using (Mat mat = image.ToMat())
            {
                if (!Cv2.ImWrite(path, mat))
                {
                    throw new IOException("표면 검사 영상 저장에 실패했습니다: " + path);
                }
            }
        }

        private DSDMProcessing GetProcess(ResolvedProcessPath processPath)
        {
            string key = App.GetProcessKey(_sequenceName, processPath);
            if (!_dicProcesses.TryGetValue(key, out DSDMProcessing process) || process == null)
            {
                throw new InvalidOperationException(
                    $"Process '{key}'가 App.dicProcesses에 로드되지 않았습니다.");
            }

            _processes.Add(key, process);
            return process;
        }

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(InspectionManager));
            }
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            RunOnStaThread(() =>
            {
                if (_isDisposed)
                {
                    return true;
                }

                _isDisposed = true;
                _toolBlock = null;

                ClearAll(_maskResult);
                ClearAll(_holeResult);
                ClearAll(_maskDisplay);
                ClearAll(_holeDisplay);
                ClearAll(_globalResult);
                ClearAll(_globalDisplay);
                ClearAll(_localResult);
                ClearAll(_localDisplay);

                try
                {
                    ClearProcessReferences();
                }
                finally
                {
                    _inputImage?.Dispose();
                    _inputImage = null;
                }

                return true;
            });
        }

        private void ClearProcessReferences()
        {
            _maskProcess = null;
            _holeProcess = null;
            _localProcess.Clear();
            _globalProcess.Clear();
            _processes.Clear();

        }

        private sealed class ImageFormatReferenceComparer : IEqualityComparer<ImageFormat>
        {
            public static readonly ImageFormatReferenceComparer Instance =
                new ImageFormatReferenceComparer();

            public bool Equals(ImageFormat left, ImageFormat right)
            {
                return ReferenceEquals(left, right);
            }

            public int GetHashCode(ImageFormat image)
            {
                return RuntimeHelpers.GetHashCode(image);
            }
        }

    }

    public sealed class InspectionRunResult
    {
        public IReadOnlyList<ImageFormat> MaskImages { get; }
        public IReadOnlyList<InspectionProcessPairResult> ProcessPairs { get; }
        public IReadOnlyList<ImageFormat> FinalImages { get; }
        public IReadOnlyList<ImageFormat> DisplayImages { get; }
        public bool IsPassed { get; }

        public ICogRecord Record { get; }

        internal InspectionRunResult(
            IReadOnlyList<ImageFormat> maskImages,
            IReadOnlyList<InspectionProcessPairResult> processPairs,
            IReadOnlyList<ImageFormat> finalImages,
            IReadOnlyList<ImageFormat> displayImages,
            bool isPassed)
        {
            MaskImages = maskImages;
            ProcessPairs = processPairs;
            FinalImages = finalImages;
            DisplayImages = displayImages;
            IsPassed = isPassed;
        }

        internal InspectionRunResult(ICogRecord record, bool isPassed)
        {
            Record = record;
            IsPassed = isPassed;
        }
    }

    public sealed class InspectionProcessPairResult
    {
        public int ProcessIndex { get; }
        public string LocalPath { get; }
        public IReadOnlyList<ImageFormat> LocalImages { get; }

        internal InspectionProcessPairResult(
            int processIndex,
            string localPath,
            IReadOnlyList<ImageFormat> localImages)
        {
            ProcessIndex = processIndex;
            LocalPath = localPath;
            LocalImages = localImages;
        }
    }

    public sealed class SelectedProcessInspectionResult
    {
        public ProcessPathGroup Group { get; }
        public int ProcessIndex { get; }
        public string ProcessPath { get; }
        public IReadOnlyList<ImageFormat> Images { get; }
        public ICogRecord Record { get; }

        internal SelectedProcessInspectionResult(
            ProcessPathGroup group,
            int processIndex,
            string processPath,
            IReadOnlyList<ImageFormat> images)
        {
            Group = group;
            ProcessIndex = processIndex;
            ProcessPath = processPath;
            Images = images;
        }

        internal SelectedProcessInspectionResult(ICogRecord record)
        {
            Group = ProcessPathGroup.Global;
            ProcessIndex = 0;
            ProcessPath = string.Empty;
            Images = null;
            Record = record;
        }
    }
}
