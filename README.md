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

**Console 서버 설정:** 로그인 화면에는 아이디·비밀번호만 있습니다. 접속할 서버는 `%APPDATA%\RemoteHub\console.json`에 적고, Console을 설치하는 PC마다 이 파일을 함께 배포하세요. 파일이 없으면 `https://localhost:8443`에 접속합니다. `certPin`에는 지문을 쉼표로 구분해 여러 개 적을 수 있고, 비우면 시스템 신뢰 검증을 씁니다.

```json
{ "serverUrl": "https://hub:443", "certPin": "<인증서 SHA-256 지문>" }
```

**가상 테스트 환경:** `pwsh tools/devsim.ps1` 한 번으로 서버·Console과 함께 테스트 계정 `tester`, 고객사 3곳, 가짜 PC 20대, 이 PC의 실제 Agent(콘솔 모드)를 띄웁니다. 로그인 정보는 DevSim 창에 나옵니다. 옵션: `-NoBuild` `-Reset` `-NoAgent` `-NoConsole` (`tools/DevSim/Program.cs` 머리말 참고). 개발 DB `RemoteHub_Dev`에만 씁니다.

## setup 프로그램

```powershell
pwsh tools/build-setup.ps1 -Prereqs <폴더> -Version 1.0.9     # dist\Server, dist\Agent 생성
pwsh tools/build-setup.ps1 -WithoutPrereqs     # .NET 4.8·SQL Server Express가 이미 있는 PC용 작은 빌드
```

`-Version`은 서버와 Agent MSI를 포함해 만드는 모든 파일의 버전입니다. 빼면 `Directory.Build.props`의 버전을 씁니다. `-Prereqs` 폴더에는 Microsoft에서 받은 오프라인 설치 파일 `ndp48-x86-x64-allos-enu.exe`와 `SQLEXPR*.exe`(x64)를 둡니다. 스크립트가 Microsoft 서명을 확인합니다.

1. **서버 PC**: `dist\Server` 폴더를 복사해 `RemoteHubServerSetup.exe`를 실행합니다. 끝나면 `setup.json`과 `console.json`을 저장합니다. 새 버전의 setup을 실행하면 백업한 뒤 업데이트합니다. **되돌릴 수 있도록 이전 버전의 `dist\Server` 폴더를 보관하세요.**
2. **관리자 PC**: `console.json`을 `%APPDATA%\RemoteHub`에 넣고 Console 폴더를 복사해 실행합니다.
3. **현장 PC**: `dist\Agent` 폴더에 `setup.json`을 넣어 통째로 배포합니다. 담당자는 `RemoteHubAgentSetup.exe`를 실행해 등록 코드만 입력합니다.

서버는 Windows 서비스 `RemoteHubServer`(계정 `NT SERVICE\RemoteHubServer`)로 실행되고, 설정과 인증서는 `%ProgramData%\RemoteHub Server`에 있습니다. setup 로그는 `%ProgramFiles%\RemoteHub Setup\logs`에 있습니다.

**새 버전을 배포하기 전 VM 확인:** Windows 7 SP1 x86·x64(4.8 없음 → 설치 → 재부팅 후 재개), Windows 10·11, Windows Server. 각각 정상 설치, 틀린 등록 코드 → 새 코드 입력, 서버 차단 시 안내, 서버 PC 재부팅 후 자동 시작, 서버 setup 재실행(업데이트)을 확인합니다.

## Agent 설치 (MSI 직접 실행)

```powershell
dotnet build src/RemoteHub.Agent.Setup -c Release -p:Platform=x64 -p:Version=1.0.9   # x86도 동일. MSI와 안에 든 Agent의 버전이 함께 정해짐
msiexec /i RemoteHubAgent-x64.msi /qn SERVER_URL=https://hub:443 CERT_PIN=<sha256> ENROLL_CODE=<등록 코드>
msiexec /x RemoteHubAgent-x64.msi /qn UNINSTALL_PASSWORD=<보호 비밀번호>    # 앱 제거 화면에는 제거 버튼 없음
```

`msiexec`는 **관리자 권한으로 연 창**에서 실행하세요. 일반 창에서는 `/qn`이 UAC 창을 띄우지 못해 실패합니다. `/qb`로 실행해 UAC를 승인하면 일반 창에서도 되지만, 비밀번호는 똑같이 맞아야 합니다(틀리면 1603). 설치된 Agent의 복구(`/f`)는 Agent가 자기 서비스를 보호하므로 실패하고 원래대로 돌아갑니다(1603). 고치려면 제거한 뒤 다시 설치하세요. 등록은 유지됩니다.

**PC 이미지(복제) 주의:** Agent는 첫 접속 때 PC 하드웨어(SMBIOS UUID+BIOS 시리얼)를 장비에 고정합니다. 등록을 마친 PC의 디스크 이미지를 떠서 다른 PC에 뿌리면 두 PC가 같은 장비 토큰을 쓰게 되고, 나중에 접속한 쪽은 거부되며(409) Console 장비 목록의 ID 아래에 "복제 의심"이 표시됩니다. 이미지는 **Agent 설치 전**에 뜨거나, sysprep 후 각 PC에서 새 등록 코드로 설치하세요. 메인보드를 교체한 정상 PC는 관리 > 장비 > "하드웨어 초기화"로 다시 고정합니다.

**자동 업데이트는 64비트 PC만 지원합니다.** 릴리스에는 x64 MSI만 올리세요. 32비트 PC도 배포 대상이면 x64 MSI를 받지만 설치에 실패하고, 기존 Agent는 계속 동작합니다("배포 현황"에는 실패로 나옵니다). 32비트 PC는 별도 그룹에 넣어 배포 대상에서 빼고, 그 PC에서 새 버전의 `RemoteHubAgent-x86.msi`를 관리자 권한으로 직접 실행해 업데이트합니다. 보호 비밀번호가 설정되어 있으면 위 제거 명령으로 먼저 제거한 뒤 설치하세요(다시 등록할 필요는 없습니다).

업데이트 패키지 서명: `pwsh tools/sign-package.ps1 -Package <msi>` (개인키 `secrets/update-signing-key.xml`). 서명은 MSI의 버전과 해시를 함께 묶으므로, 출력된 버전·SHA256·서명을 그대로 Console 관리 > 릴리스에 등록하세요(버전이 다르면 서버가 거부). MSI와 안에 든 Agent의 버전이 다르면 스크립트가 서명하지 않습니다. 같은 버전이 5번 실패하면 Agent는 다음 접속까지 그 버전을 포기합니다. 릴리스 목록의 "배포 현황"에서 몇 대가 끝났는지 보고, 릴리스를 고르면 아래에 아직 업데이트되지 않은 PC와 이유(오프라인, 실패 단계와 오류 코드)가 나옵니다. 고친 새 버전을 시범 그룹에만 올릴 때는 문제가 있던 이전 버전의 [배포 중지]도 누르세요. 누르지 않으면 나머지 PC는 이전 버전을 계속 받습니다.

## 백업과 복구

서버는 매일 02:00에 `D:\RH_Backup\<날짜-시각>` 폴더를 만들어 DB(`RemoteHub.bak`), 설정(`appsettings.json`), 서버 인증서(`hub.pfx`)를 함께 저장하고, 백업이 끝난 뒤에만 14일 지난 것을 지웁니다. 그 시각에 서버가 꺼져 있었으면 켜질 때 바로 백업합니다. 실패하면 1시간마다 다시 시도하고 이벤트 로그에 남깁니다.

- 폴더·시각·보관 일수는 `%ProgramData%\RemoteHub Server\appsettings.json`의 `Backup`(`Folder`, `Time`, `KeepDays`)입니다. `Folder`를 비우면 백업하지 않습니다. 폴더를 바꿨으면 서버 setup을 다시 실행해야 새 폴더에 접근 권한이 설정됩니다.
- **백업 폴더에는 인증서 개인키와 그 비밀번호가 들어 있습니다.** 관리자만 열 수 있게 되어 있으니, 다른 곳에 복사할 때도 접근을 제한하세요.
- 같은 PC 안의 백업이라 PC가 통째로 고장 나거나 랜섬웨어에 걸리면 함께 잃습니다. 정기적으로 다른 PC나 외장 디스크에도 복사하세요.

**새 PC에 복구:**

1. 새 PC에 D: 디스크를 준비하고 `RemoteHubServerSetup.exe`로 서버를 설치합니다(잃은 서버와 같은 버전이거나 더 새 버전). 여기서 입력한 관리자 계정은 복구하면 백업의 계정으로 바뀝니다. `setup.json`과 `console.json`은 저장할 필요가 없습니다.
2. 새 PC가 예전 서버의 주소(DNS 이름 또는 IP)를 쓰게 합니다. 주소가 같고 인증서도 함께 복구되므로 Agent와 Console은 고칠 것이 없습니다.
3. 가장 최근 백업 폴더를 새 PC에 복사하고(예전 서버의 D: 디스크를 그대로 달았다면 **새 PC에 서버를 설치한 뒤에 생긴 폴더는 제외**합니다. 새 서버가 켜지자마자 빈 데이터베이스를 백업했을 수 있습니다), 관리자 PowerShell에서 실행합니다: `powershell -ExecutionPolicy Bypass -File restore-server.ps1 -Backup <백업 폴더>` (`dist\Server`와 `tools`에 있음)
4. "복구했습니다"와 함께 나오는 등록된 장비 수가 예전과 맞는지 보고, Console에 예전 계정으로 로그인해 PC들이 온라인이 되는지 확인합니다.

**업데이트 되돌리기:** 서버 setup은 데이터베이스를 바꾸기 전에 `D:\RH_Backup\<날짜-시각>-before-update` 폴더에 정기 백업과 같은 형식으로 백업하고, 백업하지 못하면 업데이트하지 않습니다. 이 폴더는 자동으로 지우지 않으니 필요 없어지면 직접 지우세요. 백업 폴더가 꺼져 있거나 쓸 수 없으면 `%ProgramData%\RemoteHub Server\backups`에 만듭니다.

보관해 둔 setup이 **2026-12-23 전에 만든 것**이면 그 setup은 새 데이터베이스를 거부하지 않고, 꺼 둔 서비스를 다시 켜지도 않습니다. 이때는 1번을 건너뛰고 2번부터 하며, 4번 전에 관리자 명령 프롬프트에서 `sc.exe config RemoteHubServer start= auto`를 실행하세요.

1. 보관해 둔 이전 버전의 `RemoteHubServerSetup.exe`를 실행합니다. 완료 화면이 나오면 끝이며 잃는 데이터는 없습니다. "데이터베이스가 더 새 버전의 서버에서 쓰던 것입니다"가 나오면 업데이트가 데이터베이스 구조를 바꾼 것이므로 다음 단계로 갑니다.
2. 되돌리려는 업데이트를 **처음** 실행했을 때의 `-before-update` 폴더를 고릅니다. 여러 번 시도했으면 뒤의 것은 이미 바뀐 데이터베이스일 수 있습니다. 시도마다 만든 폴더는 `%ProgramFiles%\RemoteHub Setup\logs\server-setup.log`의 `backup before update` 줄에 있습니다. 정기 백업은 쓰지 마세요. 업데이트한 서버는 켜지자마자 새 구조로 백업할 수 있습니다.
3. **새 버전의** `dist\Server`에 있는 스크립트를 관리자 PowerShell에서 실행합니다: `powershell -ExecutionPolicy Bypass -File restore-server.ps1 -Backup <고른 폴더> -NoStart`. 서버는 꺼진 채로 둡니다. 새 버전이 켜지면 데이터베이스를 다시 바꾸기 때문입니다.
4. 이전 버전의 `RemoteHubServerSetup.exe`를 다시 실행합니다. 또 1번의 문구가 나오면 더 앞선 폴더로 3번부터 되풀이합니다. 다른 오류가 나오면 원인을 없앤 뒤 **같은 폴더로** 3번부터 다시 합니다. 오류가 나면 설치되어 있던 새 버전이 켜지면서 복구한 데이터베이스를 다시 바꾸기 때문입니다.
5. Console에 로그인해 PC들이 온라인이 되는지 확인합니다. 업데이트 뒤에 등록한 PC와 바꾼 계정·권한은 없어지며, 그 PC들은 다시 등록해야 합니다.

같은 PC에서 며칠 전으로 되돌릴 때는 "새 PC에 복구"의 3번부터 합니다. 스크립트가 지금 상태를 먼저 보관하고 그 위치를 알려 줍니다. 백업 뒤에 등록한 PC와 바꾼 계정·권한은 없어지며, 그 PC들은 다시 등록해야 합니다.

## 서버 감시

`https://<서버>/health`는 로그인 없이 서버, DB(읽기와 쓰기), 정기 백업 상태를 알려 줍니다(정상 200, 이상 503). 서버가 아닌, 늘 켜 두는 PC에서 `monitor-server.ps1`이 1분마다 확인합니다. 3번 연속 실패하면(서버가 꺼지면 약 4분 뒤) 그 PC 화면에 Windows 알림을 띄우고 이벤트 로그(응용 프로그램, 원본 `RemoteHubMonitor`)에 남깁니다. 계속 이상하면 1시간마다 다시 알리고, 해결되면 정상 알림을 띄웁니다.

설치는 알림을 볼 사용자로 로그인한 관리자 PowerShell에서 합니다. 서버 주소는 그 PC의 `console.json`에서 읽습니다: `powershell -ExecutionPolicy Bypass -File monitor-server.ps1 -Install` (제거 `-Uninstall`, 한 번만 확인 `-Once`). 그 사용자가 로그인해 있는 동안만 동작하며, PC가 꺼지거나 절전 상태면 감시하지 않습니다.

## 운영 주의

- **서버 재시작 = 전원 재로그인.** 관리자 토큰이 메모리에만 있어 서버를 재시작하면 모든 Console이 로그인 화면으로 돌아가고(열린 창 전부 닫힘), 진행 중인 원격 세션·파일 전송이 끊깁니다. 서버 업데이트·재부팅은 야간에 공지 후 진행하세요. 자세한 내용: `docs/DESIGN.md` "서버 재시작".
- **규모 한계.** 장비 50대·Console 10개 이하, 서버 1대 기준입니다. 서버 이중화·부하분산은 지원하지 않습니다.
- **감사 기록이 안 되면 중요 동작이 멈춥니다.** DB 장애로 감사 행을 못 쓰면 세션 시작·전원·Ctrl+Alt+Del·파일 업로드/조작·관리 변경이 `audit_unavailable`로 거부됩니다. DB 상태를 먼저 확인하세요.
- **`control` 권한 = 그 PC의 관리자 권한.** 파일을 SYSTEM 권한으로 쓰고 전원을 끌 수 있으므로 꼭 필요한 사람에게만 주세요.
- **로그인은 아이디·비밀번호뿐.** 2단계 인증과 첫 로그인 비밀번호 변경이 없어 비밀번호가 유출되면 그대로 로그인됩니다. 특히 Admin은 모든 PC에서 SYSTEM 터미널을 쓸 수 있으니 길고 고유한 비밀번호를 쓰고, 서버는 사내망·VPN에서만 접근하게 하세요.
- **제어 15분 유휴 → 보기 모드.** 입력이 없으면 화면은 유지된 채 보기로 바뀌고, 뷰어의 "제어 다시 얻기"로 돌아옵니다.
- **서버 설정은 `%ProgramData%\RemoteHub Server\appsettings.json`에 적습니다.** 이 파일의 값이 환경 변수보다 우선하고 함께 백업됩니다. 고친 뒤 서비스 `RemoteHubServer`를 다시 시작해야 적용됩니다. 항목은 `src/RemoteHub.Server/README.md`에 있습니다. 예: 감사 로그를 1년만 보관 `"Audit": { "RetentionDays": 365 }`
- **서버 인증서 교체.** 인증서는 10년짜리이고 지문으로만 확인하므로, 개인키가 유출됐을 때처럼 일부러 바꿀 때만 필요합니다. 순서를 지키지 않으면 Agent와 Console이 모두 연결을 거부합니다.
  1. 새 인증서를 만듭니다: `pwsh tools/dev-cert.ps1 -Password <새 비밀번호> -DnsNames <서버 주소> -OutFile <폴더>\hub.pfx`. 출력된 `PIN`이 새 지문입니다. 현재 지문은 `console.json`에 있습니다.
  2. 서버의 `appsettings.json`에 `"RemoteHub": { "AgentCertPins": "<현재 지문>,<새 지문>" }`을 넣고 서비스를 다시 시작합니다. Agent는 접속할 때 이 목록을 받아 저장합니다.
  3. 관리자 PC마다 `console.json`의 `certPin`을 `"<현재 지문>,<새 지문>"`으로 바꾸고 Console을 다시 켭니다. 감시 PC에서는 `console.json`을 바꾼 뒤 `monitor-server.ps1 -Install`을 다시 실행합니다(감시 작업은 설치할 때의 지문을 씁니다).
  4. 모든 PC가 한 번씩 접속했으면 서버의 `%ProgramData%\RemoteHub Server\hub.pfx`에 새 파일을 덮어써 복사하고(파일 이름은 `hub.pfx`로 유지), `appsettings.json`의 `Kestrel` > `Certificates` > `Default` > `Password`를 새 비밀번호로 바꾼 뒤 서비스를 다시 시작합니다.
  5. 현장 배포용 `setup.json`의 `certPin`을 새 지문으로 바꿉니다. 2번과 3번에서 넣은 목록에서도 현재 지문을 지우고 다시 적용합니다. 교체 전의 백업을 복구하면 옛 인증서도 돌아옵니다.
- **서버 주소나 인증서가 바뀌어 연결되지 않는 PC.** 새 `setup.json`을 Agent 설치 폴더에 넣고 그 PC에서 `RemoteHubAgentSetup.exe`를 실행한 뒤 "서버 정보 다시 적용"을 누릅니다. 이 버튼은 연결이 안 되고 `setup.json`이 PC의 설정과 다를 때만 나옵니다. 등록과 프록시 설정은 그대로이고 새 등록 코드도 필요 없습니다.
- **리버스 프록시 뒤에 둘 때** 서버 `appsettings.json`에 `"RemoteHub": { "KnownProxies": ["<프록시 IP>"] }`를 넣어야 감사·rate limit에 실제 접속 IP가 남습니다.
