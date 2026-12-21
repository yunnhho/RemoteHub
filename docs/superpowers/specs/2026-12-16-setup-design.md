# 서버·클라이언트 setup 프로그램 설계

상태: 승인됨 (2026-12-16). 구현 완료, VM 실설치 확인 전

## 목적

지금은 명령줄(`msiexec ... CERT_PIN=<64자리>`)과 수동 작업으로 설치한다. 현장 담당자가 등록 코드만 입력해 Agent를 설치하고, 본사 담당자가 화면 안내에 따라 서버를 설치할 수 있게 한다.

## 사용자가 정한 것

- 서버용과 클라이언트용 setup을 만든다. 필요한 환경을 갖추고 필요한 정보를 입력받는다.
- 클라이언트 setup은 현장 담당자가 쓴다.
- 현장마다 망이 다르다. .NET Framework 4.8 설치 파일을 setup에 함께 넣는다.
- setup은 C#으로 직접 개발한다.
- 인터넷이 안 되는 현장이 서버에 연결되는 방법은 아직 모른다.

## 하지 않는 것

- Agent MSI를 대체하지 않는다. 자동 업데이트와 제거 보호가 MSI 기준이므로 setup은 MSI를 실행만 한다.
- Console setup (서버 setup이 `console.json`은 만들어 준다), 설치 중 다운로드, 코드 서명, 서버 이중화.
- Agent 제거 화면. (장비 재등록은 2026-12-21에 추가: 서버가 거부한 PC는 설치 창에서 새 등록 코드를 입력한다.)

## 검토한 방식

| 방식 | 장단점 | 결과 |
|---|---|---|
| Inno Setup | 코드가 적고 파일 1개. 새 빌드 도구와 라이선스 확인 필요 | 제외 |
| WiX Bundle | 재부팅 후 재개가 기본 제공. 화면을 꾸미려면 별도 개발 | 제외 |
| C# 직접 개발 | 화면이 자유롭고 외부 도구가 없음. 유지보수할 코드가 많고 폴더로 배포 | **사용자 선택** |

## 공통 구조

- `src/RemoteHub.Setup.Agent`, `src/RemoteHub.Setup.Server`: WinForms, `net35`, C# 7.3, 관리자 권한 매니페스트. 공통 화면·프로세스 실행·로그 코드는 공유 소스로 둔다.
- `exe.config`의 `supportedRuntime`은 v4.0, v2.0.50727 순서. Windows 7 기본 .NET 3.5와 Windows 10·11의 4.x에서 실행된다. config가 exe 옆에 있어야 하므로 폴더로 배포한다.
- 함께 넣은 설치 파일은 빌드 때 exe에 기록한 SHA-256과 비교한 뒤 실행한다(USB 손상, 파일 누락 검출).
- 오류는 한국어로 원인과 할 일을 보여 준다. 상세 로그는 관리자만 읽을 수 있는 폴더에 남기고, 비밀번호와 등록 코드는 기록하지 않는다.

## 클라이언트 setup

배포 폴더: `RemoteHubAgentSetup.exe`, `.exe.config`, `setup.json`(서버 주소, 지문, 선택 프록시), `payload\`(x64·x86 MSI, .NET 4.8 오프라인 설치 파일).

1. **환경 검사**: Windows 7 SP1 이상, 비트 수, .NET 4.8(`Release >= 528040`), 이미 설치된 Agent, 쓰기 필터(경고만).
   - 4.8이 없으면 `/q /norestart`로 설치한다. 3010·1641이면 재부팅을 안내한다. 재부팅 후 재개를 위해 폴더를 관리자 전용 로컬 폴더에 복사하고 `RunOnce`에 등록한다. 이 시점에는 등록 코드를 아직 받지 않아 저장할 비밀값이 없다.
   - Windows 7에 KB4490628·KB4474419가 없으면 이름을 안내하고 멈춘다.
2. **서버 연결**: DNS와 TCP 443을 검사한다. 프록시가 있으면 `CONNECT`로 검사한다. 실패하면 원인, 다시 시도, 프록시 입력란을 보여 주고 설치로 넘어가지 않는다. Windows 7의 .NET 3.5로는 TLS 1.2를 쓰기 어려워 여기서 지문은 검사하지 않는다.
3. **등록 코드**: 12자리 형식만 검사한다. 코드 1개로 PC 1대만 등록된다.
4. **설치**: 비트 수에 맞는 MSI를 `/qn /norestart`로 실행한다.
5. **결과 확인**: Agent가 쓰는 `status.json`을 최대 90초 기다린다. `connected`면 완료. 코드가 거부되면 새 코드를 받아 `--write-config`로 바꾸고 다시 기다린다. 지문 불일치는 본사에 문의하도록 안내한다.

이미 설치된 PC에서는 MSI를 다시 실행하지 않고 현재 연결 상태를 보여 준다. 등록 전이면 3단계부터 이어간다.

**Agent 변경**: 연결 시도마다 `%ProgramData%\RemoteHub\status.json`에 `{state, error, at}`을 쓴다. state는 `connected`, `invalid_code`, `cert_mismatch`, `unreachable`, `revoked`, `hardware_conflict`, `error`. 토큰과 코드는 넣지 않는다.

## 서버 setup

대상: 64비트 Windows 10 / Windows Server 2016 이상. 배포 폴더에 self-contained 서버와 SQL Server Express 오프라인 설치 파일을 넣는다.

1. **환경 검사**: OS, 443 포트 사용 여부, `SQLEXPRESS` 인스턴스. 없으면 SQL Server 라이선스 동의를 받고 Windows 인증으로 조용히 설치한다. 이미 있으면 재사용하되, 현재 계정이 sysadmin이 아니면 안내하고 멈춘다.
2. **정보 입력**: 서버 주소(DNS 이름 권장), 관리자 아이디·비밀번호(10자 이상, 두 번 입력), 443을 허용할 IP 대역. 대역은 직접 입력해야 하며 전체 허용은 기본값으로 두지 않는다.
3. **설치**: `C:\Program Files\RemoteHub Server`에 복사하고, 서비스 `RemoteHubServer`(자동 시작, 실패 시 재시작)를 만들고, 방화벽 규칙을 추가한다.
4. **완료**: 서비스와 443 응답을 확인하고 `setup.json`(클라이언트용)과 `console.json`을 지정한 폴더에 저장한다.

다시 실행하면 업데이트로 동작한다. 모든 Console이 로그아웃된다고 알리고, DB 백업 → 서비스 중지 → 파일 교체 → 시작 순서로 진행한다. 설정, 인증서, 계정은 유지한다.

**서버 변경**
- `AddWindowsService`로 서비스 실행을 지원한다.
- 설치 명령 `RemoteHub.Server.exe --setup`: 입력을 명령줄이 아닌 stdin JSON으로 받아 인증서 생성, DB와 권한 준비, 최초 Admin 생성, 설정 파일 작성을 하고 지문을 출력한다. 인증서 생성은 .NET 3.5보다 .NET 10에서 간단하므로 서버가 맡는다. 최초 관리자 비밀번호는 디스크에 남지 않는다.
- 서비스 계정은 SYSTEM 대신 가상 계정 `NT SERVICE\RemoteHubServer`. DB 권한은 마이그레이션 때문에 `RemoteHub` DB의 `db_owner`.
- 설정과 PFX는 `%ProgramData%\RemoteHub Server`에 두고 SYSTEM, Administrators, 서비스 계정만 접근한다(Agent 데이터 폴더와 분리).

## 빌드

`tools/build-setup.ps1`이 서버 publish, MSI 2종, setup 2종을 만들어 배포 폴더로 모은다. Microsoft 설치 파일은 git에 넣지 않고 지정 폴더에서 읽으며, Microsoft 디지털 서명이 유효하지 않으면 중단한다.

## 보안상 알려진 한계

- setup에 코드 서명이 없어 "알 수 없는 게시자" 경고가 뜬다. 배포 폴더를 바꿀 수 있는 사람은 `setup.json`의 서버 주소와 지문, exe도 바꿀 수 있으므로 신뢰할 수 있는 경로로만 전달한다.
- 완전히 분리된 현장은 본사 서버로 관리할 수 없다. 그 현장 안에 서버 setup으로 별도 서버를 세워야 한다.

## 검증

- 단위 테스트: 환경 판정, 종료 코드 해석, 설정·코드 검사, `status.json` 처리, `--setup` 입력 검증과 재실행.
- 통합 테스트: 임시 DB로 `--setup` 실행 후 로그인.
- VM 수동 확인: Windows 7 SP1 x86/x64(4.8 없음, 재부팅 재개), Windows 10, Windows 11, Windows Server. 정상 설치, 잘못된 코드, 서버 차단, 서버 재부팅 후 자동 시작, 서버 업데이트.

## 구현 순서

1. 서버: 서비스 지원과 `--setup`
2. Agent: `status.json`
3. 클라이언트 setup
4. 서버 setup
5. 빌드 스크립트, VM 확인, README와 설치 가이드 갱신
