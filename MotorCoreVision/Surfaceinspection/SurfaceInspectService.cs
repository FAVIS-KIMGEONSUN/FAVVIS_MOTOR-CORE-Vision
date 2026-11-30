//2026-11-24 추가: 외부 표면 검사 프로그램(SurfaceInspect) 연동
//  사용법(외부 검사 프로그램 연동\사용법.txt) 순서대로
//    1) 프로그램 시작 시 : StartAsync()  → SurfaceInspect.exe --server 를 숨겨서 띄우고 예열이 끝날 때까지 대기
//    2) 검사할 때        : InspectAsync(밝기 영상 _RG2, 깊이 영상 _IN2, 결과 png, 결과 csv)
//    3) 프로그램 종료 시 : Stop()        → 서버 종료
//  SurfaceInspect 폴더(exe, ini, 기준 모델, OpenCV dll)는 C:\Inspect\SurfaceInspect\ 에 둔다.
using SurfaceInspect.Client;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FAVIS
{
    public static class SurfaceInspectService
    {
        /// <summary>SurfaceInspect.exe 경로 (사용법.txt 1번 위치)</summary>
        public const string DefaultExePath = @"C:\Inspect\SurfaceInspect\SurfaceInspect.exe";

        /// <summary>서버 첫 실행 예열이 느린 PC 대비 (사용법.txt 값)</summary>
        public const int StartTimeoutMs = 60000;

        private static readonly object SyncRoot = new object();
        private static SurfaceInspectClient _client;

        public static string ExePath { get; private set; } = DefaultExePath;

        //2026-11-28 변경: 입력 영상 저장 형식 선택(BMP/PNG 라디오 버튼)을 없애고 BMP로 고정한다.
        //  BMP는 무손실이라 검사 결과에 영향이 없고 저장이 가장 빠르다 (JPG는 손실 압축이라 깊이 영상 값이 바뀌어 검사에 쓰지 않음).
        //  (SIDE 표면 검사, 내경 검사 둘 다 이 값을 쓴다)
        /// <summary>입력 영상 파일 확장자 (BMP 고정)</summary>
        public const string InputExtension = ".bmp";

        /// <summary>결과 영상 저장 JPG 품질 (내경 검사 프로그램 ini 기본값 95와 같게)</summary>
        public const int ResultJpegQuality = 95;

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
                        _client = new SurfaceInspectClient(ExePath)
                        {
                            StartTimeoutMs = StartTimeoutMs
                        };
                    }

                    if (!File.Exists(ExePath))
                    {
                        LastError = "SurfaceInspect.exe 를 찾을 수 없습니다.\n" + ExePath +
                                    "\n\n외부 검사 프로그램 연동\\SurfaceInspect 폴더를 C:\\Inspect\\SurfaceInspect\\ 로 복사하세요.";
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

                Debug.WriteLine("[SurfaceInspect] 서버 시작 " + (IsReady ? "성공" : "실패: " + LastError));
                return IsReady;
            }
        }

        /// <summary>
        /// 밝기(_RG2) / 깊이(_IN2) 영상 한 쌍을 검사한다. 결과 png(깊이 오버레이는 이름 + "_IN2.png")와 csv 를 만든다.
        /// 서버가 꺼져 있으면 클라이언트가 다시 띄우고 한 번 더 시도한다(AutoRestart).
        /// </summary>
        public static Task<InspectResult> InspectAsync(string intensityImage, string depthImage, string resultPng, string resultCsv)
        {
            SurfaceInspectClient client;
            lock (SyncRoot)
            {
                if (_client == null)
                {
                    _client = new SurfaceInspectClient(ExePath) { StartTimeoutMs = StartTimeoutMs };
                }

                client = _client;
            }

            //2026-11-24 변경: 검사 전에 서버가 살아 있는지 먼저 짧게(0.3초) 확인하고, 없으면 바로 다시 띄운다.
            //  (클라이언트의 자동 재시작은 접속 대기 15초가 지나야 '서버 없음'으로 판단해서
            //   서버가 꺼진 뒤 첫 검사가 약 18초 걸렸음)
            return Task.Run(() =>
            {
                EnsureServerReady(client);
                return client.Inspect(intensityImage, depthImage, resultPng, resultCsv);
            });
        }

        //2026-11-24 추가: PING이 안 되면 서버를 다시 띄우고 예열이 끝날 때까지 기다린다.
        //  실패해도 예외를 던지지 않는다 → Inspect가 한 번 더 시도하고 결과(Error)로 알린다.
        private static void EnsureServerReady(SurfaceInspectClient client)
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

                Debug.WriteLine($"[SurfaceInspect] 서버가 응답하지 않아 다시 시작: {(ready ? "성공" : "실패")}, {sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[SurfaceInspect] 서버 재시작 오류: " + ex.Message);
            }
        }

        //2026-11-24 추가: 표면 검사 설정 화면(GUI) 열기 - 옵션 없이 실행하면 설정/학습/ROI 편집 화면이 뜬다
        //  (사용법.txt '서버 기능 없이 단독으로 불러 편집기처럼 쓸 경우')
        public static Process OpenSettingsEditor()
        {
            if (!File.Exists(ExePath))
            {
                throw new FileNotFoundException("SurfaceInspect.exe 를 찾을 수 없습니다.", ExePath);
            }

            return Process.Start(new ProcessStartInfo
            {
                FileName = ExePath,
                WorkingDirectory = Path.GetDirectoryName(ExePath),
                UseShellExecute = true
            });
        }

        //2026-11-24 추가: 설정 화면에서 바꿀 수 있는 파일(설정 ini, 기준 모델, 정렬 기준)의 상태.
        //  서버는 시작할 때 설정을 읽으므로, 이 값이 바뀌었으면 서버를 다시 시작해야 새 설정이 적용된다.
        //  설정 창은 닫힐 때 ini를 같은 내용으로 다시 쓰므로, ini는 수정 시각이 아니라 내용으로 비교한다.
        //  (기준 모델/정렬 기준 영상은 크기가 커서 크기 + 수정 시각으로 비교)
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

            foreach (string pattern in new[] { "*.model", "align_ref*" })
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(file);
                    stamp.Append(info.Name).Append('|').Append(info.Length).Append('|')
                         .Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
            }

            return stamp.ToString();
        }

        //2026-11-24 추가: 새 설정 적용을 위해 검사 서버를 다시 시작한다 (작업 스레드에서 실행)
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

        /// <summary>사용법.txt의 시작 실패 진단 메시지: 파이프 이름, 실행 중인 서버 수, 최근 서버 로그 5줄</summary>
        private static string BuildStartFailureMessage()
        {
            string dir = Path.GetDirectoryName(ExePath) ?? string.Empty;
            string log = Path.Combine(dir, "SurfaceInspect_server.log");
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

            return $"클라이언트 파이프 이름: {SurfaceInspectClient.PipeName}\n" +
                   $"실행 중인 서버 프로세스 수: {procs}\n최근 서버 로그:\n{tail}";
        }
    }
}
