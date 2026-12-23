using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using RemoteHub.Setup.Core;

namespace RemoteHub.Setup.Server
{
    /// <summary>Check → server details → install → deployment files. An existing install is updated and keeps its settings.</summary>
    internal sealed class ServerWizard : WizardForm
    {
        private const int MinPasswordLength = 10, MaxPasswordLength = 256;
        private readonly SetupLog _log;
        private readonly ServerInstaller _installer;
        private bool _needsSql;

        // Kept for "try again"; the password stays in memory only.
        private string _host = Environment.MachineName, _login = "admin", _ranges = "";

        public ServerWizard(string folder, SetupLog log) : base("RemoteHub 서버 설치")
        {
            _log = log;
            _installer = new ServerInstaller(folder, log);
            Shown += (s, e) => CheckPc();
        }

        private void CheckPc()
        {
            RunBusy("설치 환경을 확인하고 있습니다", "설치 파일을 검사하는 중입니다. 잠시 기다려 주세요.", report =>
            {
                _installer.VerifyPayload();
                return EnvironmentCheck.Server(PcFacts.Read());
            }, ShowCheck, ex => ShowFailure("설치를 시작할 수 없습니다", ex, CheckPc));
        }

        private void ShowCheck(CheckResult r)
        {
            if (r.Blockers.Count > 0)
            {
                var lines = new List<Control>();
                foreach (var b in r.Blockers) lines.Add(ErrorLine(b));
                ShowPage("이 PC에는 설치할 수 없습니다", "다시 확인", CheckPc, lines.ToArray());
                return;
            }
            _needsSql = r.NeedsSqlServer;
            if (ServerInstaller.IsConfigured)
            {
                _host = ""; // not stored by the server: typed again only if the deployment files are needed
                AskUpdate();
            }
            else AskDetails(null);
        }

        private void AskUpdate()
        {
            ShowPage("서버를 업데이트합니다", "업데이트", () => RunBusy("서버를 업데이트하고 있습니다", "준비하는 중입니다...", _installer.Update,
                r => ShowDone("업데이트가 끝났습니다", r, "기존 설정, 계정, 인증서를 그대로 유지했습니다."), ex => ShowFailure("업데이트하지 못했습니다", ex, CheckPc)),
                TextLine("이 PC에 RemoteHub 서버가 이미 설치되어 있습니다. 계정, 장비, 인증서, 방화벽 설정은 그대로 유지됩니다."),
                ErrorLine("모든 Console이 로그아웃되고 진행 중인 원격 접속과 파일 전송이 끊깁니다."),
                TextLine("시작 전에 데이터베이스, 설정, 인증서를 백업합니다. (기본 폴더 D:\\RH_Backup, 이름 끝이 before-update)"));
        }

        private void AskDetails(string error)
        {
            TextBox host = Input(_host, false), login = Input(_login, false), password = Input("", true), repeat = Input("", true), ranges = Input(_ranges, false);
            var license = new CheckBox { Text = "Microsoft SQL Server Express 사용 조건에 동의하고 함께 설치합니다.", AutoSize = true };
            var lines = new List<Control>
            {
                TextLine("서버 주소 (모든 PC가 접속할 DNS 이름 또는 고정 IP. 나중에 바꾸기 어렵습니다)"), host,
                TextLine("관리자 아이디"), login,
                TextLine("관리자 비밀번호 (10자 이상)"), password,
                TextLine("관리자 비밀번호 확인"), repeat,
                TextLine("접속을 허용할 IP 대역 (사내망과 VPN만, 예: 192.168.0.0/16, 10.8.0.0/24)"), ranges,
            };
            if (_needsSql) lines.Add(license);
            if (error != null) lines.Insert(0, ErrorLine(error));
            ShowPage("서버 정보를 입력하세요", "설치", () =>
            {
                _host = host.Text.Trim();
                _login = login.Text.Trim();
                _ranges = ranges.Text.Trim();
                string normalized;
                var problem = Validate(password.Text, repeat.Text, out normalized);
                if (problem == null && _needsSql && !license.Checked) problem = "SQL Server Express 사용 조건에 동의해야 설치할 수 있습니다.";
                if (problem != null) AskDetails(problem);
                else Install(new ServerInput(_host, _login, password.Text, normalized));
            }, lines.ToArray());
        }

        private string Validate(string password, string repeat, out string ranges)
        {
            ranges = null;
            var kind = Uri.CheckHostName(_host);
            if (kind == UriHostNameType.Unknown || kind == UriHostNameType.Basic || kind == UriHostNameType.IPv6) return "서버 주소는 DNS 이름이나 IPv4 주소여야 합니다.";
            if (_login.Length == 0 || _login.Length > 100) return "관리자 아이디를 입력하세요.";
            if (password.Length < MinPasswordLength || password.Length > MaxPasswordLength) return "관리자 비밀번호는 10자 이상이어야 합니다.";
            if (password != repeat) return "비밀번호가 서로 다릅니다.";
            return IpRanges.TryNormalize(_ranges, out ranges) ? null : "IP 대역이 올바르지 않습니다. 전체 공개(0.0.0.0/0)는 사용할 수 없습니다.";
        }

        private void Install(ServerInput input)
        {
            RunBusy("서버를 설치하고 있습니다", "준비하는 중입니다...", report => _installer.Install(input, _needsSql, report),
                r => ShowDone("서버 설치가 끝났습니다", r, r.AdminCreated
                    ? "관리자 계정 '" + input.AdminLogin + "'을 만들었습니다."
                    : "데이터베이스에 이미 계정이 있어 새 관리자를 만들지 않았습니다. 기존 비밀번호로 로그인하세요. 이전 설치 시도에서 만든 계정이면 그때 입력한 비밀번호입니다.\n"
                        + "예전 서버의 데이터베이스라면 인증서가 새로 만들어졌으므로 기존 Agent와 Console의 인증서 지문도 바꿔야 합니다."),
                ex => ShowFailure("설치하지 못했습니다", ex, CheckPc));
        }

        private void ShowDone(string title, ServerResult r, string message)
        {
            var host = Input(_host, false);
            ShowPage(title, "배포 파일 저장...", () => SaveFiles(host.Text.Trim(), r.CertPin), TextLine(message), r.Warning.Length == 0 ? TextLine("매일 새벽 2시에 자동으로 백업합니다. (기본 폴더 D:\\RH_Backup)") : ErrorLine(r.Warning),
                TextLine("다른 PC에 필요한 파일 2개를 저장하세요.\n· setup.json: Agent 설치 폴더에 넣어 현장에 배포\n· console.json: 관리자 PC의 %APPDATA%\\RemoteHub 폴더에 복사"),
                TextLine("파일에 적을 서버 주소"), host, TextLine("인증서 지문: " + r.CertPin));
        }

        private void SaveFiles(string host, string pin)
        {
            var kind = Uri.CheckHostName(host);
            if (kind != UriHostNameType.Dns && kind != UriHostNameType.IPv4) { Tell("서버 주소는 DNS 이름이나 IPv4 주소여야 합니다."); return; }
            using (var dialog = new FolderBrowserDialog { Description = "배포 파일을 저장할 폴더를 고르세요." })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    ServerInstaller.SaveDeploymentFiles(dialog.SelectedPath, host, pin);
                    Tell("저장했습니다.\n" + dialog.SelectedPath);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { Tell("저장하지 못했습니다. 다른 폴더를 고르세요.\n" + ex.Message); }
            }
        }

        private void Tell(string message) { MessageBox.Show(this, message, Text); }

        private void ShowFailure(string title, Exception ex, Action retry)
        {
            _log.Write(title + ": " + ex);
            ShowPage(title, "다시 시도", retry, ErrorLine(ex is SetupException ? ex.Message : "예상하지 못한 오류가 발생했습니다. (" + ex.Message + ")"), TextLine("로그: " + _log.FilePath));
        }
    }
}
