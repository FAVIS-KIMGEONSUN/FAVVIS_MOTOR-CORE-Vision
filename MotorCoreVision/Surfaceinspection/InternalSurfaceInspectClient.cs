//2026-11-28 추가: 내경 검사 프로그램(InternalSurfaceInspect) 클라이언트
//  내경 검사 연동하기\InternalsurfaceInspect - server-cl.txt 의 사용법을 기존 SurfaceInspectClient 와 같은 방식으로 구현.
//  (안내서가 말하는 InternalSurfaceInspectClient.cs 원본이 없어 SurfaceInspectClient.cs 를 기준으로 작성)
//
// 사용 순서
//   1) 프로그램 시작 시   : client = new InternalSurfaceInspectClient(@"C:\Inspect\InternalSurfaceInspect\InternalSurfaceInspect.exe");  client.StartServer();
//   2) 부품마다          : InspectResult r = client.Inspect(REF영상, RGN영상, 결과영상, 결과.csv, InspectSurface.Top);   // r.Judge = OK / NG / Error
//   3) 프로그램 종료 시   : client.StopServer();  (또는 client.Dispose())
//
// 통신 (서버 exe 문자열 기준): 파이프 "InternalSurfaceInspect.Inspect.v1", 한 줄 요청/응답 (UTF-8, 탭 구분)
//   PING                                           → "1\tpong"
//   INSPECT\t<REF>\t<RGN>\t<결과영상>\t<결과.csv>[\t<TOP|BOTTOM>]  (요청은 탭 5개 또는 6개, 검사면은 대문자만)  → "<1=OK|2=NG|0=오류>\t<메시지>"
//   STOP
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace InternalSurfaceInspect.Client
{
    /// <summary>검사 판정. 정수값은 InternalSurfaceInspect.exe 명령줄 모드의 종료 코드와 같다.</summary>
    public enum InspectJudge
    {
        Error = 0,   // 실행 오류 (영상 없음, 설정 오류, 서버 연결 실패, 시간 초과 등)
        OK = 1,      // 결함 없음
        NG = 2       // 결함 있음
    }

    /// <summary>상면 / 하면 검사 구분 (Default = 서버 ini 의 GarnishSurface 값을 따름)</summary>
    public enum InspectSurface
    {
        Default = 0,
        Top = 1,
        Bottom = 2
    }

    /// <summary>검사 한 번의 결과</summary>
    public sealed class InspectResult
    {
        /// <summary>판정 (OK / NG / Error)</summary>
        public InspectJudge Judge { get; internal set; }
        /// <summary>판정의 정수값 (1 = OK, 2 = NG, 0 = 오류)</summary>
        public int Code { get { return (int)Judge; } }
        /// <summary>서버가 보낸 요약 (예: "NG: 결함 1개, 412ms") 또는 오류 내용</summary>
        public string Message { get; internal set; }
        /// <summary>요청부터 응답까지 걸린 시간 (ms, 호출 쪽 측정)</summary>
        public long ElapsedMs { get; internal set; }
        /// <summary>결과 영상: REF 영상 위 오버레이 (서버 ini ResultFormat 에 따라 png 또는 jpg, 실제 만들어진 파일)</summary>
        public string ResultImageRef { get; internal set; }
        /// <summary>결과 영상: RGN(깊이) 영상 위 오버레이 (서버가 만든 "&lt;REF결과&gt;_RGN" 파일, 없으면 null)</summary>
        public string ResultImageRgn { get; set; }
        /// <summary>결과 CSV (판정/결함 수/파일/시간 + 결함 목록)</summary>
        public string ResultCsv { get; internal set; }

        public override string ToString()
        {
            return Judge + " (" + Code + ") " + Message + " [" + ElapsedMs + "ms]";
        }
    }

    /// <summary>
    /// InternalSurfaceInspect(내경) 상주 검사 서버 클라이언트.
    /// 요청은 한 번에 하나씩 처리된다 (여러 스레드에서 불러도 안전: 내부에서 순서대로 보냄).
    /// </summary>
    public sealed class InternalSurfaceInspectClient : IDisposable
    {
        /// <summary>서버와 약속한 파이프 이름 (InternalSurfaceInspect 버전과 함께 바뀔 수 있음)</summary>
        public const string PipeName = "InternalSurfaceInspect.Inspect.v1";

        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private readonly object _lock = new object();
        private bool _disposed;

        /// <summary>InternalSurfaceInspect.exe 의 전체 경로. 설정(ini, 정렬 기준, 기준 모델)은 이 실행 파일이 있는 폴더의 것을 쓴다.</summary>
        public string InspectExePath { get; private set; }

        /// <summary>서버 접속 대기 시간 (ms). 서버는 항상 접속을 받으므로 이 시간 안에 접속이 안 되면 '서버 없음' 으로 본다. 기본 15초</summary>
        public int ConnectTimeoutMs { get; set; } = 15000;

        /// <summary>검사 응답 대기 시간 (ms). 앞 요청이 끝나기를 기다리는 시간 + 이번 검사 시간을 포함. 기본 3초</summary>
        public int RequestTimeoutMs { get; set; } = 15000;

        /// <summary>서버 시작 후 예열(설정 로드 + 예열 검사)이 끝날 때까지 기다리는 최대 시간 (ms). 기본 30초</summary>
        public int StartTimeoutMs { get; set; } = 30000;

        /// <summary>검사 요청 때 서버가 꺼져 있거나 죽었으면 다시 띄우고 한 번 더 시도. 기본 true</summary>
        public bool AutoRestart { get; set; } = true;

        /// <summary>Dispose 때 서버를 종료할지. 기본 true (이 프로그램이 서버를 관리). 여러 프로그램이 서버를 같이 쓰면 false</summary>
        public bool StopServerOnDispose { get; set; } = true;

        /// <summary>
        /// 서버를 띄우는 방식을 바꿀 때만 지정 (보통은 비워 둠).
        /// 기본: InternalSurfaceInspect.exe --server 를 ShellExecute 로 숨겨서 실행 (호출 프로그램의 핸들을 물려주지 않음).
        /// </summary>
        public Func<ProcessStartInfo> ServerStartInfoFactory { get; set; }

        /// <param name="inspectExePath">InternalSurfaceInspect.exe 경로 (상대 경로면 현재 폴더 기준으로 바꿈)</param>
        public InternalSurfaceInspectClient(string inspectExePath)
        {
            if (string.IsNullOrWhiteSpace(inspectExePath)) throw new ArgumentNullException("inspectExePath");
            InspectExePath = Path.GetFullPath(inspectExePath);
        }

        // ============================================================
        // 1) 서버 시작
        // ============================================================

        /// <summary>
        /// 검사 서버가 요청을 받을 수 있는 상태인지 확인 (PING). 서버가 다른 요청을 처리 중이면 그동안은 false 일 수 있다.
        /// </summary>
        public bool IsServerReady(int timeoutMs = 500)
        {
            string r = Send("PING", timeoutMs, 3000);
            return r != null && r.StartsWith("1", StringComparison.Ordinal);
        }

        /// <summary>
        /// 검사 서버를 올리고, 요청을 받을 준비(예열)가 끝날 때까지 기다린다.
        /// 이미 떠 있으면(이전 실행에서 남았거나 다른 프로그램이 띄움) 새로 띄우지 않고 그대로 쓴다.
        /// </summary>
        /// <returns>준비되면 true, StartTimeoutMs 안에 준비되지 않으면 false</returns>
        public bool StartServer()
        {
            lock (_lock)
            {
                if (IsServerReady(300)) return true;

                if (ServerStartInfoFactory == null && !File.Exists(InspectExePath))
                    throw new FileNotFoundException("InternalSurfaceInspect.exe 를 찾을 수 없습니다.", InspectExePath);

                ProcessStartInfo psi = ServerStartInfoFactory != null
                    ? ServerStartInfoFactory()
                    : new ProcessStartInfo(InspectExePath, "--server")
                    {
                        UseShellExecute = true,                     // 핸들을 물려주지 않음 (호출 프로그램의 출력 읽기가 멈추지 않게)
                        WindowStyle = ProcessWindowStyle.Hidden,
                        WorkingDirectory = Path.GetDirectoryName(InspectExePath)
                    };
                using (Process.Start(psi)) { }

                // 서버는 예열이 끝난 뒤에 파이프를 연다 → PING 이 성공하면 준비 완료
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < StartTimeoutMs)
                {
                    if (IsServerReady(500)) return true;
                    Thread.Sleep(100);
                }
                return false;
            }
        }

        // ============================================================
        // 2) 검사 요청
        // ============================================================

        /// <summary>
        /// REF / RGN 한 쌍을 검사한다. 결과 영상(REF 오버레이, RGN 오버레이)과 CSV 를 지정한 위치에 만든다.
        /// 예외를 던지지 않고 결과의 Judge = Error 와 Message 로 오류를 알린다.
        /// </summary>
        /// <param name="refImage">밝기 영상 (REF, 예: 1_REF)</param>
        /// <param name="rgnImage">깊이 영상 (RGN, 예: 9_RGN)</param>
        /// <param name="resultImage">결과 영상 (REF 오버레이). 서버 설정에 따라 확장자가 png/jpg 로 바뀔 수 있다</param>
        /// <param name="resultCsv">결과 CSV</param>
        /// <param name="surface">상면(Top) / 하면(Bottom) / 서버 설정(Default)</param>
        public InspectResult Inspect(string refImage, string rgnImage, string resultImage, string resultCsv, InspectSurface surface = InspectSurface.Default)
        {
            var sw = Stopwatch.StartNew();
            var res = new InspectResult();
            try
            {
                // 서버의 작업 폴더가 다르므로 모두 절대 경로로 보낸다
                string refPath = Path.GetFullPath(refImage);
                string rgnPath = Path.GetFullPath(rgnImage);
                string img = Path.GetFullPath(resultImage);
                string csv = Path.GetFullPath(resultCsv);
                res.ResultCsv = csv;
                string request = "INSPECT\t" + refPath + "\t" + rgnPath + "\t" + img + "\t" + csv;
                //2026-11-28 수정: 서버는 6번째 값을 대소문자 구분해서 "TOP" / "BOTTOM"만 받는다 (소문자면 "알 수 없는 요청")
                if (surface == InspectSurface.Top) request += "\tTOP";
                else if (surface == InspectSurface.Bottom) request += "\tBOTTOM";

                string resp;
                lock (_lock)
                {
                    resp = Send(request, ConnectTimeoutMs, RequestTimeoutMs);
                    if (resp == null && AutoRestart && !IsServerReady(500) && StartServer())
                        resp = Send(request, ConnectTimeoutMs, RequestTimeoutMs);   // 서버가 없었으면 다시 올리고 한 번 더
                }

                if (resp == null)
                {
                    res.Judge = InspectJudge.Error;
                    res.Message = "검사 서버에 접속할 수 없거나 응답 대기 시간(" + RequestTimeoutMs + "ms)을 넘었습니다. 서버 로그(InternalSurfaceInspect_server.log)를 확인하세요.";
                }
                else
                {
                    int tab = resp.IndexOf('\t');
                    int code;
                    if (!int.TryParse(tab < 0 ? resp : resp.Substring(0, tab), out code) || code < 0 || code > 2) code = 0;
                    res.Judge = (InspectJudge)code;
                    res.Message = tab < 0 ? "" : resp.Substring(tab + 1);
                }

                // 서버가 실제로 만든 결과 영상 찾기 (ini ResultFormat = Png/Jpg 에 따라 확장자가 다를 수 있음)
                res.ResultImageRef = FindExisting(img, Path.ChangeExtension(img, ".png"), Path.ChangeExtension(img, ".jpg"));
                string dir = Path.GetDirectoryName(img) ?? string.Empty;
                string baseName = Path.GetFileNameWithoutExtension(img);
                res.ResultImageRgn = FindExisting(
                    Path.Combine(dir, baseName + "_RGN.png"), Path.Combine(dir, baseName + "_RGN.jpg"),
                    Path.Combine(dir, baseName + "RGN.jpg"), Path.Combine(dir, baseName + "_IN2.jpg"));
            }
            catch (Exception ex)
            {
                res.Judge = InspectJudge.Error;
                res.Message = ex.Message;
            }
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }

        private static string FindExisting(params string[] candidates)
        {
            foreach (string path in candidates)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
            }
            return null;
        }

        /// <summary>Inspect 를 작업 스레드에서 실행 (WinForms/WPF 화면이 멈추지 않게)</summary>
        public Task<InspectResult> InspectAsync(string refImage, string rgnImage, string resultImage, string resultCsv, InspectSurface surface = InspectSurface.Default)
        {
            return Task.Run(() => Inspect(refImage, rgnImage, resultImage, resultCsv, surface));
        }

        // ============================================================
        // 3) 서버 종료
        // ============================================================

        /// <summary>
        /// 검사 서버를 종료한다. 처리 중인 요청이 있으면 그 요청이 끝난 뒤 종료된다.
        /// </summary>
        /// <returns>서버가 꺼졌으면(원래 없었던 경우 포함) true</returns>
        public bool StopServer(int timeoutMs = 10000)
        {
            lock (_lock)
            {
                string r = Send("STOP", ConnectTimeoutMs, timeoutMs);
                if (r == null) return !IsServerReady(300);          // 원래 없었음
                // 서버가 파이프를 닫고 끝날 때까지 확인
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000)
                {
                    if (!IsServerReady(200)) return true;
                    Thread.Sleep(100);
                }
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (StopServerOnDispose)
            {
                try { StopServer(); } catch (Exception) { }
            }
        }

        // ============================================================
        // 통신: 한 줄 보내고 한 줄 받기 (UTF-8). 실패/시간 초과면 null
        // ============================================================
        private static string Send(string line, int connectTimeoutMs, int replyTimeoutMs)
        {
            // 접속은 됐는데 응답 없이 끊기는 경우(서버가 직전 연결을 정리하던 순간 등)는 짧게 다시 시도.
            // 같은 요청을 다시 보내도 결과 파일을 덮어쓸 뿐이라 안전하다.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                NamedPipeClientStream c = Connect(connectTimeoutMs);
                if (c == null) return null;                          // 서버 없음
                try
                {
                    using (c)
                    {
                        var w = new StreamWriter(c, Utf8) { AutoFlush = true };
                        var r = new StreamReader(c, Utf8);
                        w.WriteLine(line);
                        Task<string> t = r.ReadLineAsync();           // 응답이 오지 않는 경우를 대비해 시간 제한
                        if (!t.Wait(replyTimeoutMs)) return null;     // 응답 시간 초과
                        if (t.Result != null) return t.Result;
                    }
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
                catch (AggregateException) { }
                Thread.Sleep(50);
            }
            return null;
        }

        /// <summary>
        /// 서버 파이프에 접속. 서버는 요청 하나를 마치면 파이프를 닫고 다음 요청용 파이프를 새로 여는데,
        /// 그 짧은 순간에는 '파이프 없음' 오류가 날 수 있으므로 제한 시간 안에서 다시 시도한다.
        /// </summary>
        /// <returns>접속된 스트림, 제한 시간 안에 못 하면 null</returns>
        private static NamedPipeClientStream Connect(int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                int remain = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remain <= 0) return null;
                var c = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                try
                {
                    c.Connect(Math.Min(remain, 1000));
                    return c;
                }
                catch (TimeoutException) { c.Dispose(); }                          // 서버가 처리 중 → 계속 기다림
                catch (IOException) { c.Dispose(); Thread.Sleep(20); }             // 순간적으로 파이프 없음 → 잠시 후 다시
                catch (UnauthorizedAccessException) { c.Dispose(); return null; }  // 권한 없음 (다른 계정의 서버)
            }
        }
    }
}
