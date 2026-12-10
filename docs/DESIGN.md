# RemoteHub MVP 설계 (구현 계약)

PRD: `RemoteHub PRD.md`. 이 문서는 Server / Agent / Console 구현이 서로 맞물리기 위한 계약입니다. 메시지 정의는 `src/RemoteHub.Protocol/Protos/remotehub.proto`가 정본입니다.

## 확정된 결정

| 항목 | 결정 |
| --- | --- |
| DB | SQL Server (개발: `.\SQLEXPRESS`, Windows 인증), EF Core 10 마이그레이션 |
| 코덱 | MVP는 `jpeg-tiles` (변경 블록만 JPEG). `Frame.codec`으로 H.264 확장 여지 |
| 동시 접속 | 같은 PC에 제어 세션 1개만 (두 번째 제어 요청은 `busy`), 보기 세션은 여러 개 허용 |
| 접속 배너 | 끌 수 없음 |
| 업데이트 서명 | 코드서명 인증서 없음 → 자체 RSA 키. Agent에 공개키 내장, `tools/sign-package.ps1`로 서명 |
| TLS | 개발용 자체서명 인증서(`tools/dev-cert.ps1`), 클라이언트는 인증서 SHA-256 지문(DER 전체, hex 대문자) pinning |
| 감사 로그 | append-only 테이블 (SQL 트리거로 UPDATE/DELETE 차단, 보존기간 설정 `Audit:RetentionDays`, 0 = 무기한) |
| REST vs WS | 인증·관리·조회는 HTTPS JSON REST, 실시간(제어/스트림/파일)은 WebSocket+Protobuf. 둘 다 443 하나 |
| 언어 수준 | net48/netstandard2.0은 C# 7.3, nullable 끔. net10은 latest |

## 솔루션 구조

```
src/RemoteHub.Protocol        netstandard2.0  proto, Envelopes, WsClient(SslStream 위 RFC6455 클라이언트)
src/RemoteHub.Server          net10.0         ASP.NET Core minimal API + Kestrel WebSocket + EF Core
src/RemoteHub.Agent.Service   net48           Windows 서비스: 연결, heartbeat, 파일, 전원, 업데이트, Helper 실행
src/RemoteHub.Agent.Helper    net48 WinForms  사용자 세션: 캡처·인코딩, 입력, 클립보드, 배너·트레이, 썸네일
src/RemoteHub.Agent.Setup     WiX v5 (wixproj, WixToolset.Sdk 5.0.2)
src/RemoteHub.Console         net10.0-windows WPF (CommunityToolkit.Mvvm)
tests/RemoteHub.Protocol.Tests  net10.0 (WsClient는 Kestrel 테스트 서버로 검증)
tests/RemoteHub.Server.Tests    net10.0 (WebApplicationFactory, SQLEXPRESS 임시 DB)
tests/RemoteHub.Agent.Tests     net48
tests/RemoteHub.Console.Tests   net10.0-windows (ViewModel/서비스 로직)
```

## 엔드포인트

기본 주소 `https://<host>:443` (개발 `https://localhost:8443`). JSON은 camelCase.

### 인증 헤더

| 주체 | 헤더 |
| --- | --- |
| 관리자 (Console) | `Authorization: Bearer <adminToken>` |
| Agent 서비스 | `Authorization: Device <deviceToken>` |
| 세션 단위 Agent 측 (Helper, 파일 연결, 썸네일 업로드) | `Authorization: Session <agentToken>` (1회용, 60초) |

토큰은 32바이트 난수 base64url. 서버에는 SHA-256 해시만 저장(장비 토큰은 DB, 관리자 토큰·세션 토큰은 메모리).

### REST (Console)

| 메서드 | 경로 | 설명 |
| --- | --- | --- |
| POST | `/api/auth/login` | `{login,password,totp?}` → `{token?, totpSetupRequired, totpSetupUri?, pendingToken?, login, role, mustChangePassword}`. TOTP 미등록이면 `pendingToken`+`totpSetupUri` 반환, TOTP 필요한데 없으면 401 `totp_required` |
| POST | `/api/auth/totp/confirm` | `{pendingToken, code}` → 로그인과 같은 형태 (`token`, `login`, `role`, `mustChangePassword` 포함) |
| POST | `/api/auth/logout` | |
| POST | `/api/auth/change-password` | `{currentPassword,newPassword}` |
| GET | `/api/tree` | `[{id,name,sites:[{id,name,lines:[string]}]}]` 권한 범위만 |
| GET | `/api/devices` | `[DeviceDto]` 권한 범위만, 실시간 상태 포함 |
| GET | `/api/devices/{id}` | `DeviceDto` |
| GET | `/api/me` | `{login, role, mustChangePassword, permissions:[{scope,scopeId,level}]}` |

`DeviceDto = {id, name, siteId, siteName, customerId, customerName, line, os, agentVersion, online, lastSeen, cpuPercent, memTotalBytes, memUsedBytes, disks:[{name,totalBytes,freeBytes}], loggedInUser, ipAddresses:[], monitors:[{index,name,x,y,width,height,primary}], activeSessions:[], revoked, permission:"control"|"view"}`

관리 (role = `Admin`만):

| 메서드 | 경로 |
| --- | --- |
| GET/POST/PUT/DELETE | `/api/admin/customers[/{id}]` `{name}` |
| GET/POST/PUT/DELETE | `/api/admin/sites[/{id}]` `{customerId,name}` |
| PUT | `/api/admin/devices/{id}` `{name,siteId,line}` |
| POST | `/api/admin/devices/{id}/revoke` (토큰 폐기 + 연결 끊기) |
| DELETE | `/api/admin/devices/{id}` |
| GET/POST | `/api/admin/users` `{login,password,role}` |
| PUT | `/api/admin/users/{id}` `{role,disabled}` |
| POST | `/api/admin/users/{id}/reset-password` `{newPassword}` (다음 로그인 시 변경 강제) |
| POST | `/api/admin/users/{id}/reset-totp` |
| POST | `/api/admin/users/{id}/unlock` |
| GET/PUT | `/api/admin/users/{id}/permissions` `[{scope:"customer"\|"site",scopeId,level:"control"\|"view"}]` |
| GET/POST | `/api/admin/enroll-codes` POST `{siteId, expiresHours}` → `{code, expiresAt}` (평문은 이때만) |
| DELETE | `/api/admin/enroll-codes/{id}` |
| GET | `/api/admin/audit?from&to&deviceId&actor&action&skip&take` (take ≤ 500) |
| GET/POST | `/api/admin/releases` POST multipart `version, package(msi), signature(b64), rolloutPercent` |
| PUT | `/api/admin/releases/{id}` `{rolloutPercent}` |
| GET/PUT | `/api/admin/settings` `{agentProtectionPassword?}` (설정 시 PBKDF2 해시로 저장, 모든 Agent에 AgentConfig push) |

역할: `Admin`(전체 + 관리 메뉴), `User`(Permission 범위 내). 보기 전용 관리자 = Permission level이 전부 `view`인 `User`. Admin은 모든 장비 control.

### JSON 응답 형태 (관리 API, E2E 테스트로 확정)

- 오류: 항상 `{ "error": "<code>", "message": "..." }`. 주요 code: 401 `unauthorized`·`invalid_credentials`·`invalid_totp`·`totp_required`·`locked`·`invalid_pending_token`, 403 `password_change_required`(허용: `/api/me`, `/api/auth/logout`, `/api/auth/change-password`)·`forbidden`, 400 `weak_password`(10자 미만)·`invalid_*`, 404 `not_found`, 409 `name_taken`·`login_taken`·`has_children`·`version_exists`.
- id 타입: customer·site·user·enrollCode·release·audit = 정수, device·session = GUID 문자열. (Console은 모두 문자열로 보관하고 숫자처럼 보이는 id는 요청 본문에 숫자로 보냄. 서버는 웹 기본값이라 `"5"`도 수용)
- `GET /api/admin/customers` → `[{id,name}]`, POST(201)/PUT → `{id,name}`
- `GET /api/admin/sites` → `[{id,customerId,name}]`, POST(201)/PUT → 같은 형태
- `PUT /api/admin/devices/{id}` → `{id,name,siteId,line}`, revoke/DELETE → 204
- `GET /api/admin/enroll-codes` → `[{id,siteId,siteName,customerName,createdAt,createdBy,expiresAt,usedAt,usedByDeviceId}]` (사용 여부 = `usedAt != null`), POST → `{id,code,expiresAt}` (code 형식 `XXXX-XXXX-XXXX`)
- `GET /api/admin/users` → `[{id,login,role,disabled,mustChangePassword,totpEnrolled,locked,lockedUntil,createdAt}]`, POST(201) → `{id,login,role}` (생성 계정은 첫 로그인 시 TOTP 등록 + 비밀번호 변경 강제), PUT → `{id,login,role,disabled}`, reset-password/reset-totp/unlock → 204
- `GET/PUT /api/admin/users/{id}/permissions` → `[{scope,scopeId,level}]`
- `GET /api/admin/audit` → `[{id,at,actor,deviceId,action,detail}]` (`detail`은 JSON 문자열). `from` 포함, `to` 미포함(`at < to`) — Console은 종료일 다음날 0시(로컬)를 `to`로 보내 종료일을 포함시킴. `action`이 `*`로 끝나면 접두사 검색.
- `GET /api/admin/releases` → `[{id,version,size,sha256,rolloutPercent,createdAt}]` (sha256 소문자 hex), POST multipart 필드 `version`, `package`(파일), `signature`(base64), `rolloutPercent` → 201 같은 형태, PUT → 204
- `GET /api/admin/settings` → `{agentProtectionPasswordSet}`, PUT `{agentProtectionPassword}`: `""` = 해제, `null`/생략 = 변경 없음, 그 외 10자 이상 → 204
- Agent: `POST /api/agent/thumbnails` 성공 204, 토큰은 1회용(재사용 401). Agent가 보내는 `CommandResult`는 서버가 무시(콘솔의 CommandResult는 서버가 전달 직후 생성).

### REST (Agent)

| 메서드 | 경로 | 인증 | 설명 |
| --- | --- | --- | --- |
| POST | `/api/agent/enroll` | 없음 (등록 코드) | `{code, machineName, os}` → `{deviceId, deviceToken}`. 코드 1회성·만료 검사 |
| GET | `/api/agent/releases/{version}/package` | Device | MSI 다운로드 |
| POST | `/api/agent/thumbnails` | Session | body = protobuf `ThumbnailResult` (`application/x-protobuf`) |

### WebSocket

| 경로 | 인증 | 내용 |
| --- | --- | --- |
| `/ws/agent` | Device | Agent Control. 접속 직후 서버가 `AgentConfig` 보내고, 필요 시 `UpdateAvailable` |
| `/ws/console` | Bearer | Console Control. 접속 직후 서버가 권한 범위 전체 `DeviceStatus` 전송, 이후 변경 push |
| `/ws/relay?session_id=<id>` | Bearer(콘솔 측) 또는 Session(Agent 측) | Stream/File 중계 |

모든 WS 메시지는 binary, 메시지 하나 = `Envelope` 하나, 최대 `ProtocolInfo.MaxMessageSize`. 서버는 30초 주기 WS ping(keepalive) 사용.

클라이언트(Agent·Console 공통)는 `RemoteHub.Protocol.Transport`를 씁니다:
- `WsClient.ConnectAsync(uri, headers, certPinHex, ct, proxy?)` → `IMessageTransport` (실패 시 `WsHandshakeException.StatusCode`, 401 = 토큰 무효)
- `new EnvelopeConnection(transport, channel, sessionId)` → `SendAsync(MsgType, IMessage, ct)` / `ReceiveAsync(ct)` (null = 종료)
- `CertPinning.Validate(cert, errors, pinHex)` → HttpClient의 인증서 검증 콜백에도 같은 함수 사용

## 흐름

### 등록·로그인 (AG-01, AG-05, SV-03)
1. MSI가 `SERVER_URL`, `CERT_PIN`, `ENROLL_CODE`를 `%ProgramData%\RemoteHub\agent.json`에 기록 (ENROLL_CODE는 등록 후 삭제).
2. 서비스 시작 → 토큰 없으면 `/api/agent/enroll` → 토큰을 DPAPI(LocalMachine)로 `%ProgramData%\RemoteHub\device.dat`에 저장.
3. `/ws/agent` 연결. 실패/끊김 시 1s→2s→4s…최대 60s 지수 백오프(±20% jitter). 401이면 토큰 폐기된 것 → 재시도는 계속하되 60s 간격.
4. 10초마다 `Heartbeat`. 서버는 30초 무 heartbeat 또는 연결 종료 시 오프라인 처리, 변경 시 권한 있는 Console에 `DeviceStatus` push. `last_seen`은 1분마다 DB 저장.

### 원격 세션 (CO-02/03, SV-05)
1. Console → `/ws/console` `SessionRequest{device_id, kind=STREAM, mode, monitor}`.
2. 서버: 권한(control/view), 온라인, 제어 단독(제어 세션 이미 있으면 `busy`) 검사 → Session 행 생성, 감사 `session.start` → Agent에 `SessionStart{session_id, agent_token, ...}` → Console에 `SessionResponse{ok, session_id}`.
3. Agent 서비스: kind=STREAM이면 활성 콘솔 사용자 세션에 Helper 실행 (`WTSGetActiveConsoleSessionId` → SYSTEM 토큰 복제 + `TokenSessionId` 설정 → `CreateProcessAsUser`, desktop `winsta0\default`). 인자: `--relay --server <url> --pin <hex> --session <id> --token <agent_token> --monitor <n> --mode control|view --admin <login>`. 로그인 사용자 없음이면 `SessionEnd{reason:"no_user_session"}`.
4. Helper와 Console이 각각 `/ws/relay?session_id=` 연결. 서버가 양쪽을 짝지어 binary 그대로 전달. 상대가 60초 안에 안 오면 `timeout`.
5. Relay는 Envelope만 파싱: view 모드면 Console→Agent `IsInput` 타입과 파일(3xx) 메시지 폐기, `StreamSettings`는 monitor 값이 바뀌면 감사 `session.monitor_switch`.
6. 한쪽이 끊기면 다른 쪽도 닫고 Session.ended_at 기록, 감사 `session.end`, Control로 `SessionEnd` 통지.
7. Helper: 시작 시 `MonitorList`, 이후 `Frame`. 커서는 프레임에 그려 넣음(별도 메시지 없음). 첫 프레임과 `request_key_frame`/모니터 전환 시 key frame.

### 특수키·전원 (CO-04, CO-06)
- Win, Alt+Tab 등은 Console이 `KeyEvent` 시퀀스로 보냄. Ctrl+Alt+Del은 Control `SasRequest` → 서버(control 권한 검사, 감사 `device.sas`) → Agent 서비스가 `SendSAS(FALSE)` (설치 시 `SoftwareSASGeneration=1` 정책 레지스트리 설정).
- 전원: `PowerCommand` → 서버 권한 검사·감사 `device.power` → Agent `ExitWindowsEx`/`InitiateSystemShutdownEx`(reboot), logoff는 활성 세션 `WTSLogoffSession`. 서버는 Console에 `CommandResult`.
- 재부팅 후 자동 재접속: Console 뷰어는 reboot 명령을 보낸 뒤 세션 종료를 받으면 "재접속 대기" 상태로 장비 online 전환(DeviceStatus push)을 기다렸다가 같은 mode/monitor로 SessionRequest 재전송 (최대 10분).

### 썸네일 (CO-02)
Console `ThumbnailRequest` → 서버(view 이상 권한)가 upload_token 발급해 Agent에 전달 → 서비스가 Helper를 `--thumbnails --server --pin --token --request <id> --max-width <n>`로 실행 → Helper가 모니터별 JPEG를 `/api/agent/thumbnails`로 POST → 서버가 요청한 Console에 `ThumbnailResult` push. 20초 안에 안 오면 서버가 error로 응답.

### 파일 (FT-01, FT-02, SV-06)
- `SessionRequest{kind=FILE, mode=CONTROL}` (control 권한 필요) → Agent 서비스가 직접 `/ws/relay`에 Session 토큰으로 연결 (서비스 = SYSTEM 권한으로 파일 처리).
- 업로드: `FileUploadBegin` → Agent는 `<path>.rhpart` 크기로 `FileUploadReady{resume_offset}` → Console `FileChunk`(1 MiB) 순차 전송, 매 chunk `FileChunkAck` 받고 다음 (stop-and-wait) → 마지막 ACK 후 Agent가 전체 SHA-256 계산·비교, `.rhpart`→최종 이름, `FileComplete`.
- 다운로드: `FileDownloadBegin{offset}` → Agent `FileDownloadInfo{size,sha256}` 후 offset부터 chunk 전송, Console이 ACK → 끝나면 Console이 검증 후 `FileComplete`를 Agent로 보냄.
- 끊기면 Console이 새 FILE 세션을 열고 같은 경로로 다시 Begin → 이어받기.
- 폴더: 업로드는 Console이 로컬을 재귀 순회하며 `FileOp MKDIR` + 파일별 업로드, 다운로드는 `FileListRequest{recursive}` 후 파일별.
- Relay 감사: `file.upload`(UploadBegin: path,size,sha256), `file.download`(DownloadInfo), `file.complete`(ok,sha256), `file.op`(kind,path,new_path).

### 자동 업데이트 (AG-06)
서버는 최신 Release 중 `hash(deviceId) % 100 < rolloutPercent` 이고 장비 버전보다 높은 것을 Agent 연결 시·릴리스 변경 시 `UpdateAvailable`로 보냄. Agent는 다운로드 → SHA-256 확인 → 내장 공개키로 RSA 서명 검증 → `msiexec /i <msi> /qn /norestart` 실행(서비스가 MSI에 의해 재시작됨). 실패는 로그만, 다음 연결 때 재시도.

### 종료·제거 보호 (AG-07)
- 트레이 메뉴엔 종료 없음. 서비스는 SCM DACL로 Administrators의 stop 권한 제거(SYSTEM만 stop).
- 제거: ARP의 제거 버튼 숨김(`ARPNOREMOVE`). `msiexec /x … UNINSTALL_PASSWORD=<pw>` 일 때만 custom action이 `RemoteHub.Agent.Service.exe --verify-password <pw>` 종료코드로 검증. 해시는 AgentConfig로 받은 값을 로컬 보관, 미설정이면 제거 허용.

### 보안 (SV-01, SV-02)
- 비밀번호: PBKDF2-SHA256 210,000회, 형식 `pbkdf2-sha256$<iter>$<salt>$<hash>` (Agent 보호 비밀번호도 동일 형식 → Agent에도 검증 코드 필요).
- TOTP: RFC 6238, SHA1, 6자리, 30초, ±1 step. 비밀은 ASP.NET Data Protection으로 암호화 저장.
- 로그인 5회 연속 실패 → 15분 잠금. 관리자 세션 토큰 idle 30분 만료(슬라이딩), 절대 12시간.
- 로그인 엔드포인트 rate limit (IP당 분당 10회).
- 권한 판정: Admin → control. 아니면 Permission 중 장비의 site 또는 customer에 해당하는 최고 level. 없으면 접근 불가(목록에서도 숨김).
- 비밀값: `ConnectionStrings__Db`, `Kestrel__Certificates__Default__Path/Password`, `RemoteHub__BootstrapAdminPassword` 등 환경 변수/user-secrets.
- 첫 실행 부트스트랩: 사용자 0명이고 `RemoteHub:BootstrapAdmin`/`RemoteHub:BootstrapAdminPassword`가 있으면 Admin 계정 생성(다음 로그인 시 비밀번호 변경 강제).

## 감사 action 목록
`auth.login`, `auth.login_failed`, `auth.locked`, `session.start`, `session.end`, `session.monitor_switch`, `device.power`, `device.sas`, `file.upload`, `file.download`, `file.complete`, `file.op`, `admin.*`(관리 변경 전부: `admin.customer.create` 등), `device.enroll`, `device.revoke`.

## Agent 로컬 파일
- `%ProgramData%\RemoteHub\agent.json`: `{serverUrl, certPin, enrollCode?}`
- `%ProgramData%\RemoteHub\device.dat`: DPAPI(LocalMachine) 암호화 `{deviceId, deviceToken}`
- `%ProgramData%\RemoteHub\protect.dat`: 보호 비밀번호 해시
- `%ProgramData%\RemoteHub\logs\`: 일자별 로그, 7일 보관
- 설치 경로 `%ProgramFiles%\RemoteHub Agent\` (x86 OS는 x86 MSI)
- 서비스 이름 `RemoteHubAgent`, LocalSystem, 자동 시작, 실패 시 재시작
