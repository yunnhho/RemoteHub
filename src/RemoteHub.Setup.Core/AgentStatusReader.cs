using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace RemoteHub.Setup.Core
{
    /// <summary>Reads the status.json the Agent writes after each connection attempt (RemoteHub.Agent.Service.AgentStatus).</summary>
    public static class AgentStatusReader
    {
        public const string Connected = "connected";
        public const string InvalidCode = "invalid_code";
        public const string CertMismatch = "cert_mismatch";
        public const string Unreachable = "unreachable";
        public const string Revoked = "revoked";
        public const string HardwareConflict = "hardware_conflict";
        /// <summary>Not written by the Agent: its service is not running, so status.json says nothing about now.</summary>
        public const string ServiceStopped = "service_stopped";

        /// <summary>The server refused this PC: only a new enrollment code helps.</summary>
        public static bool NeedsNewCode(string state)
        {
            return state == InvalidCode || state == Revoked || state == HardwareConflict;
        }

        /// <summary>Null when missing, unreadable or older than <paramref name="sinceUtc"/> (a result of an earlier attempt).</summary>
        public static string TryRead(string path, DateTime sinceUtc)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var d = SetupJson.Parse(File.ReadAllText(path, Encoding.UTF8));
                DateTime at;
                if (!DateTime.TryParse(SetupJson.GetString(d, "at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at)) return null;
                var state = SetupJson.GetString(d, "state");
                return at.ToUniversalTime() < sinceUtc || state.Length == 0 ? null : state;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return null; // being replaced right now: the caller polls
            }
        }

        public static string Describe(string state)
        {
            switch (state)
            {
                case Connected: return "서버에 연결되었습니다.";
                case InvalidCode: return "등록 코드가 틀렸거나, 만료되었거나, 이미 사용되었습니다. 본사에서 새 코드를 받아 입력하세요.";
                case ServiceStopped: return "Agent 서비스가 실행 중이 아닙니다. PC를 다시 시작한 뒤 확인하세요.";
                case CertMismatch: return "서버 인증서가 설치 정보와 다릅니다. 본사에서 최신 setup.json을 받아 이 설치 폴더에 넣고 설치 프로그램을 다시 실행하세요.";
                case Unreachable: return "서버에 연결하지 못했습니다. 네트워크를 확인하세요. Agent는 계속 다시 시도합니다.";
                case Revoked: return "이 PC의 인증이 폐기되었습니다. 본사에서 새 등록 코드를 받아 입력하세요.";
                case HardwareConflict: return "다른 PC에서 복제된 설치로 보입니다. 본사에서 새 등록 코드를 받아 입력하세요.";
                case null: return "Agent가 아직 결과를 알리지 않았습니다. 잠시 뒤 다시 확인하세요.";
                default: return "Agent에 오류가 있습니다. 본사에 로그 파일을 보내 주세요.";
            }
        }
    }
}
