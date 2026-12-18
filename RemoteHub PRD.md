# RemoteHub PRD: 3티어 원격제어 프로그램

Dec 10, 2026 · @yunnhho

## 개요

RemoteHub는 이지리모트를 대체하는 자체 원격제어 프로그램입니다. 고객사 PC의 Agent가 회사 서버에 상시 로그인하고, 관리자는 Console에서 PC 상태를 보고 원하는 모니터를 골라 원격 제어와 파일 전송을 합니다. 전 구성요소를 C#으로 개발하며, Win7 SP1이 있는 고객사 PC를 위해 Agent만 .NET Framework 4.8로 만듭니다.

### 배경

- 이지리모트 라이선스·기능에 묶이지 않고, MES 유지보수 업무에 맞춘 원격 도구가 필요함
- 고객사 PC는 공장망 안에 있어 inbound 포트를 열 수 없음 → 서버 중계(Relay) 구조 필요
- 고객사에 Windows 7 PC가 섞여 있음

### 목표

- 고객사 PC 상태(온라인, 리소스, 모니터 구성)를 한 화면에서 확인
- 관리자가 PC와 모니터를 골라 무인 접속으로 제어, 보기 전용 접속
- 원격 세션과 독립된 파일 송수신
- 모든 접속·전송을 서버에서 권한 검사하고 감사 로그로 남김

### 비목표 (이번 범위 아님)

- 웹 브라우저 Console (설치형 프로그램만)
- RDP 연동
- macOS·Linux Agent
- P2P 직접 연결 (Relay 고정, Transport 추상화만 해 둠)
- 고객 요청 코드 방식의 1회성 원격지원

### 성공 지표

| 지표 | 목표 |
| --- | --- |
| 이지리모트 사용 업무 대체율 | 100% (MVP 기능 범위 내) |
| 원격 화면 지연 (국내, 정상 회선) | 150 ms 이하 |
| 세션 연결 성공률 | 99% 이상 |
| Agent 재연결 후 온라인 복귀 | 60초 이내 |

## 사용자와 시나리오

주 사용자는 회사 관리자(유지보수 엔지니어)이고, 고객사 현장 작업자는 Agent가 접속 중임을 알기만 하면 됩니다.

| 사용자 | 쓰는 프로그램 | 하는 일 |
| --- | --- | --- |
| 관리자 (유지보수 엔지니어) | Console | PC 상태 확인, 원격 제어, 파일 전송 |
| 보기 전용 관리자 | Console | 화면 모니터링만 (입력 불가) |
| 시스템 관리자 | Console 관리 메뉴 | 고객사·장비·계정·권한·등록 코드 관리, 감사 로그 조회 |
| 고객사 현장 작업자 | Agent (트레이, 배너) | 원격 접속 중 표시 확인 |

### 핵심 시나리오

1. **장애 대응**: 고객사에서 MES 오류 전화 → 관리자가 Console에서 해당 PC 검색 → 모니터 1 썸네일 확인 → 제어 모드로 접속해 조치 → 로그 파일 다운로드
2. **버전 배포**: MES 클라이언트 새 버전을 파일 전송으로 PC에 업로드 → 원격 제어로 설치 → 재부팅 후 자동 재접속해 확인
3. **라인 모니터링**: 조립 라인 PC 여러 대를 멀티 모니터링 그리드로 띄워 감시 → 이상 타일 더블클릭 → 제어 모드 전환 (2차)
4. **Agent 설치**: 현장 또는 고객사 IT가 MSI 설치 + 등록 코드 입력 → Console 장비 목록에 자동 등장

## 시스템 구성

프로그램은 Agent, Server, Console 세 개이고, 고객사 PC와 관리자 PC 모두 서버로 나가는 연결만 씁니다. 그래서 고객사 방화벽은 서버 주소의 TCP 443 하나만 허용하면 됩니다.

&#91;embedded content: 시스템 구성 · Agent, Server, Console\]

Agent 쪽 화살표는 Control·Stream·File 세 채널을 묶어 그린 것입니다. Relay가 세션별로 Agent와 Console을 이어 줍니다.

### 기술 스택 (전체 C#)

| 구성요소 | 런타임 | UI / 프레임워크 | 선택 이유 |
| --- | --- | --- | --- |
| Agent | .NET Framework 4.8 | Windows 서비스 + WinForms(트레이, 배너) | Win7 SP1 지원, Win10 1903+는 런타임 기본 포함 |
| Console | .NET 10 (LTS, 2028-11 지원 종료) | WPF | 최신 C#, 관리자 PC는 Win10+로 통제 가능 |
| Server | .NET 10 (LTS) | ASP.NET Core + Kestrel WebSocket | 고성능 중계, Protocol 코드 공유 |
| 공통 | netstandard2.0 | Protobuf (Google.Protobuf) | net48과 net10 양쪽에서 참조 |

.NET 8은 2026-11-10에 지원이 끝나서 Console과 Server는 .NET 10 LTS로 갑니다 ([Microsoft 발표](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/)).

### 주요 라이브러리 후보

| 용도 | 후보 |
| --- | --- |
| 화면 캡처 | DXGI Desktop Duplication (Vortice.Windows 또는 SharpDX), Win7은 GDI P/Invoke |
| H.264 인코딩 | Media Foundation HW 인코더, OpenH264 (P/Invoke) |
| 디코딩·렌더링 (Console) | Media Foundation 디코더 + D3D11 렌더링 |
| 설치 | WiX Toolset (MSI) |
| DB 접근 | EF Core 10 |

## 기능 요구사항

MVP는 이지리모트 대체에 필요한 범위이고, 2차는 운영 안정화 후 추가합니다.

| ID | 영역 | 요구사항 | 단계 |
| --- | --- | --- | --- |
| AG-01 | Agent | Windows 서비스로 상시 실행, 부팅 시 자동 로그인, 끊기면 지수 백오프 재연결 (1s → 60s) | MVP |
| AG-02 | Agent | 10초마다 heartbeat: CPU, MEM, Disk, 로그인 사용자, 모니터 구성, IP, OS, Agent 버전 | MVP |
| AG-03 | Agent | Session Helper가 사용자 세션에서 화면 캡처, 입력 주입, 클립보드 처리 | MVP |
| AG-04 | Agent | 원격 접속 중 화면 상단 배너와 트레이 아이콘 표시 | MVP |
| AG-05 | Agent | MSI 설치, 등록 코드 입력 또는 사일런트 설치 파라미터 | MVP |
| AG-06 | Agent | 자동 업데이트 (서명 검증 후 교체) | MVP |
| AG-07 | Agent | 종료·제거 시 관리자 비밀번호 요구 | MVP |
| AG-08 | Agent | 로그인 화면, UAC 보안 데스크톱 제어 | 2차 |
| CO-01 | Console | 클라이언트(고객사) → 라인 트리, 장비 목록, 실시간 상태, 검색·필터·정렬 | MVP |
| CO-02 | Console | 장비 선택 시 모니터별 썸네일 표시, 모니터를 골라 접속 | MVP |
| CO-03 | Console | 원격 뷰어: 제어/보기 전환, 모니터 전환, 화질(자동/고화질/저대역), 맞춤/1:1 | MVP |
| CO-04 | Console | 특수키 전달: Ctrl+Alt+Del, Win, Alt+Tab | MVP |
| CO-05 | Console | 텍스트 클립보드 양방향 동기화 | MVP |
| CO-06 | Console | 재부팅·로그오프 명령, 재부팅 후 자동 재접속 | MVP |
| CO-07 | Console | 뷰어 상태바: 코덱, 해상도, fps, 지연, 비트레이트 | MVP |
| CO-08 | Console | 장비 여러 대 뷰어 창 동시 오픈 | MVP |
| CO-09 | Console | 멀티 모니터링 그리드 (2×2 \~ 4×4), 레이아웃 프리셋 | 2차 |
| CO-10 | Console | 임계치 알림 (CPU, Disk, 오프라인) | 2차 |
| FT-01 | 파일 | 양쪽 탐색기, 업로드·다운로드, 폴더 전송, 원격 쪽 이름 변경·삭제 | MVP |
| FT-02 | 파일 | 1 MB chunk 전송, 끊김 후 재개, SHA-256 검증 | MVP |
| FT-03 | 파일 | 여러 PC 일괄 배포, 클립보드 파일 복사 | 2차 |
| SV-01 | 서버 | 관리자 로그인(아이디·비밀번호), 실패 잠금, 세션 타임아웃 | MVP |
| SV-02 | 서버 | RBAC: 클라이언트(고객사) 단위 접근 범위, 보기 전용 역할 | MVP |
| SV-03 | 서버 | Agent 등록 코드 (1회성, 만료) 발급, 장비 토큰 발급·폐기 | MVP |
| SV-04 | 서버 | Presence: 30초 heartbeat 없으면 오프라인, 상태 변경 push | MVP |
| SV-05 | 서버 | Relay: session\_id 기준 스트림 중계, 보기 모드 입력 차단 | MVP |
| SV-06 | 서버 | 감사 로그: 접속 시작/종료, 모니터 전환, 파일명·크기·해시, 전원 명령 | MVP |
| SV-07 | 서버 | 관리 기능: 고객사·장비·계정·등록 코드 관리 | MVP |
| SV-08 | 서버 | 세션 녹화(2차), 원격 명령 실행 (CMD/PowerShell, Admin 전용 터미널 — 구현됨) | 2차 |

## 비기능 요구사항

서버 1대로 시작하고, 동시 세션 수는 회선 대역폭이 정합니다. 아래 수치는 초안 목표이며 서버 회선과 동시 세션 수를 확인한 뒤 확정합니다.

### 성능

| 항목 | 목표 |
| --- | --- |
| 화면 지연 (Win8+, HW 인코딩) | 150 ms 이하 |
| 프레임레이트 (Win8+ / Win7 GDI) | 최대 30 fps / 최대 15 fps |
| 제어 세션 평균 비트레이트 | FHD 기준 0.5\~2 Mbps |
| 멀티 모니터링 타일 | 1\~2 fps, 0.1\~0.3 Mbps |
| Agent 대기 상태 자원 | CPU 1% 이하, 메모리 50 MB 이하 |

### 용량 (서버 1대: 4\~8코어, 16 GB)

| 항목 | 규모 | 한계 요인 |
| --- | --- | --- |
| 온라인 Agent | 5,000대 이상 | 메모리 (연결당 50\~100 KB) |
| 동시 제어 세션 | 회선 × 0.7 ÷ 세션당 Mbps | 회선 대역폭 |
| 100 Mbps 회선 예시 | 약 35\~140 세션 | 화면 변화량 |

계산식:

```latex
\text{최대 동시 세션} \approx \frac{\text{회선 대역폭(Mbps)} \times 0.7}{\text{세션당 평균 Mbps}}
```

### 호환성

| 구성요소 | 대상 OS |
| --- | --- |
| Agent | Windows 7 SP1 (Pro, Embedded Standard 7, POSReady 7 포함) \~ Windows 11, x86/x64 |
| Console | Windows 10 1607 이상 |
| Server | Windows Server 2016 이상 또는 Linux (.NET 10 지원 배포판) |

### 보안

- 전 채널 TLS 1.2 이상 (Win7·Win10의 SChannel은 TLS 1.3 미지원), 평문 포트 없음, 인증서 pinning
- RBAC, 장비 토큰 폐기 가능, 등록 코드 1회성·만료
- Agent 토큰은 DPAPI(LocalMachine)로 암호화 저장
- 실행 파일·업데이트 패키지 코드 서명 (EV 인증서 권장)
- 감사 로그는 수정 불가 저장, 보관 기간은 미결정
- 비밀값(DB 연결 문자열, 서명 키)은 환경 변수 또는 비밀 저장소로만 주입

### 운영

- 서버 외부 노출은 TCP 443 하나
- Agent 자동 업데이트, 단계적 배포 (일부 장비 먼저)
- 서버 로그·지표: 온라인 Agent 수, 동시 세션 수, 중계 대역폭

## Windows 7 대응

Agent는 .NET Framework 4.8로 만들어 Win7 SP1부터 지원하고, Win7에 없는 API는 아래처럼 대체합니다. SP1이 없는 Win7(RTM)은 .NET Framework 4.8을 설치할 수 없어 지원하지 않습니다.

| 항목 | Win8 이상 | Win7 SP1 |
| --- | --- | --- |
| 화면 캡처 | DXGI Desktop Duplication | GDI BitBlt + 블록 단위 변경 비교 |
| 인코딩 | H.264 HW 인코더 우선, 없으면 OpenH264 | OpenH264, 저사양이면 JPEG 타일 모드 |
| WebSocket | 자체 구현 WS 클라이언트 (전 OS 공통) | `ClientWebSocket` 미지원이라 `SslStream` 위 자체 구현 필수 |
| TLS 1.2 | 기본 활성 | SChannel 클라이언트 기본 비활성 → 설치 시 레지스트리 + `SchUseStrongCrypto` 설정 |
| Ctrl+Alt+Del | `SendSAS` + SoftwareSASGeneration 정책 | 동일 |
| 설치 선행 조건 | .NET 4.8 기본 포함 (1903+) | SHA-2 업데이트(KB4474419, KB4490628) → .NET Framework 4.8 → Agent |

### 설치 프로그램 사전 점검

- OS 버전·SP1 여부, SHA-2 패치, .NET 4.8 설치 여부 확인 후 없으면 안내하고 중단
- Embedded 계열은 쓰기 필터(EWF/FBWF) 상태 확인. 켜져 있으면 Agent 경로 예외 등록 또는 해제 안내

### 리스크

- GDI 캡처는 CPU 부하가 커서 구형 CPU에서는 fps가 더 낮아질 수 있음
- Win7은 MS 지원 종료 OS라 OS 자체 취약점이 남음. 고객사에 업그레이드 권고 병행

## 프로토콜과 데이터 모델

모든 통신은 TLS 1.2 위 WebSocket(443) 하나로 통일하고, 메시지는 Protobuf 바이너리 프레임으로 보냅니다. Relay는 payload를 해석하지 않고 `session_id` 라우팅과 권한 검사만 합니다.

### 채널

| 채널 | 방향 | 내용 | 연결 |
| --- | --- | --- | --- |
| Control | Agent·Console ↔ Server | 로그인, heartbeat, 상태 push, 세션 요청·종료, 전원 명령 | 프로그램당 상시 1개 |
| Stream | Agent → Server → Console (입력은 역방향) | H.264/JPEG 프레임, 커서, 마우스·키 이벤트, 클립보드 | 세션당 1개 |
| File | Agent ↔ Server ↔ Console | 파일 목록, 1 MB chunk, ACK, 해시 | 전송 작업당 1개 |

화면 프레임이 파일 chunk 뒤에 밀리지 않도록 Stream과 File은 별도 WebSocket으로 엽니다.

### 공통 프레임

```
Envelope {
  uint32 version
  string session_id   // Control은 빈 값
  Channel channel     // CONTROL | STREAM | FILE
  uint64 seq
  MsgType type
  bytes  payload      // 타입별 Protobuf 메시지
}
```

### 주요 엔터티 (Server DB)

| 엔터티 | 주요 필드 |
| --- | --- |
| Customer | id, name |
| Device | id, customer\_id, name(전체에서 유일), os, agent\_version, monitors(JSON), last\_seen, token\_hash, revoked |
| EnrollCode | code\_hash, customer\_id, device\_name, expires\_at, used\_at |
| AdminUser | id, login, pw\_hash, role |
| Permission | admin\_id, scope(customer), level(control/view) |
| Session | id, device\_id, admin\_id, mode, monitor, started\_at, ended\_at |
| AuditLog | id, at, actor, device\_id, action, detail(JSON) |

실시간 상태(온라인 여부, CPU 등)는 DB가 아니라 서버 메모리에 두고, `last_seen`만 주기적으로 저장합니다.

### 프로젝트 구조 (솔루션)

| 프로젝트 | 대상 프레임워크 | 역할 |
| --- | --- | --- |
| RemoteHub.Protocol | netstandard2.0 | Protobuf 메시지, Envelope, WS 프레이밍 공통 코드 |
| RemoteHub.Agent.Service | net48 | Windows 서비스, 연결 관리, 상태 수집, 파일 I/O |
| RemoteHub.Agent.Helper | net48 | 화면 캡처·인코딩, 입력 주입, 클립보드, 배너 |
| RemoteHub.Agent.Setup | WiX | MSI 설치, 사전 점검 |
| RemoteHub.Console | net10.0-windows (WPF) | 관리자 프로그램 |
| RemoteHub.Server | net10.0 (ASP.NET Core + Kestrel) | Auth/API, Presence, Relay, File Relay |

## 마일스톤, 리스크, 미결정 사항

기간은 인력과 일정을 확정한 뒤 채웁니다. 가장 불확실한 Win7 캡처 성능을 PoC에서 먼저 검증합니다.

### 단계

1. **PoC**: Agent 화면 캡처·인코딩 → Server 중계 → Console 표시. Win7과 Win10 실제 고객사 사양 PC에서 fps·CPU·비트레이트 측정
   - 통과 기준: Win10 30 fps, Win7 10 fps 이상, 지연 150 ms 이하
2. **MVP 개발**: 기능 요구사항의 MVP 항목 전부
3. **내부 테스트**: 사내 PC 10대 이상, 재연결·재부팅·대용량 파일 시나리오
4. **파일럿**: 고객사 1곳, 이지리모트와 병행 운영
5. **전환**: 전 고객사 Agent 배포, 이지리모트 사용 중단
6. **2차**: 멀티 모니터링, 알림, 일괄 배포, 로그인 화면 제어, 세션 녹화

### 리스크

| 리스크 | 영향 | 대응 |
| --- | --- | --- |
| Win7 GDI 캡처 CPU 부하 | 현장 PC 느려짐, fps 저하 | PoC에서 측정, 변경 블록만 전송, fps 상한 |
| 백신·EDR의 Agent 차단 | 설치·연결 실패 | 코드 서명, 고객사에 예외 등록 안내문 |
| 고객사 프록시·방화벽 | 서버 연결 불가 | 443 단일 포트, HTTP 프록시 설정 지원 |
| 관리자 계정 탈취 | 무인 접속으로 설비 PC 위험 | 실패 잠금, RBAC, 감사 로그, 접속 배너 |
| 서버 단일 장애점 | 전체 원격 불가 | 장애 시 재시작 자동화, 이후 Relay 분리·이중화 |
| Embedded PC 쓰기 필터 | 재부팅 시 등록 정보 사라짐 | 설치 전 점검, 예외 경로 등록 |

### 미결정 사항

- [ ] 서버 OS, 위치(사내/IDC/클라우드), 사양
- [ ] 서버 회선 대역폭 (계약값, iperf3 실측)
- [ ] 동시 원격 세션 최대 수 (평상시/피크)
- [ ] 고객사 PC의 OS·에디션 분포, Win7 PC CPU 세대
- [ ] 접속 배너를 끌 수 있게 할지
- [ ] 세션 녹화 필요 여부, 감사 로그 보관 기간
- [ ] 코드 서명 인증서 보유 여부
- [ ] 이지리모트 Multi Viewer에서 실제 쓰는 기능
- [ ] 일정, 인력

### 결정된 사항

- 같은 PC 동시 접속: 제어는 1명, 보기는 PC당 3명. Admin은 제어권을 가져올 수 있음 (2026-12-11)
- 규모: 장비 50대, Console 10개 이하, 서버 1대 (2026-12-11)
- Server DB: SQL Server
- 로그인: 아이디·비밀번호만, 2단계 인증 없음 (2026-12-16)
- 권한은 클라이언트(고객사) 단위 (2026-12-17), "현장" 단계 제거, 장비 이름은 등록 코드 발급 때 지정 (2026-12-18)
