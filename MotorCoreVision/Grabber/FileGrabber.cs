using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using OpenCvSharp;

namespace FAVIS
{
    //2026-11-30 변경: 시뮬레이션 모드(--simulate 폴더)용 파일 카메라로 다시 작성 (원래는 쓰이지 않던 미완성 클래스)
    //  검사 이미지 저장 구조(저장경로\yyyy\MM\dd\제품번호\시퀀스번호\{인덱스}_{이름}.png)를 그대로 읽는다.
    //  - 지정 폴더가 제품 폴더(안에 1, 2, ... 시퀀스 번호 폴더)이면 그 제품 하나를 반복해서 쓴다.
    //  - 날짜 폴더처럼 제품 폴더가 여러 개 들어 있으면 새 제품(스텝 번호가 다시 작아질 때)마다 다음 제품으로 넘어간다.
    //  - 시퀀스 폴더 안의 이미지를 모두 한 번의 촬영 결과로 넘긴다. 파일 이름의 인덱스/이름을 그대로 살려
    //    REF/RGN, RG2/IN2 등을 실제 촬영과 같게 인식한다. 결과 이미지(*_result.*)와 화면 캡처는 건너뛴다.
    public sealed class FileGrabber : IGrabber
    {
        private static readonly string[] ImageExtensions =
        {
            ".bmp",
            ".jpg",
            ".jpeg",
            ".png",
            ".tif",
            ".tiff"
        };

        private static readonly Regex IndexedNamePattern = new Regex(@"^(\d+)_(.+)$", RegexOptions.Compiled);

        private readonly object _syncRoot = new object();
        private readonly List<string> _productFolders;
        private int _productIndex = -1;
        private int _lastSequenceIndex = int.MaxValue;
        private int _sequenceIndex;
        private CancellationTokenSource _grabCancellation = new CancellationTokenSource();

        public FileGrabber(string rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                throw new DirectoryNotFoundException("시뮬레이션 이미지 폴더를 찾을 수 없습니다: " + rootPath);
            }

            _productFolders = FindProductFolders(rootPath);
            if (_productFolders.Count == 0)
            {
                throw new InvalidOperationException(
                    "시뮬레이션 이미지 폴더에서 제품 폴더(안에 시퀀스 번호 폴더 1, 2, ...가 있는 폴더)를 찾지 못했습니다: " + rootPath);
            }
        }

        /// <summary>사용할 제품 폴더 수</summary>
        public int ProductCount => _productFolders.Count;

        /// <summary>지금 쓰고 있는 제품 폴더 (로그 표시용)</summary>
        public string CurrentProductFolder
        {
            get
            {
                lock (_syncRoot)
                {
                    return _productIndex >= 0 ? _productFolders[_productIndex] : null;
                }
            }
        }

        public void Configure(int cameraIndex, int sequenceIndex)
        {
            if (cameraIndex < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(cameraIndex));
            }

            if (sequenceIndex <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sequenceIndex));
            }

            lock (_syncRoot)
            {
                _sequenceIndex = sequenceIndex;
                _grabCancellation.Cancel();
                _grabCancellation.Dispose();
                _grabCancellation = new CancellationTokenSource();
            }
        }

        public ImageCollection Grab()
        {
            int sequenceIndex;
            string productFolder;
            CancellationToken cancellationToken;
            lock (_syncRoot)
            {
                if (_sequenceIndex <= 0)
                {
                    throw new InvalidOperationException("Grabber 설정이 완료되지 않았습니다.");
                }

                sequenceIndex = _sequenceIndex;
                cancellationToken = _grabCancellation.Token;

                // 스텝 번호가 다시 작아지거나 같으면 새 제품으로 본다
                if (_productIndex < 0 || sequenceIndex <= _lastSequenceIndex)
                {
                    _productIndex = (_productIndex + 1) % _productFolders.Count;
                }

                _lastSequenceIndex = sequenceIndex;
                productFolder = _productFolders[_productIndex];
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (SimulationFaults.ConsumeGrabFault())
            {
                throw new TimeoutException("[시뮬레이션] 카메라 촬영 실패 (오류 주입)");
            }

            string folder = Path.Combine(productFolder, sequenceIndex.ToString());
            if (!Directory.Exists(folder))
            {
                throw new InvalidOperationException(
                    $"[시뮬레이션] 시퀀스 {sequenceIndex}의 촬영 이미지 폴더가 없습니다: {folder}");
            }

            List<string> files = Directory.EnumerateFiles(folder)
                .Where(IsImageFile)
                .Where(path => !IsResultFile(path))
                .OrderBy(path => ParseIndex(path) ?? int.MaxValue)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                throw new InvalidOperationException(
                    $"[시뮬레이션] 시퀀스 {sequenceIndex}의 촬영 이미지가 없습니다: {folder}");
            }

            var images = new ImageCollection();
            var usedIndexes = new HashSet<int>();
            try
            {
                foreach (string file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string baseName = Path.GetFileNameWithoutExtension(file);
                    int? parsedIndex = ParseIndex(file);
                    string imageName = baseName;
                    int index;
                    if (parsedIndex.HasValue && parsedIndex.Value > 0 && !usedIndexes.Contains(parsedIndex.Value))
                    {
                        index = parsedIndex.Value;
                        imageName = IndexedNamePattern.Match(baseName).Groups[2].Value;
                    }
                    else
                    {
                        index = 1;
                        while (usedIndexes.Contains(index))
                        {
                            index++;
                        }
                    }

                    using (Mat image = Cv2.ImRead(file, ImreadModes.Unchanged))
                    {
                        if (image.Empty())
                        {
                            throw new InvalidOperationException("[시뮬레이션] 이미지를 읽을 수 없습니다: " + file);
                        }

                        images.Add(index, image, imageName);
                    }

                    usedIndexes.Add(index);
                }
            }
            catch
            {
                images.Dispose();
                throw;
            }

            return images;
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                _grabCancellation.Cancel();
                _grabCancellation.Dispose();
            }
        }

        public void Cancel()
        {
            lock (_syncRoot)
            {
                _grabCancellation.Cancel();
            }
        }

        /// <summary>
        /// 지정 폴더 아래에서 제품 폴더(이미지가 든 숫자 이름 하위 폴더를 가진 폴더)를 찾는다. 이름 순으로 정렬.
        /// </summary>
        public static List<string> FindProductFolders(string rootPath)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                return result;
            }

            var pending = new Queue<KeyValuePair<string, int>>();
            pending.Enqueue(new KeyValuePair<string, int>(rootPath, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<string, int> item = pending.Dequeue();
                if (IsProductFolder(item.Key))
                {
                    result.Add(item.Key);
                    continue;
                }

                if (item.Value >= 5)
                {
                    continue;
                }

                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateDirectories(item.Key).ToList();
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (string child in children)
                {
                    pending.Enqueue(new KeyValuePair<string, int>(child, item.Value + 1));
                }
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        private static bool IsProductFolder(string directory)
        {
            try
            {
                return Directory.EnumerateDirectories(directory).Any(child =>
                    int.TryParse(Path.GetFileName(child), out int number) &&
                    number > 0 &&
                    Directory.EnumerateFiles(child).Any(file => IsImageFile(file) && !IsResultFile(file)));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int? ParseIndex(string path)
        {
            Match match = IndexedNamePattern.Match(Path.GetFileNameWithoutExtension(path));
            if (match.Success && int.TryParse(match.Groups[1].Value, out int index))
            {
                return index;
            }

            return null;
        }

        private static bool IsResultFile(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            return name.IndexOf("_result", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.StartsWith("result", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("ScreenCapture", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsImageFile(string path)
        {
            string extension = Path.GetExtension(path);
            return ImageExtensions.Any(item =>
                string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
        }
    }

    //2026-11-30 추가: 시뮬레이션 모드 오류 주입 (Test 창 버튼으로 다음 1회만 실패시킨다)
    public static class SimulationFaults
    {
        private static int _grabFault;
        private static int _inspectionFault;

        public static void RequestGrabFault()
        {
            Interlocked.Exchange(ref _grabFault, 1);
        }

        public static void RequestInspectionFault()
        {
            Interlocked.Exchange(ref _inspectionFault, 1);
        }

        public static bool ConsumeGrabFault()
        {
            return App.IsSimulation && Interlocked.Exchange(ref _grabFault, 0) != 0;
        }

        public static bool ConsumeInspectionFault()
        {
            return App.IsSimulation && Interlocked.Exchange(ref _inspectionFault, 0) != 0;
        }
    }

    //2026-11-30 추가: 시뮬레이션 모드용 조명 (아무것도 하지 않음)
    public sealed class SimulationLightController : ILightController
    {
        public void On()
        {
        }

        public void Off()
        {
        }

        public void SetBrightness(int brightness)
        {
        }
    }
}
