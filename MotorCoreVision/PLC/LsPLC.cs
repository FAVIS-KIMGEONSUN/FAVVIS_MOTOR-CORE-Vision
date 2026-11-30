using System;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using XGCommLib;
using XGCommLibDemo;

namespace FAVIS
{
    public sealed class LsPLC : PlcController, ITickable
    {
        private readonly object _communicationSync = new object();
        //2026-11-30 변경: readonly 제거 - 재연결은 새 소켓으로 잠금 밖에서 연결한 뒤 성공하면 바꿔 끼운다
        //  (_client는 항상 _communicationSync 잠금 안에서만 읽고 쓴다)
        private XGCommSocket _client = new XGCommSocket();
        private volatile bool _stopRequested;   //2026-11-30 추가: 종료 중 재연결 결과를 버리기 위함

        //2026-11-23 추가: 통신 실패 후 자동 재연결 간격 (원래는 재연결 없음)
        private const int ReconnectIntervalMs = 2000;
        private readonly System.Diagnostics.Stopwatch _reconnectWatch = new System.Diagnostics.Stopwatch();

        /// <summary>
        /// 연결 상태가 바뀔 때 호출된다(true=연결, false=끊김). TickThread 또는 호출한 스레드에서 발생한다.
        /// </summary>
        public event Action<bool, string> ConnectionChanged; //2026-11-23 추가: 끊김/재연결 로그용 이벤트

        public override bool PlcAlive => GetBit(InputWord, _configuration.PlcAliveBit);
        public override bool Reset => GetBit(InputWord, _configuration.PlcResetBit);
        public override bool Trigger => GetBit(InputWord, _configuration.PlcTriggerBit);

        public override bool PcAlive => GetBit(OutputWord, _configuration.PcAliveBit);
        public override bool Ready
        {
            get => GetBit(OutputWord, _configuration.PcReadyBit);
            set
            {
                lock (_sync)
                {
                    _ready = value;
                }
                WriteOutputWord();
            }
        }

        public override bool Busy
        {
            get => GetBit(OutputWord, _configuration.PcBusyBit);
            set
            {
                lock (_sync)
                {
                    _busy = value;
                }
                WriteOutputWord();
            }
        }

        public override bool Ok
        {
            get => GetBit(OutputWord, _configuration.PcOkBit);
            set
            {
                lock (_sync)
                {
                    _ok = value;
                }
                WriteOutputWord();
            }
        }

        public override bool Ng
        {
            get => GetBit(OutputWord, _configuration.PcNgBit);
            set
            {
                lock (_sync)
                {
                    _ng = value;
                }
                WriteOutputWord();
            }
        }

        public override bool Complete
        {
            get => GetBit(OutputWord, _configuration.PcCompleteBit);
            set
            {
                lock (_sync)
                {
                    _complete = value;
                }

                if (value)
                {
                    WriteRejectWord();
                }

                WriteOutputWord();
            }
        }

        public override bool Grab
        {
            get => GetBit(OutputWord, _configuration.PcGrabBit);
            set
            {
                lock (_sync)
                {
                    _grab = value;
                }
                WriteOutputWord();
            }
        }

        protected override bool InternalStart()
        {
            _stopRequested = false;   //2026-11-30 추가
            //2026-11-30 추가: PLC 포트가 응답하지 않으면 LS 드라이버 Connect를 부르지 않는다 (시작 시 약 20초 대기 방지)
            if (!IsPortReachable(_configuration.IpAddress, _configuration.Port))
            {
                return false;
            }

            lock (_communicationSync)
            {
                bool connected = _client.Connect(
                    _configuration.IpAddress,
                    _configuration.Port) == (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS;
                return connected;
            }
        }

        protected override void InternalStop()
        {
            _stopRequested = true;   //2026-11-30 추가
            lock (_communicationSync)
            {
                _client.Disconnect();
            }
        }

        //2026-11-23 변경: 끊긴 상태면 Scan/Alive 대신 재연결 시도 (원래: Scan(); TogglePcAlive(); 만 실행)
        public void Tick()
        {
            if (!Connected)
            {
                TryReconnect();
                return;
            }

            Scan();
            TogglePcAlive();
        }

        //2026-11-23 추가: 자동 재연결 (끊긴 뒤 Alive가 영구히 멈추던 문제 수정)
        /// <summary>
        /// 통신이 한 번 실패하면 끊김으로 처리되고 원래는 다시 연결하지 않았다.
        /// 끊긴 동안 ReconnectIntervalMs마다 다시 연결하고, 연결되면 현재 출력 비트를 다시 써서 복구한다.
        /// </summary>
        private void TryReconnect()
        {
            PlcConfig configuration = _configuration;
            if (configuration == null)
            {
                return;
            }

            if (_reconnectWatch.IsRunning && _reconnectWatch.ElapsedMilliseconds < ReconnectIntervalMs)
            {
                return;
            }

            _reconnectWatch.Restart();

            //2026-11-30 추가: 먼저 일반 TCP로 PLC 포트가 응답하는지 1초 안에 확인한다.
            //  응답이 없으면 LS 드라이버 Connect(응답 없는 PLC에 약 20초 걸림)를 아예 부르지 않는다.
            //  LS 드라이버는 COM 개체라 다른 스레드에서 불러도 실제로는 화면(UI) 스레드에서 실행될 수 있어,
            //  잠금을 피해도 재연결 시도마다 화면이 멈출 수 있었다.
            if (!IsPortReachable(configuration.IpAddress, configuration.Port))
            {
                return;
            }

            //2026-11-30 변경: 재연결을 통신 잠금 밖에서 새 소켓으로 시도한다.
            //  원래는 잠금을 잡은 채 기존 소켓을 Disconnect/Connect 했다. PLC가 응답이 없으면 Connect가 약 20초 걸리고,
            //  그동안 화면(UI 스레드)의 PLC 쓰기(AUTO/STOP/결과 전송)가 잠금을 기다리느라 화면 전체가 멈췄다.
            //  이제 연결 시도 중에는 잠금을 잡지 않고, 연결에 성공했을 때만 잠깐 잠금을 잡아 소켓을 바꿔 끼운다.
            var candidate = new XGCommSocket();
            bool connected;
            try
            {
                connected = candidate.Connect(
                    configuration.IpAddress,
                    configuration.Port) == (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS;
            }
            catch
            {
                connected = false;
            }

            if (!connected || _stopRequested)
            {
                try
                {
                    candidate.Disconnect();
                }
                catch
                {
                    // 연결되지 않은 소켓이면 무시한다.
                }

                return;
            }

            XGCommSocket previous;
            lock (_communicationSync)
            {
                previous = _client;
                _client = candidate;
            }

            try
            {
                previous.Disconnect();
            }
            catch
            {
                // 이미 끊긴 소켓이면 무시한다.
            }

            lock (_sync)
            {
                _connected = true;
                _pcAlive = true;
            }

            _reconnectWatch.Reset();
            ConnectionChanged?.Invoke(true, $"PLC 재연결 성공 ({configuration.IpAddress}:{configuration.Port})");

            // 끊기기 전의 Ready/Busy/OK/NG/Complete 상태를 다시 내보낸다.
            WriteOutputWord();
            Scan();
        }

        public override bool WriteWord(string address, int value)
        {
            if (!TryParseAddress(address, out char deviceType, out long offset))
            {
                return false;
            }

            //2026-11-30 추가: 끊긴 동안에는 드라이버에 쓰지 않는다 (LS 드라이버는 끊긴 상태에서 쓰기 한 번에 약 20초 걸림 → 화면 멈춤)
            if (!Connected)
            {
                return false;
            }

            lock (_communicationSync)
            {
                uint result = _client.WriteDataWord(
                    deviceType,
                    offset,
                    1,
                    false,
                    new[] { (ushort)value });
                if (result != (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS)
                {
                    SetDisconnected();
                    return false;
                }
            }

            return true;
        }

        public override void Dispose()
        {
            Stop();
        }

        protected override void WriteOutputWord()
        {
            PlcConfig configuration = _configuration;
            if (configuration == null)
            {
                return;
            }

            bool pcAlive;
            bool ready;
            bool busy;
            bool grab;
            bool complete;
            bool ok;
            bool ng;
            lock (_sync)
            {
                pcAlive = _pcAlive;
                ready = _ready;
                busy = _busy;
                grab = _grab;
                complete = _complete;
                ok = _ok;
                ng = _ng;
            }

            int value = (pcAlive ? 1 << _configuration.PcAliveBit : 0) |
                        (ready ? 1 << _configuration.PcReadyBit : 0) |
                        (busy ? 1 << _configuration.PcBusyBit : 0) |
                        (grab ? 1 << _configuration.PcGrabBit : 0) |
                        (ok ? 1 << _configuration.PcOkBit : 0) |
                        (ng ? 1 << _configuration.PcNgBit : 0) |
                        (complete ? 1 << _configuration.PcCompleteBit : 0);
            if (!TryParseAddress(configuration.PcAddress, out char deviceType, out long offset))
            {
                return;
            }

            //2026-11-30 추가: 끊긴 동안에는 드라이버에 쓰지 않고 값만 보관한다.
            //  (LS 드라이버는 끊긴 상태에서 쓰기 한 번에 약 20초 걸려 AUTO/STOP/결과 전송 때 화면이 멈췄음)
            //  재연결에 성공하면 TryReconnect가 WriteOutputWord()로 현재 비트를 다시 쓴다.
            if (!Connected)
            {
                lock (_sync)
                {
                    OutputWord = value;
                }

                return;
            }

            lock (_communicationSync)
            {
                uint result = _client.WriteDataWord(
                    deviceType,
                    offset,
                    1,
                    false,
                    new[] { (ushort)value });
                if (result != (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS)
                {
                    SetDisconnected();
                    return;
                }
            }

            lock (_sync)
            {
                OutputWord = value;
            }
        }

        protected override void WritePlcWord()
        {
            PlcConfig configuration = _configuration;
            if (configuration == null)
            {
                return;
            }

            int plcWord;
            bool trigger;
            bool reset;
            lock (_sync)
            {
                plcWord = InputWord;
                trigger = _trigger;
                reset = _reset;
            }

            int value = SetBit(plcWord, _configuration.PlcResetBit, reset);
            value = SetBit(value, _configuration.PlcTriggerBit, trigger);

            if (!WriteWord(configuration.PlcAddress, value))
            {
                return;
            }

            lock (_sync)
            {
                InputWord = value;
            }
        }

        private bool GetBit(int word, int bit)
        {
            if (bit < 0 || bit > 15 || _configuration == null)
            {
                return false;
            }

            return word >= 0 && (word & (1 << bit)) != 0;
        }

        private void Scan()
        {
            PlcConfig configuration = _configuration;
            if (!Connected || configuration == null)
            {
                return;
            }

            int plcWord = ReadWord(configuration.PlcAddress);
            int pcWord = ReadWord(configuration.PcAddress);
            int modelNo = ReadWord(configuration.ModelNoAddress);
            int stepNo = ReadWord(configuration.StepNoAddress);
            string serialNo = ReadString(configuration.SerialNoAddress);
            if (modelNo < 0 && stepNo < 0)
            {
                return;
            }

            lock (_sync)
            {
                if (plcWord >= 0)
                {
                    InputWord = plcWord;
                }
                if (pcWord >= 0)
                {
                    OutputWord = pcWord;
                }
                if (modelNo >= 0)
                {
                    _input.ModelNo = modelNo;
                }
                if (stepNo >= 0)
                {
                    _input.StepNo = stepNo;
                }
                _input.SerialNo = serialNo;
            }
        }

        public override int ReadInput()
        {
            Scan();
            return _input.ModelNo;
        }

        private int ReadWord(string address)
        {
            if (!TryParseAddress(address, out char deviceType, out long offset))
            {
                return -1;
            }

            ushort[] values = new ushort[1];
            lock (_communicationSync)
            {
                uint result = _client.ReadDataWord(deviceType, offset, 1, false, values);
                if (result != (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS)
                {
                    SetDisconnected();
                    return -1;
                }
            }

            return values[0];
        }

        private string ReadString(string address)
        {
            if (!TryParseAddress(address, out char deviceType, out long offset))
            {
                return "EMPTY";
            }

            ushort[] values = new ushort[20];
            lock (_communicationSync)
            {
                uint result = _client.ReadDataWord(deviceType, offset, 20, false, values);
                if (result != (uint)XGCOMM_FUNC_RESULT.RT_XGCOMM_SUCCESS)
                {
                    SetDisconnected();
                    return "EMPTY";
                }
            }

            byte[] bytes = new byte[40];
            for (int i = 0; i < values.Length; i++)
            {
                int index = i * 2;
                ushort word = values[i];
                bytes[index + 0] = (byte)(word & 0xFF);
                bytes[index + 1] = (byte)((word >> 8) & 0xFF);
            }

            return Encoding.ASCII.GetString(bytes).Trim();
        }

        private void WriteRejectWord()
        {
            PlcConfig configuration = _configuration;
            if (configuration == null ||
                string.IsNullOrWhiteSpace(configuration.RejectAddress))
            {
                return;
            }

            bool ng;
            lock (_sync)
            {
                ng = _ng;
            }

            WriteWord(configuration.RejectAddress, ng ? 1 : 0);
        }

        private void TogglePcAlive()
        {
            bool connected;
            lock (_sync)
            {
                connected = _connected;
                if (connected)
                {
                    _pcAlive = !_pcAlive;
                }
            }

            if (connected)
            {
                WriteOutputWord();
            }
        }

        //2026-11-23 변경: 끊길 때 입력값(트리거) 초기화, 재연결 타이머 시작, 끊김 이벤트 발생 추가
        private void SetDisconnected([System.Runtime.CompilerServices.CallerMemberName] string source = null)
        {
            bool wasConnected;
            lock (_sync)
            {
                wasConnected = _connected;
                _connected = false;
                _pcAlive = false;
                // 끊기기 직전의 트리거/리셋 값이 남아 있으면 끊긴 동안 트리거로 오인할 수 있어 지운다.
                InputWord = 0;
            }

            _reconnectWatch.Restart();
            if (wasConnected)
            {
                ConnectionChanged?.Invoke(false, $"PLC 통신 실패({source}) -> 연결 끊김. {ReconnectIntervalMs}ms마다 재연결합니다.");
            }
        }

        //2026-11-30 추가: PLC 포트 응답 확인 (일반 TCP 연결을 짧게 열었다 닫는다)
        private const int PortProbeTimeoutMs = 1000;

        private static bool IsPortReachable(string ipAddress, int port)
        {
            if (string.IsNullOrWhiteSpace(ipAddress) || port <= 0)
            {
                return false;
            }

            try
            {
                using (var probe = new System.Net.Sockets.TcpClient())
                {
                    System.Threading.Tasks.Task connectTask = probe.ConnectAsync(ipAddress, port);
                    if (!connectTask.Wait(PortProbeTimeoutMs))
                    {
                        return false;
                    }

                    return probe.Connected;
                }
            }
            catch
            {
                return false;
            }
        }

        private static int SetBit(int word, int bit, bool value)
        {
            return value ? word | (1 << bit) : word & ~(1 << bit);
        }

        private static bool TryParseAddress(string address, out char deviceType, out long offset)
        {
            deviceType = '\0';
            offset = 0;
            if (string.IsNullOrWhiteSpace(address))
            {
                return false;
            }

            Match match = Regex.Match(address.Trim().ToUpperInvariant(), @"^%?([A-Z]+)(\d+)$");
            if (!match.Success || !long.TryParse(match.Groups[2].Value, out offset))
            {
                return false;
            }

            string device = match.Groups[1].Value;
            if (device.Length > 1 &&
                (device.EndsWith("X", StringComparison.Ordinal) ||
                 device.EndsWith("B", StringComparison.Ordinal) ||
                 device.EndsWith("W", StringComparison.Ordinal)))
            {
                device = device.Substring(0, device.Length - 1);
            }

            if (device.Length != 1)
            {
                return false;
            }

            deviceType = device[0];
            return true;
        }
    }
}
