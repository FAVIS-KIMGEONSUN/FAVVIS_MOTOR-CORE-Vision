//2026-11-28 추가: 내경 검사 프로그램(InternalSurfaceInspect) 연동 - 외부 표면 검사(SurfaceInspectService)와 같은 방식
//  사용법(내경 검사 연동하기\InternalsurfaceInspect - server-cl.txt) 순서대로
//    1) 프로그램 시작 시 : StartAsync()  → InternalSurfaceInspect.exe --server 를 숨겨서 띄우고 예열이 끝날 때까지 대기
//    2) 검사할 때        : InspectAsync(REF, RGN, 결과 영상, 결과 csv)  (상면/하면은 Surface 설정값)
//    3) 프로그램 종료 시 : Stop()        → 서버 종료
//  InternalSurfaceInspect 폴더(exe, ini, OpenCV dll)는 C:\Inspect\InternalSurfaceInspect\ 에 둔다.
using InternalSurfaceInspect.Client;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FAVIS
{
    public static class InternalSurfaceInspectService
    {
        /// <summary>InternalSurfaceInspect.exe 경로 (사용법 txt 2번 위치)</summary>
        public const string DefaultExePath = @"C:\Inspect\InternalSurfaceInspect\InternalSurfaceInspect.exe";

        /// <summary>서버 첫 실행 예열이 느린 PC 대비 (사용법 txt는 30초, 표면 검사와 같이 넉넉히 60초)</summary>
        public const int StartTimeoutMs = 60000;

        private static readonly object SyncRoot = new object();
        private static InternalSurfaceInspectClient _client;

        public static string ExePath { get; private set; } = DefaultExePath;

        /// <summary>내경 검사 PC 이름 (#65A, #65C = SIDE + UV, #65B = 내경)</summary>
        public const string InternalPcName = "65B";

        private static bool? _isInternalPc;

        /// <summary>
        /// 이 PC가 내경 검사 PC인지 (Config\inspection.json 의 PcName 에 "65B"가 들어 있으면 내경 PC).
        /// 내경 PC에서는 VisionPro(vpp)가 아닌 시퀀스(STEP #1 - TOP, STEP #2 - BOTTOM)를 모두 내경 검사로 판정한다.
        /// </summary>
        public static bool IsInternalPc
        {
            get
            {
                if (_isInternalPc == null)
                {
                    _isInternalPc = ReadPcName().IndexOf(InternalPcName, StringComparison.OrdinalIgnoreCase) >= 0;
                }

                return _isInternalPc.Value;
            }
        }

        private static string ReadPcName()
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "inspection.json");
                if (File.Exists(path))
                {
                    InspectionConfig config = InspectionConfigManager.Deserialize(File.ReadAllText(path, System.Text.Encoding.UTF8));
                    return config?.PcName ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[InternalSurfaceInspect] PC 이름을 읽지 못했습니다: " + ex.Message);
            }

            return string.Empty;
        }

        /// <summary>
        /// 내경 검사 시퀀스인지 판단한다. PC 이름으로만 정한다: 내경 PC(#65B)면 VisionPro(vpp)가 아닌 시퀀스는 모두 내경 검사,
        /// 다른 PC(#65A, #65C)는 기존 SIDE(외부 표면 검사). 시퀀스 이름은 보지 않는다.
        /// </summary>
        public static bool IsInternalSequenceName(string sequenceName)
        {
            return IsInternalPc;
        }

        // 상면/하면 검사 구분. 설정 화면에서 바꾸면 Config\internal_surface.txt 에 보관해 재실행해도 유지된다.
        //  기본값 Default = 자동: 시퀀스 이름에 TOP이면 상면, BOTTOM이면 하면 (둘 다 없으면 서버 ini의 GarnishSurface)
        private static InspectSurface _surface = LoadSurface();

        public static InspectSurface Surface
        {
            get { return _surface; }
            set
            {
                _surface = value;
                SaveSurface(value);
            }
        }

        public static string SurfaceName(InspectSurface surface)
        {
            switch (surface)
            {
                case InspectSurface.Top: return "상면";
                case InspectSurface.Bottom: return "하면";
                default: return "자동(시퀀스 이름)";
            }
        }

        private static string SurfaceSettingPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Config", "internal_surface.txt"); }
        }

        private static InspectSurface LoadSurface()
        {
            try
            {
                string path = SurfaceSettingPath;
                if (File.Exists(path))
                {
                    string text = File.ReadAllText(path).Trim();
                    if (string.Equals(text, "top", StringComparison.OrdinalIgnoreCase)) return InspectSurface.Top;
                    if (string.Equals(text, "bottom", StringComparison.OrdinalIgnoreCase)) return InspectSurface.Bottom;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[InternalSurfaceInspect] 상면/하면 설정을 읽지 못했습니다: " + ex.Message);
            }

            return InspectSurface.Default;
        }

        private static void SaveSurface(InspectSurface surface)
        {
            try
            {
                string path = SurfaceSettingPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, surface == InspectSurface.Top ? "top" : surface == InspectSurface.Bottom ? "bottom" : "default");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[InternalSurfaceInspect] 상면/하면 설정을 저장하지 못했습니다: " + ex.Message);
            }
        }

        /// <summary>서버가 떠서 검사 요청을 받을 수 있는지 (StartAsync 성공 여부)</summary>
        public static bool IsReady { get; private set; }

        /// <summary>마지막 시작 실패 내용 (성공하면 null)</summary>
        public static string LastError { get; private set; }

        /// <summary>
        /// 검사 서버를 띄우고 예열이 끝날 때까지 기다린다 (작업 스레드에서 실행, 화면은 멈추지 않음).
        /// 이미 떠 있으면 그대로 쓴다. 실패해도 예외를 던지지 않고 false + LastError 로 알린다.
        /// </summary>
        public static Task<bool> StartAsync(string exePath = null)
        {
            return Task.Run(() => Start(exePath));
        }

        public static bool Start(string exePath = null)
        {
            lock (SyncRoot)
            {
                ExePath = string.IsNullOrWhiteSpace(exePath) ? DefaultExePath : exePath;
                IsReady = false;
                LastError = null;
                try
                {
                    if (_client == null)
                    {
                        _client = new InternalSurfaceInspectClient(ExePath)
                        {
                            StartTimeoutMs = StartTimeoutMs
                        };
                    }

                    if (!File.Exists(ExePath))
                    {
                        LastError = "InternalSurfaceInspect.exe 를 찾을 수 없습니다.\n" + ExePath +
                                    "\n\n내경 검사 연동하기\\InternalSurfaceInspect 폴더를 C:\\Inspect\\InternalSurfaceInspect\\ 로 복사하세요.";
                        return false;
                    }

                    IsReady = _client.StartServer();
                    if (!IsReady)
                    {
                        LastError = BuildStartFailureMessage();
                    }
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    IsReady = false;
                }

                Debug.WriteLine("[InternalSurfaceInspect] 서버 시작 " + (IsReady ? "성공" : "실패: " + LastError));
                return IsReady;
            }
        }

        /// <summary>
        /// REF / RGN 영상 한 쌍을 검사한다 (상면/하면 = Surface 설정값). 결과 영상과 csv 를 만든다.
        /// 서버가 꺼져 있으면 다시 띄우고 한 번 더 시도한다.
        /// </summary>
        public static Task<InspectResult> InspectAsync(string refImage, string rgnImage, string resultImage, string resultCsv, string sequenceName = null)
        {
            InternalSurfaceInspectClient client;
            lock (SyncRoot)
            {
                if (_client == null)
                {
                    _client = new InternalSurfaceInspectClient(ExePath) { StartTimeoutMs = StartTimeoutMs };
                }

                client = _client;
            }

            InspectSurface surface = ResolveSurface(sequenceName);
            // 서버가 꺼진 뒤 첫 검사가 접속 대기(15초)만큼 늦어지지 않도록 먼저 짧게 확인하고 바로 다시 띄운다 (표면 검사와 동일)
            return Task.Run(() =>
            {
                EnsureServerReady(client);
                return client.Inspect(refImage, rgnImage, resultImage, resultCsv, surface);
            });
        }

        /// <summary>
        /// 이번 검사에 보낼 면. 설정이 상면/하면이면 그 값, 자동이면 시퀀스 이름으로 정한다
        /// (STEP #1 - TOP → 상면, STEP #2 - BOTTOM → 하면, 둘 다 없으면 Default = 서버 ini).
        /// </summary>
        public static InspectSurface ResolveSurface(string sequenceName)
        {
            InspectSurface setting = Surface;
            if (setting != InspectSurface.Default || string.IsNullOrEmpty(sequenceName))
            {
                return setting;
            }

            if (sequenceName.IndexOf("BOTTOM", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sequenceName.IndexOf("하면", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return InspectSurface.Bottom;
            }

            if (sequenceName.IndexOf("TOP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sequenceName.IndexOf("상면", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return InspectSurface.Top;
            }

            return InspectSurface.Default;
        }

        // PING이 안 되면 서버를 다시 띄우고 예열이 끝날 때까지 기다린다.
        //  실패해도 예외를 던지지 않는다 → Inspect가 한 번 더 시도하고 결과(Error)로 알린다.
        private static void EnsureServerReady(InternalSurfaceInspectClient client)
        {
            try
            {
                if (client.IsServerReady(300))
                {
                    return;
                }

                var sw = Stopwatch.StartNew();
                bool ready = client.StartServer();
                lock (SyncRoot)
                {
                    IsReady = ready;
                    LastError = ready ? null : BuildStartFailureMessage();
                }

                Debug.WriteLine($"[InternalSurfaceInspect] 서버가 응답하지 않아 다시 시작: {(ready ? "성공" : "실패")}, {sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[InternalSurfaceInspect] 서버 재시작 오류: " + ex.Message);
            }
        }

        // 내경 검사 설정 화면(GUI) 열기 - 옵션 없이 실행하면 설정/ROI 편집 화면이 뜬다 (사용법 txt 4) 단독으로 실행시)
        public static Process OpenSettingsEditor()
        {
            if (!File.Exists(ExePath))
            {
                throw new FileNotFoundException("InternalSurfaceInspect.exe 를 찾을 수 없습니다.", ExePath);
            }

            return Process.Start(new ProcessStartInfo
            {
                FileName = ExePath,
                WorkingDirectory = Path.GetDirectoryName(ExePath),
                UseShellExecute = true
            });
        }

        // 설정 화면에서 바꿀 수 있는 파일(설정 ini)의 내용. 서버는 시작할 때 설정을 읽으므로, 바뀌었으면 서버를 다시 시작한다.
        public static string GetSettingsStamp()
        {
            string dir = Path.GetDirectoryName(ExePath) ?? string.Empty;
            if (!Directory.Exists(dir))
            {
                return string.Empty;
            }

            var stamp = new System.Text.StringBuilder();
            foreach (string file in Directory.EnumerateFiles(dir, "*.ini").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                stamp.Append(Path.GetFileName(file)).Append('=').Append(File.ReadAllText(file)).Append('\n');
            }

            return stamp.ToString();
        }

        // 새 설정 적용을 위해 검사 서버를 다시 시작한다 (작업 스레드에서 실행)
        public static Task<bool> RestartAsync()
        {
            return Task.Run(() =>
            {
                Stop();
                return Start(ExePath);
            });
        }

        /// <summary>프로그램 종료 시 검사 서버를 끈다.</summary>
        public static void Stop()
        {
            lock (SyncRoot)
            {
                try
                {
                    // 서버 프로세스가 없으면 종료 요청을 보내지 않는다
                    // (없는 서버에 STOP을 보내면 접속 대기 시간(15초)만큼 프로그램 종료가 늦어짐)
                    bool running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExePath)).Length > 0;
                    if (running)
                    {
                        _client?.Dispose();   // StopServerOnDispose = true (기본) → 서버 종료
                    }
                }
                finally
                {
                    _client = null;
                    IsReady = false;
                }
            }
        }

        /// <summary>사용법 txt의 시작 실패 진단 메시지: 파이프 이름, 실행 중인 서버 수, 최근 서버 로그 5줄</summary>
        private static string BuildStartFailureMessage()
        {
            string dir = Path.GetDirectoryName(ExePath) ?? string.Empty;
            string log = Path.Combine(dir, "InternalSurfaceInspect_server.log");
            int procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExePath)).Length;
            string tail;
            try
            {
                tail = File.Exists(log)
                    ? string.Join("\n", File.ReadAllLines(log).Reverse().Take(5).Reverse())
                    : "(로그 파일 없음)";
            }
            catch (Exception ex)
            {
                tail = "(로그를 읽지 못함: " + ex.Message + ")";
            }

            return $"클라이언트 파이프 이름: {InternalSurfaceInspectClient.PipeName}\n" +
                   $"실행 중인 서버 프로세스 수: {procs}\n최근 서버 로그:\n{tail}";
        }
    }
}
