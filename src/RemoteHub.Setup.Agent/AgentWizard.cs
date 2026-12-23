using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using RemoteHub.Setup.Core;

namespace RemoteHub.Setup.Agent
{
    /// <summary>Check → .NET 4.8 → server connection → enrollment code → install → result.</summary>
    internal sealed class AgentWizard : WizardForm
    {
        private const int ConnectTimeoutMs = 8000;
        private readonly string _folder;
        private readonly SetupLog _log;
        private readonly AgentInstaller _installer;
        private SetupConfig _config;
        private PcFacts _facts;

        public AgentWizard(string folder, SetupLog log) : base("RemoteHub Agent 설치")
        {
            _folder = folder;
            _log = log;
            _installer = new AgentInstaller(folder, log);
            Shown += (s, e) => CheckPc();
        }

        private void CheckPc()
        {
            RunBusy("설치 환경을 확인하고 있습니다", "잠시 기다려 주세요.", report =>
            {
                _config = _installer.LoadConfig();
                _installer.VerifyPayload();
                _facts = PcFacts.Read();
                return EnvironmentCheck.Agent(_facts);
            }, ShowCheck, ex => ShowFailure("설치를 시작할 수 없습니다", ex, CheckPc));
        }

        private void ShowCheck(CheckResult r)
        {
            if (AgentInstaller.IsInstalled) { ShowInstalled(); return; }
            var lines = new List<Control>();
            foreach (var b in r.Blockers) lines.Add(ErrorLine(b));
            foreach (var w in r.Warnings) lines.Add(TextLine("주의: " + w, Color.DarkGoldenrod));
            if (r.Blockers.Count > 0) { ShowPage("이 PC에는 설치할 수 없습니다", "다시 확인", CheckPc, lines.ToArray()); return; }
            if (r.NeedsDotNet)
            {
                lines.Insert(0, TextLine("이 PC에는 .NET Framework 4.8이 필요합니다. 함께 들어 있는 파일로 설치합니다. 인터넷은 필요 없으며 몇 분 걸릴 수 있습니다."));
                ShowPage(".NET Framework 4.8을 설치합니다", "설치", InstallDotNet, lines.ToArray());
            }
            else if (lines.Count > 0) ShowPage("설치 전에 확인하세요", "계속", CheckServer, lines.ToArray());
            else CheckServer();
        }

        private void InstallDotNet()
        {
            RunBusy(".NET Framework 4.8을 설치하고 있습니다", "몇 분 걸릴 수 있습니다. PC를 끄지 마세요.", report =>
            {
                var reboot = _installer.InstallDotNet(!_facts.HasSha2Updates);
                if (reboot) SetupFolder.ContinueAfterReboot(_folder, Path.GetFileName(Application.ExecutablePath));
                return reboot;
            }, reboot =>
            {
                if (!reboot) { CheckPc(); return; }
                ShowPage("PC를 다시 시작하세요", null, null,
                    TextLine("작업 중인 내용을 저장하고 PC를 다시 시작하세요."),
                    TextLine("관리자 계정으로 로그인하면 설치가 이어집니다. 창이 뜨지 않으면 이 설치 프로그램을 다시 실행하세요."));
            }, ex => ShowFailure(".NET Framework 4.8을 설치하지 못했습니다", ex, CheckPc));
        }

        private void CheckServer()
        {
            RunBusy("서버 연결을 확인하고 있습니다", _config.ServerUrl, report => Reachability.Check(_config, ConnectTimeoutMs),
                error => { if (error == null) AskCode(null); else ShowConnectionProblem(error); },
                ex => ShowFailure("서버 연결을 확인하지 못했습니다", ex, CheckServer));
        }

        private void ShowConnectionProblem(string error)
        {
            _log.Write("server check: " + error);
            var proxy = Input(_config.Proxy, false);
            ShowPage("서버에 연결할 수 없습니다", "다시 확인", () =>
            {
                var changed = _config.WithProxy(proxy.Text);
                var invalid = changed.Validate();
                if (invalid != null) { ShowConnectionProblem(invalid); return; }
                _config = changed;
                CheckServer();
            }, ErrorLine(error), TextLine("서버: " + _config.ServerUrl),
            TextLine("프록시 주소 (네트워크 담당자가 알려 준 경우에만 입력, 예: http://10.0.0.1:8080)"), proxy);
        }

        private void AskCode(string error)
        {
            var code = Input("", false);
            code.Font = new Font(FontFamily.GenericMonospace, 16F);
            code.MaxLength = 30;
            var lines = new List<Control>
            {
                TextLine("서버에 연결할 수 있습니다. 본사에서 받은 등록 코드를 입력하세요."),
                TextLine("코드는 PC마다 다릅니다. 예: ABCD-EFGH-JK23"), code,
            };
            if (error != null) lines.Insert(0, ErrorLine(error));
            ShowPage("등록 코드를 입력하세요", "설치", () =>
            {
                if (EnrollCode.IsValid(code.Text)) Install(code.Text);
                else AskCode("등록 코드는 영문과 숫자 12자리입니다. 숫자 0과 1, 영문 O와 I는 쓰이지 않습니다.");
            }, lines.ToArray());
        }

        private void Install(string code)
        {
            RunBusy("설치하고 있습니다", "준비하는 중입니다...", report => _installer.InstallAndWait(_config, code, report),
                ShowResult, ex => ShowFailure("설치하지 못했습니다", ex, () => AskCode(null)));
        }

        private void ShowResult(string state)
        {
            if (state == AgentStatusReader.InvalidCode) { AskCode(AgentStatusReader.Describe(state)); return; }
            if (state != AgentStatusReader.Connected)
            {
                ShowPage("Agent는 설치됐지만 아직 연결되지 않았습니다", "다시 확인", ShowInstalled, ErrorLine(AgentStatusReader.Describe(state)), TextLine("로그: " + _log.FilePath));
                return;
            }
            SetupFolder.RemoveResumeCopyOnExit(_folder);
            ShowPage("설치가 끝났습니다", null, null, TextLine("서버에 연결되었습니다. 이 창을 닫아도 됩니다."), TextLine("PC 이름: " + Environment.MachineName));
        }

        private void ShowInstalled()
        {
            if (!AgentInstaller.IsEnrolled) { CheckServer(); return; } // installed earlier, but the code was never accepted
            var state = AgentInstaller.CurrentState();
            if (AgentStatusReader.NeedsNewCode(state))
            {
                ShowPage("이 PC를 다시 등록해야 합니다", "등록 코드 입력", CheckServer, ErrorLine(AgentStatusReader.Describe(state)));
                return;
            }
            if (state == AgentStatusReader.Connected) SetupFolder.RemoveResumeCopyOnExit(_folder);
            var lines = new List<Control>
            {
                TextLine("마지막 연결 결과: " + AgentStatusReader.Describe(state), state == AgentStatusReader.Connected ? SystemColors.ControlText : Color.Firebrick),
            };
            var change = AgentInstaller.NewServerInfo(_config, state);
            if (change != null)
            {
                // Never by itself: during a mere network failure an old setup.json would replace good settings.
                var apply = new Button { Text = "서버 정보 다시 적용", AutoSize = true, MinimumSize = new Size(180, 38), Margin = new Padding(0, 4, 0, 8) };
                apply.Click += (s, e) => BeginInvoke(new Action(() => ApplyServerInfo(change))); // later: the next page disposes this button
                lines.Add(TextLine("이 설치 폴더의 setup.json에 적힌 서버 정보가 이 PC의 설정과 다릅니다. 본사에서 새로 받은 setup.json일 때만 적용하세요. 등록은 유지됩니다."));
                lines.Add(TextLine("새 서버 주소: " + change.ServerUrl + "\n새 인증서 지문: " + change.CertPin));
                lines.Add(apply);
            }
            ShowPage("Agent가 이미 설치되어 있습니다", "다시 확인", ShowInstalled, lines.ToArray());
        }

        private void ApplyServerInfo(SetupConfig change)
        {
            RunBusy("서버 정보를 적용하고 있습니다", "서버 연결을 확인하는 중입니다. 최대 1분 30초 걸립니다...", report => _installer.ApplyServerInfo(change),
                state => ShowInstalled(), ex => ShowFailure("서버 정보를 적용하지 못했습니다", ex, ShowInstalled));
        }

        private void ShowFailure(string title, Exception ex, Action retry)
        {
            _log.Write(title + ": " + ex);
            var known = ex is SetupException || ex is InvalidDataException;
            ShowPage(title, "다시 시도", retry, ErrorLine(known ? ex.Message : "예상하지 못한 오류가 발생했습니다. (" + ex.Message + ")"), TextLine("로그: " + _log.FilePath));
        }
    }
}
