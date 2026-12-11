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
dotnet run --project src/RemoteHub.Console            # 로그인 창의 "서버 설정"에 URL과 PIN 입력
```

## Agent 설치 (MSI)

```powershell
dotnet build src/RemoteHub.Agent.Setup -c Release -p:Platform=x64   # x86도 동일
msiexec /i RemoteHubAgent-x64.msi /qn SERVER_URL=https://hub:443 CERT_PIN=<sha256> ENROLL_CODE=<등록 코드>
msiexec /x RemoteHubAgent-x64.msi /qn UNINSTALL_PASSWORD=<보호 비밀번호>    # 앱 제거 화면에는 제거 버튼 없음
```

**PC 이미지(복제) 주의:** Agent는 첫 접속 때 PC 하드웨어(SMBIOS UUID+BIOS 시리얼)를 장비에 고정합니다. 등록을 마친 PC의 디스크 이미지를 떠서 다른 PC에 뿌리면 두 PC가 같은 장비 토큰을 쓰게 되고, 나중에 접속한 쪽은 거부되며(409) Console 장비 목록에 "복제 의심"이 표시됩니다. 이미지는 **Agent 설치 전**에 뜨거나, sysprep 후 각 PC에서 새 등록 코드로 설치하세요. 메인보드를 교체한 정상 PC는 관리 > 장비 > "하드웨어 초기화"로 다시 고정합니다.

업데이트 패키지 서명: `pwsh tools/sign-package.ps1 -Package <msi>` (개인키 `secrets/update-signing-key.xml`), 출력된 SHA256·서명을 Console 관리 > 릴리스에 등록.

## 운영 주의

- **서버 재시작 = 전원 재로그인.** 관리자 토큰이 메모리에만 있어 서버를 재시작하면 모든 Console이 로그인 화면으로 돌아가고(열린 창 전부 닫힘), 진행 중인 원격 세션·파일 전송이 끊깁니다. 서버 업데이트·재부팅은 야간에 공지 후 진행하세요. 자세한 내용: `docs/DESIGN.md` "서버 재시작".
