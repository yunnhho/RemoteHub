# RemoteHub

이지리모트를 대체하는 3티어 원격제어 프로그램 (Agent · Server · Console). 요구사항은 `RemoteHub PRD.md`, 구현 계약은 `docs/DESIGN.md`.

| 프로젝트 | 대상 | 역할 |
| --- | --- | --- |
| `src/RemoteHub.Protocol` | netstandard2.0 | Protobuf 메시지, TLS 1.2 WebSocket 클라이언트, 인증서 pinning |
| `src/RemoteHub.Server` | net10.0 | ASP.NET Core: 인증·관리 API, Presence, Relay, 감사 로그 |
| `src/RemoteHub.Agent.Service` | net48 | Windows 서비스 (`RemoteHubAgent`) |
| `src/RemoteHub.Agent.Helper` | net48 | 사용자 세션: 캡처·인코딩, 입력, 클립보드, 배너 |
| `src/RemoteHub.Agent.Setup` | WiX v5 | MSI (솔루션 빌드에서 제외, 따로 빌드) |
| `src/RemoteHub.Console` | net10.0-windows | WPF 관리자 프로그램 |
| `src/RemoteHub.Setup.Server`, `.Setup.Agent`, `.Setup.Core` | net35 WinForms | 서버·클라이언트 setup 프로그램 |

## 빌드·테스트

```powershell
dotnet build RemoteHub.sln
dotnet test RemoteHub.sln          # Server/E2E 테스트는 .\SQLEXPRESS(Windows 인증)에 임시 DB를 만들고 지움
```

## 개발 환경 실행

```powershell
# 1) 개발용 TLS 인증서 (secrets/ 는 git 제외)
pwsh tools/dev-cert.ps1 -Password <pfx 비밀번호>     # 출력된 PIN을 Console/Agent에 사용
# 2) 서버 (설정·user-secrets: src/RemoteHub.Server/README.md)
dotnet run --project src/RemoteHub.Server             # https://localhost:8443
# 3) 콘솔
dotnet run --project src/RemoteHub.Console            # 접속할 서버는 console.json에서 읽음 (아래)
```

**Console 서버 설정:** 로그인 화면에는 아이디·비밀번호만 있습니다. 접속할 서버는 `%APPDATA%\RemoteHub\console.json`에 적고, Console을 설치하는 PC마다 이 파일을 함께 배포하세요. 파일이 없으면 `https://localhost:8443`에 접속합니다. `certPin`을 비우면 시스템 신뢰 검증을 씁니다.

```json
{ "serverUrl": "https://hub:443", "certPin": "<인증서 SHA-256 지문>" }
```

**가상 테스트 환경:** `pwsh tools/devsim.ps1` 한 번으로 서버·Console과 함께 테스트 계정 `tester`, 고객사 3곳, 가짜 PC 20대, 이 PC의 실제 Agent(콘솔 모드)를 띄웁니다. 로그인 정보는 DevSim 창에 나옵니다. 옵션: `-NoBuild` `-Reset` `-NoAgent` `-NoConsole` (`tools/DevSim/Program.cs` 머리말 참고). 개발 DB `RemoteHub_Dev`에만 씁니다.

## setup 프로그램

```powershell
pwsh tools/build-setup.ps1 -Prereqs <폴더>     # dist\Server, dist\Agent 생성
pwsh tools/build-setup.ps1 -WithoutPrereqs     # .NET 4.8·SQL Server Express가 이미 있는 PC용 작은 빌드
```

`-Prereqs` 폴더에는 Microsoft에서 받은 오프라인 설치 파일 `ndp48-x86-x64-allos-enu.exe`와 `SQLEXPR*.exe`(x64)를 둡니다. 스크립트가 Microsoft 서명을 확인합니다.

1. **서버 PC**: `dist\Server` 폴더를 복사해 `RemoteHubServerSetup.exe`를 실행합니다. 끝나면 `setup.json`과 `console.json`을 저장합니다. 다시 실행하면 DB를 백업하고 업데이트합니다.
2. **관리자 PC**: `console.json`을 `%APPDATA%\RemoteHub`에 넣고 Console 폴더를 복사해 실행합니다.
3. **현장 PC**: `dist\Agent` 폴더에 `setup.json`을 넣어 통째로 배포합니다. 담당자는 `RemoteHubAgentSetup.exe`를 실행해 등록 코드만 입력합니다.

서버는 Windows 서비스 `RemoteHubServer`(계정 `NT SERVICE\RemoteHubServer`)로 실행되고, 설정과 인증서는 `%ProgramData%\RemoteHub Server`에 있습니다. setup 로그는 `%ProgramFiles%\RemoteHub Setup\logs`에 있습니다.

**새 버전을 배포하기 전 VM 확인:** Windows 7 SP1 x86·x64(4.8 없음 → 설치 → 재부팅 후 재개), Windows 10·11, Windows Server. 각각 정상 설치, 틀린 등록 코드 → 새 코드 입력, 서버 차단 시 안내, 서버 PC 재부팅 후 자동 시작, 서버 setup 재실행(업데이트)을 확인합니다.

## Agent 설치 (MSI 직접 실행)

```powershell
dotnet build src/RemoteHub.Agent.Setup -c Release -p:Platform=x64   # x86도 동일
msiexec /i RemoteHubAgent-x64.msi /qn SERVER_URL=https://hub:443 CERT_PIN=<sha256> ENROLL_CODE=<등록 코드>
msiexec /x RemoteHubAgent-x64.msi /qn UNINSTALL_PASSWORD=<보호 비밀번호>    # 앱 제거 화면에는 제거 버튼 없음
```

`msiexec`는 **관리자 권한으로 연 창**에서 실행하세요. 일반 창에서 제거하면 UAC를 승인하고 비밀번호가 맞아도 거부됩니다(1603). 새 MSI를 직접 실행해 업그레이드할 때도 같습니다.

**PC 이미지(복제) 주의:** Agent는 첫 접속 때 PC 하드웨어(SMBIOS UUID+BIOS 시리얼)를 장비에 고정합니다. 등록을 마친 PC의 디스크 이미지를 떠서 다른 PC에 뿌리면 두 PC가 같은 장비 토큰을 쓰게 되고, 나중에 접속한 쪽은 거부되며(409) Console 장비 목록의 ID 아래에 "복제 의심"이 표시됩니다. 이미지는 **Agent 설치 전**에 뜨거나, sysprep 후 각 PC에서 새 등록 코드로 설치하세요. 메인보드를 교체한 정상 PC는 관리 > 장비 > "하드웨어 초기화"로 다시 고정합니다.

**자동 업데이트는 64비트 PC만 지원합니다.** 릴리스에는 x64 MSI만 올리세요. 32비트 PC도 배포 대상이면 x64 MSI를 받지만 설치에 실패하고, 기존 Agent는 계속 동작합니다("배포 현황"에는 실패로 나옵니다). 32비트 PC는 별도 그룹에 넣어 배포 대상에서 빼고, 그 PC에서 새 버전의 `RemoteHubAgent-x86.msi`를 관리자 권한으로 직접 실행해 업데이트합니다. 보호 비밀번호가 설정되어 있으면 위 제거 명령으로 먼저 제거한 뒤 설치하세요(다시 등록할 필요는 없습니다).

업데이트 패키지 서명: `pwsh tools/sign-package.ps1 -Package <msi>` (개인키 `secrets/update-signing-key.xml`). 서명은 MSI의 버전과 해시를 함께 묶으므로, 출력된 버전·SHA256·서명을 그대로 Console 관리 > 릴리스에 등록하세요(버전이 다르면 서버가 거부). 같은 버전이 5번 실패하면 Agent는 다음 접속까지 그 버전을 포기합니다. 릴리스 목록의 "배포 현황"에서 몇 대가 끝났는지 보고, 릴리스를 고르면 아래에 아직 업데이트되지 않은 PC와 이유(오프라인, 실패 단계와 오류 코드)가 나옵니다. 고친 새 버전을 시범 그룹에만 올릴 때는 문제가 있던 이전 버전의 [배포 중지]도 누르세요. 누르지 않으면 나머지 PC는 이전 버전을 계속 받습니다.

## 백업과 복구

서버는 매일 02:00에 `D:\RH_Backup\<날짜-시각>` 폴더를 만들어 DB(`RemoteHub.bak`), 설정(`appsettings.json`), 서버 인증서(`hub.pfx`)를 함께 저장하고, 백업이 끝난 뒤에만 14일 지난 것을 지웁니다. 그 시각에 서버가 꺼져 있었으면 켜질 때 바로 백업합니다. 실패하면 1시간마다 다시 시도하고 이벤트 로그에 남깁니다.

- 폴더·시각·보관 일수는 `%ProgramData%\RemoteHub Server\appsettings.json`의 `Backup`(`Folder`, `Time`, `KeepDays`)입니다. `Folder`를 비우면 백업하지 않습니다. 폴더를 바꿨으면 서버 setup을 다시 실행해야 새 폴더에 접근 권한이 설정됩니다.
- **백업 폴더에는 인증서 개인키와 그 비밀번호가 들어 있습니다.** 관리자만 열 수 있게 되어 있으니, 다른 곳에 복사할 때도 접근을 제한하세요.
- 같은 PC 안의 백업이라 PC가 통째로 고장 나거나 랜섬웨어에 걸리면 함께 잃습니다. 정기적으로 다른 PC나 외장 디스크에도 복사하세요.

**새 PC에 복구:**

1. 새 PC에 D: 디스크를 준비하고 `RemoteHubServerSetup.exe`로 서버를 설치합니다(잃은 서버와 같은 버전이거나 더 새 버전). 여기서 입력한 관리자 계정은 복구하면 백업의 계정으로 바뀝니다. `setup.json`과 `console.json`은 저장할 필요가 없습니다.
2. 새 PC가 예전 서버의 주소(DNS 이름 또는 IP)를 쓰게 합니다. 주소가 같고 인증서도 함께 복구되므로 Agent와 Console은 고칠 것이 없습니다.
3. 가장 최근 백업 폴더를 새 PC에 복사하고, 관리자 PowerShell에서 실행합니다: `powershell -ExecutionPolicy Bypass -File restore-server.ps1 -Backup <백업 폴더>` (`dist\Server`와 `tools`에 있음)
4. "복구했습니다"가 나오면 Console에 예전 계정으로 로그인해 PC들이 온라인이 되는지 확인합니다.

같은 PC에서 며칠 전으로 되돌릴 때는 3번부터 합니다. 스크립트가 지금 상태를 먼저 보관하고 그 위치를 알려 줍니다. 백업 뒤에 등록한 PC와 바꾼 계정·권한은 없어지며, 그 PC들은 다시 등록해야 합니다.

## 서버 감시

`https://<서버>/health`는 로그인 없이 서버, DB, 정기 백업 상태를 알려 줍니다(정상 200, 이상 503). 서버가 아닌, 늘 켜 두는 PC에서 `monitor-server.ps1`이 1분마다 확인합니다. 3번 연속 실패하면(서버가 꺼지면 약 4분 뒤) 그 PC 화면에 Windows 알림을 띄우고 이벤트 로그(응용 프로그램, 원본 `RemoteHubMonitor`)에 남깁니다. 계속 이상하면 1시간마다 다시 알리고, 해결되면 정상 알림을 띄웁니다.

설치는 알림을 볼 사용자로 로그인한 관리자 PowerShell에서 합니다. 서버 주소는 그 PC의 `console.json`에서 읽습니다: `powershell -ExecutionPolicy Bypass -File monitor-server.ps1 -Install` (제거 `-Uninstall`, 한 번만 확인 `-Once`). 그 사용자가 로그인해 있는 동안만 동작하며, PC가 꺼지거나 절전 상태면 감시하지 않습니다.

## 운영 주의

- **서버 재시작 = 전원 재로그인.** 관리자 토큰이 메모리에만 있어 서버를 재시작하면 모든 Console이 로그인 화면으로 돌아가고(열린 창 전부 닫힘), 진행 중인 원격 세션·파일 전송이 끊깁니다. 서버 업데이트·재부팅은 야간에 공지 후 진행하세요. 자세한 내용: `docs/DESIGN.md` "서버 재시작".
- **규모 한계.** 장비 50대·Console 10개 이하, 서버 1대 기준입니다. 서버 이중화·부하분산은 지원하지 않습니다.
- **감사 기록이 안 되면 중요 동작이 멈춥니다.** DB 장애로 감사 행을 못 쓰면 세션 시작·전원·Ctrl+Alt+Del·파일 업로드/조작·관리 변경이 `audit_unavailable`로 거부됩니다. DB 상태를 먼저 확인하세요.
- **`control` 권한 = 그 PC의 관리자 권한.** 파일을 SYSTEM 권한으로 쓰고 전원을 끌 수 있으므로 꼭 필요한 사람에게만 주세요.
- **로그인은 아이디·비밀번호뿐.** 2단계 인증과 첫 로그인 비밀번호 변경이 없어 비밀번호가 유출되면 그대로 로그인됩니다. 특히 Admin은 모든 PC에서 SYSTEM 터미널을 쓸 수 있으니 길고 고유한 비밀번호를 쓰고, 서버는 사내망·VPN에서만 접근하게 하세요.
- **제어 15분 유휴 → 보기 모드.** 입력이 없으면 화면은 유지된 채 보기로 바뀌고, 뷰어의 "제어 다시 얻기"로 돌아옵니다.
- **서버 인증서 교체.** 교체 전에 `RemoteHub__AgentCertPins`에 현재·다음 지문(쉼표 구분)을 넣고 Agent들이 한 번 접속한 뒤 인증서를 바꾸세요. 아니면 모든 Agent가 연결을 거부합니다.
- **리버스 프록시 뒤에 둘 때** `RemoteHub__KnownProxies__0=<프록시 IP>`를 설정해야 감사·rate limit에 실제 접속 IP가 남습니다.
