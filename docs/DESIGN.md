# RemoteHub MVP 설계 (구현 계약)

PRD: `RemoteHub PRD.md`. 이 문서는 Server / Agent / Console 구현이 서로 맞물리기 위한 계약입니다. 메시지 정의는 `src/RemoteHub.Protocol/Protos/remotehub.proto`가 정본입니다.

## 확정된 결정

| 항목 | 결정 |
| --- | --- |
| DB | SQL Server (개발: `.\SQLEXPRESS`, Windows 인증), EF Core 10 마이그레이션 |
| 코덱 | MVP는 `jpeg-tiles` (변경 블록만 JPEG). `Frame.codec`으로 H.264 확장 여지 |
| 동시 접속 | 같은 PC에 제어 세션 1개만 (두 번째 제어 요청은 `busy`), 보기 세션은 PC당 최대 3개·사용자당 PC별 최대 2개 (넘으면 `busy`). 세션마다 Helper 프로세스가 캡처·인코딩하므로 현장 PC CPU 보호 목적, Helper는 `BELOW_NORMAL` 우선순위로 실행 |
| 접속 배너 | 끌 수 없음. 같은 화면에 여러 세션이 열리면 제어 배너는 맨 윗줄, 보기 배너는 그 아랫줄(모드가 바뀌면 줄도 바뀜) |
| 업데이트 서명 | 코드서명 인증서 없음 → 자체 RSA 키. Agent에 공개키 내장, `tools/sign-package.ps1`로 서명 |
| TLS | 개발용 자체서명 인증서(`tools/dev-cert.ps1`), 클라이언트는 인증서 SHA-256 지문(DER 전체, hex 대문자) pinning |
| 감사 로그 | append-only 테이블 (SQL 트리거로 UPDATE/DELETE 차단, 보존기간 설정 `Audit:RetentionDays`, 0 = 무기한) |
| REST vs WS | 인증·관리·조회는 HTTPS JSON REST, 실시간(제어/스트림/파일)은 WebSocket+Protobuf. 둘 다 443 하나 |
| 언어 수준 | net48/netstandard2.0은 C# 7.3, nullable 끔. net10은 latest |
| 규모 | 장비 50대·Console 10개 이하. 서버는 단일 인스턴스(토큰·세션·Presence가 메모리에 있음 → 이중화·부하분산 불가, 알려진 한계) |
| 감사 실패 | 중요 동작(세션 시작, 전원, SAS, 파일 업로드·조작, 관리 변경)은 감사 행을 못 쓰면 실행하지 않음(fail-closed, `audit_unavailable`). 로그인·세션 종료 등은 best-effort |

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
| POST | `/api/auth/login` | `{login,password}` → `{token, login, role}` |
| POST | `/api/auth/logout` | 토큰 폐기 + 그 토큰으로 연 원격 세션 종료(`SessionEnd{reason:"revoked"}`) |
| POST | `/api/auth/change-password` | `{currentPassword,newPassword}`. 성공 시 현재 토큰을 뺀 그 사용자의 다른 토큰 전부 폐기 + 그 토큰들의 원격 세션 종료(`revoked`) |
| POST | `/api/auth/verify-password` | `{password}` → 204 / 400 `invalid_credentials`. Console이 새 비밀번호를 묻기 전에 현재 비밀번호를 확인(변경 때 서버가 다시 확인). 로그인과 같은 IP당 횟수 제한을 `change-password`와 함께 적용 |
| POST | `/api/devices/{id}/file-jobs` | `{id,direction(upload\|download),count,paths}` 전송 작업 시작. control 권한 필요 |
| POST | `/api/devices/{id}/file-jobs/{jobId}/end` | `{result(completed\|cancelled\|failed),done,failed,cancelled,error}` 전송 작업 종료 |
| GET | `/api/tree` | `[{id,name}]` 그룹 목록 |
| GET | `/api/devices` | `[DeviceDto]` 모든 장비(보기는 전 계정 공통), 실시간 상태 포함. 제어 가능 여부는 `permission` |
| GET | `/api/devices/{id}` | `DeviceDto` |
| GET | `/api/me` | `{login, role, permissions:[{scope,scopeId,level}]}` |

`DeviceDto = {id, name, customerId, customerName, os, agentVersion, online, lastSeen, cpuPercent, memTotalBytes, memUsedBytes, disks:[{name,totalBytes,freeBytes}], loggedInUser, ipAddresses:[], monitors:[{index,name,x,y,width,height,primary}], activeSessions:[], revoked, permission:"control"|"view"}`

화면의 **그룹**은 코드·API·DB에서 `customer`다. 그룹은 선택 사항이고, 그룹이 없는 장비·등록 코드는 DB에서 NULL, API에서 `customerId: 0`, `customerName: ""`이다.

관리 (role = `Admin`만):

| 메서드 | 경로 |
| --- | --- |
| GET/POST/PUT/DELETE | `/api/admin/customers[/{id}]` `{name}` (DELETE: 그룹의 장비·등록 코드는 그룹 없음이 되고, 그 그룹의 제어 권한은 삭제) |
| PUT | `/api/admin/devices/{id}` `{name,customerId}` (0 = 그룹 없음, name은 전체 장비에서 유일, 겹치면 409 `name_taken`) |
| POST | `/api/admin/devices/{id}/revoke` (토큰 폐기 + 연결 끊기) |
| POST | `/api/admin/devices/{id}/reset-hardware` (고정된 하드웨어 식별값 삭제 + 복제 경고 해제 → 다음 접속 PC가 새로 고정. 204) |
| DELETE | `/api/admin/devices/{id}` |
| GET/POST | `/api/admin/users` `{login,password,role}` |
| PUT | `/api/admin/users/{id}` `{role,disabled}` |
| POST | `/api/admin/users/{id}/reset-password` `{newPassword}` |
| POST | `/api/admin/users/{id}/unlock` |
| GET/PUT | `/api/admin/users/{id}/permissions` `[{scope:"customer",scopeId,level:"control"}]` (scopeId 0 = 그룹 없는 장비. 보기는 전 계정 공통이라 `view`는 400. Admin 계정은 PUT 409 `admin_has_all`, 역할이 바뀌면 기존 권한 삭제) |
| GET/POST | `/api/admin/enroll-codes` POST `{customerId, deviceName, expiresHours}` → `{code, expiresAt}` (평문은 이때만). 이 코드로 등록한 PC의 이름 = deviceName (PC 이름 아님). 폐기되지 않은 장비나 미사용 코드가 이미 쓰는 이름이면 409 `name_taken`. 폐기된 장비의 이름이면 발급되고, 그 코드로 등록하면 그 장비가 되살아남(같은 id·감사 기록, 그룹은 코드의 것, 하드웨어 식별값은 새로 고정) |
| DELETE | `/api/admin/enroll-codes/{id}` |
| GET | `/api/admin/audit?from&to&deviceId&deviceName&actor&action&skip&take` (take ≤ 500, `deviceName`은 이름의 일부, `action` 끝의 `*`는 앞부분 일치) |
| GET | `/api/admin/audit/count?`(같은 필터) → `{total}` |
| GET/POST | `/api/admin/releases` POST multipart `version, package(msi), signature(b64), allGroups, groupIds` |
| PUT | `/api/admin/releases/{id}` `{allGroups, groupIds}` (대상 변경은 가장 최근에 올린 릴리스만. 이전 것은 빈 대상, 즉 배포 중지만 허용하고 그 밖에는 409 `not_latest`) |
| GET/PUT | `/api/admin/settings` `{agentProtectionPassword?}` (설정 시 PBKDF2 해시로 저장, 모든 Agent에 AgentConfig push) |

역할: `Admin`(전체 + 관리 메뉴), `User`(Permission 범위 내). 보기 전용 관리자 = Permission level이 전부 `view`인 `User`. Admin은 모든 장비 control.

### JSON 응답 형태 (관리 API, E2E 테스트로 확정)

- 오류: 항상 `{ "error": "<code>", "message": "..." }`. 주요 code: 401 `unauthorized`·`invalid_credentials` (잠긴 계정의 로그인도 `invalid_credentials`로 응답 — 계정 존재 여부 노출 방지. 잠금은 감사 `auth.locked`와 `GET /api/admin/users`의 `locked`로 확인), 403 `forbidden`, 400 `weak_password`(10자 미만)·`invalid_*`, 404 `not_found`, 409 `name_taken`·`login_taken`·`version_exists`·`not_latest`.
- id 타입: customer·user·enrollCode·release·audit = 정수, device·session = GUID 문자열. (Console은 모두 문자열로 보관하고 숫자처럼 보이는 id는 요청 본문에 숫자로 보냄. 서버는 웹 기본값이라 `"5"`도 수용)
- `GET /api/admin/customers` → `[{id,name}]`, POST(201)/PUT → `{id,name}`
- `PUT /api/admin/devices/{id}` → `{id,name,customerId}`, revoke/DELETE → 204
- `GET /api/admin/enroll-codes` → `[{id,customerId,customerName,deviceName,createdAt,createdBy,expiresAt,usedAt,usedByDeviceId}]` (사용 여부 = `usedAt != null`), POST → `{id,code,expiresAt}` (code 형식 `XXXX-XXXX-XXXX`)
- `GET /api/admin/users` → `[{id,login,role,disabled,locked,lockedUntil,createdAt}]`, POST(201) → `{id,login,role}`, PUT → `{id,login,role,disabled}`, reset-password/unlock → 204
- `GET/PUT /api/admin/users/{id}/permissions` → `[{scope,scopeId,level}]`
- `GET /api/admin/audit` → `[{id,at,actor,deviceId,deviceName,action,detail}]` (`detail`은 JSON 문자열, `deviceName`은 현재 장비 이름이며 삭제된 장비는 null → Console은 deviceId를 표시). `from` 포함, `to` 미포함(`at < to`) — Console은 종료일 다음날 0시(로컬)를 `to`로 보내 종료일을 포함시킴. `action`이 `*`로 끝나면 접두사 검색.
- `GET /api/admin/releases` → `[{id,version,size,sha256,allGroups,groupIds,createdAt}]` (sha256 소문자 hex), POST multipart 필드 `version`, `package`(파일), `signature`(base64), `allGroups`(`true`/`false`), `groupIds`(쉼표로 구분, 예 `0,3`) → 201 같은 형태, PUT `{allGroups,groupIds:[0,3]}` → 204. `groupIds`의 0 = 그룹 없는 장비, 빈 목록 = 아무에게도 배포하지 않음. 둘 다 없으면 400 `invalid_rollout`, 없는 그룹이면 400 `invalid_customer`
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
| `/ws/agent` | Device (+ `X-RemoteHub-Hardware-Id`) | Agent Control. 접속 직후 서버가 `AgentConfig` 보내고, 필요 시 `UpdateAvailable`. 하드웨어 식별값이 고정값과 다르면 409 |
| `/ws/console` | Bearer | Console Control. 접속 직후 서버가 권한 범위 전체 `DeviceStatus` 전송, 이후 변경 push. 장비 삭제는 `removed=true` → Console이 목록에서 제거. 접속 직후와 이름·그룹이 바뀔 수 있을 때만 `customer_id`와 `name`을 싣고, Console은 보고 있던 값과 다를 때만 그 장비를 다시 읽음. 다시 연결되면 Console이 `GET /api/devices`를 한 번 불러, 끊긴 동안 삭제된 장비를 목록에서 제거(조회에 실패하면 그대로 둠) |
| `/ws/relay?session_id=<id>` | Bearer(콘솔 측) 또는 Session(Agent 측) | Stream/File 중계 |

모든 WS 메시지는 binary, 메시지 하나 = `Envelope` 하나, 최대 `ProtocolInfo.MaxMessageSize`. 서버는 30초 주기 WS ping을 보내고 15초 안에 pong이 없으면 소켓을 끊음(`KeepAliveTimeout`, 반쯤 끊긴 피어 정리. `WsClient`는 수신 중 ping에 pong 응답). Console로의 `DeviceStatus` push는 기다리지 않는 fire-and-forget(느린 Console이 세션 시작·Agent 메시지 처리·정리 작업을 막지 않도록, 전송은 Console당 최대 10초 후 포기).

클라이언트(Agent·Console 공통)는 `RemoteHub.Protocol.Transport`를 씁니다:
- `WsClient.ConnectAsync(uri, headers, certPinHex, ct, proxy?)` → `IMessageTransport` (실패 시 `WsHandshakeException.StatusCode`, 401 = 토큰 무효, 409 = 다른 하드웨어(복제 PC))
- `new EnvelopeConnection(transport, channel, sessionId)` → `SendAsync(MsgType, IMessage, ct)` / `ReceiveAsync(ct)` (null = 종료)
- `CertPinning.Validate(cert, errors, pinHex)` → HttpClient의 인증서 검증 콜백에도 같은 함수 사용

## 흐름

### 등록·로그인 (AG-01, AG-05, SV-03)
1. MSI가 `SERVER_URL`, `CERT_PIN`, `ENROLL_CODE`를 `%ProgramData%\RemoteHub\agent.json`에 기록 (ENROLL_CODE는 등록 후 삭제).
2. 서비스 시작 → 토큰 없으면 `/api/agent/enroll` → 토큰을 DPAPI(LocalMachine)로 `%ProgramData%\RemoteHub\device.dat`에 저장. 저장된 토큰이 거부되고(401 삭제·폐기, 409 복제) `agent.json`에 새 등록 코드가 있으면 그 코드로 다시 등록한다(실패하면 기존 `device.dat` 유지). 저장된 토큰으로 연결되면 쓰지 않은 코드는 `agent.json`에서 지운다(나중에 폐기된 PC가 스스로 재등록하지 못하게).
3. `/ws/agent` 연결. 실패/끊김 시 1s→2s→4s…최대 60s 지수 백오프(±20% jitter). 401이면 토큰 폐기된 것 → 재시도는 계속하되 60s 간격.
   - 복제 PC 감지: 핸드셰이크에 `X-RemoteHub-Hardware-Id` = SHA-256 hex(SMBIOS UUID `Win32_ComputerSystemProduct.UUID` + `Win32_BIOS.SerialNumber`, 전부 0/F인 UUID·"To be filled by O.E.M." 같은 placeholder는 제외, 둘 다 없으면 헤더 생략 = 검사 안 함). 서버는 첫 값을 `Devices.HardwareId`에 고정(`WHERE HardwareId IS NULL` 조건부 갱신이라 동시 접속한 복제본 둘 다 고정되지 않음). 다른 값이면 accept 전에 409 → 원래 PC 연결은 유지, 감사 `device.conflict`(장비당 1시간에 1회), Presence의 충돌 플래그 → `DeviceStatus.hardware_conflict`/장비 목록 `hardwareConflict` → Console 장비 목록의 ID 아래와 상세 칸에 빨간 "복제 의심". Agent는 409를 오류 로그로 남기고 60s 간격 재시도. 메인보드 교체 등 정상 변경은 관리 > 장비 > "하드웨어 초기화"(감사 `admin.device.reset_hardware`).
   - 식별값 누락: Agent는 WMI 읽기 실패 시 재시도하고, 끝내 못 읽으면 헤더 없이 연결. 고정된 값이 있는 장비가 헤더 없이 오면 **허용**(부팅 직후 WMI 오류로 진짜 PC를 막지 않기 위해)하되 `DeviceStatus.hardware_id_missing` → Console "식별값 없음" 경고, 감사 `device.hwid_missing`(장비당 1시간에 1회). 복제본이 헤더를 빼고 숨을 수 있으므로 경고가 뜨면 확인 필요.
4. 10초마다 `Heartbeat`. 서버는 30초 무 heartbeat 또는 연결 종료 시 오프라인 처리. 모든 Console에 `DeviceStatus` push는 의미 있는 변화(온라인 전환, 로그인 사용자·모니터·IP·OS·버전·이름, 세션 변화) 때와, CPU·메모리 같은 지표만 바뀐 경우 60초에 1회. Console마다 전송 루프 하나가 장비별 최신 상태만 보냄(느린 Console에 전송 작업이 쌓이지 않음). `last_seen`은 1분마다 DB 저장(변경된 장비를 SaveChanges 한 번으로 일괄 갱신, 그 사이 삭제된 장비가 있으면 장비별 갱신으로 재시도). Housekeeping은 5초 루프(메모리 정리: presence·세션·토큰 타임아웃)와 1분 루프(DB: last_seen·지표 로그, 일 1회 감사 보존 정리)를 따로 돌려 DB 지연이 타임아웃 처리를 늦추지 않음.

### 원격 세션 (CO-02/03, SV-05)
1. Console → `/ws/console` `SessionRequest{device_id, kind=STREAM, mode, monitor}`.
2. 서버: 장비 확인(없음 → `not_found`, 폐기됨 → `revoked`), 권한(control/view), 온라인, 제어 단독(제어 세션 이미 있으면 `busy`)·보기 세션 상한(PC당 3, 사용자당 PC별 2 → `busy`) 검사 → Session 행 생성, 감사 `session.start` → Agent에 `SessionStart{session_id, agent_token, ...}` → Console에 `SessionResponse{ok, session_id}`.
3. Agent 서비스: kind=STREAM이면 활성 콘솔 세션에 Helper 실행 (`WTSGetActiveConsoleSessionId` → SYSTEM 토큰 복제 + `TokenSessionId` 설정 → `CreateProcessAsUser`, desktop `winsta0\default`). 인자: `--relay --server <url> --pin <hex> --session <id> --monitor <n> --mode control|view --admin <login> --proxy <url|"">` (agent.json의 proxy, 빈 값 = 직접 연결). 일회용 토큰은 명령줄이 아닌 환경변수 `REMOTEHUB_TOKEN`으로 전달(프로세스 생성 감사·EDR 로그에 남지 않도록, 썸네일 Helper도 동일). 로그인한 사용자가 없어도 실행(SYSTEM 권한으로 Winlogon 데스크톱을 따라가므로 로그인 화면을 보고 비밀번호를 입력할 수 있음). 콘솔 세션 자체가 없으면(세션 전환 중 등) `SessionEnd{reason:"no_user_session"}`.
4. Helper와 Console이 각각 `/ws/relay?session_id=` 연결 (Console은 세션을 요청한 것과 같은 Bearer 토큰이어야 함). 토큰이 무효면 401(Console은 로그아웃), 토큰은 유효하나 세션이 이미 끝났거나 자기 것이 아니면 404(Console은 `SessionEnd` 사유 표시). 서버가 양쪽을 짝지어 binary 그대로 전달. 상대가 60초 안에 안 오면 `timeout`. Console 쪽 relay 메시지는 그 토큰의 idle 타이머를 연장함.
5. Relay는 Envelope만 파싱: view 모드면 Console→Agent `IsInput` 타입과 파일(3xx) 메시지 폐기, `StreamSettings`는 monitor 값이 바뀌면 감사 `session.monitor_switch`.
6. 한쪽이 끊기면 다른 쪽도 닫고 Session.ended_at 기록, 감사 `session.end`, Control로 `SessionEnd` 통지. Helper는 연결이 닫히면 눌린 키와 마우스 버튼을 풀고 스스로 끝나며, Agent는 `SessionEnd` 뒤 1초를 기다려도 남아 있을 때만 강제 종료.
   - 장비 오프라인: Agent 제어 연결이 끊긴 채 30초(heartbeat timeout)가 지나면 그 장비의 모든 세션을 `agent_offline`으로 종료(짧은 재연결은 세션 유지).
   - 감사 실패: `session.start`를 못 쓰면 세션을 열지 않고 `audit_unavailable`.
7. Helper: 시작 시 `MonitorList`, 이후 `Frame`. 커서는 프레임에 그려 넣음(별도 메시지 없음). 첫 프레임과 `request_key_frame`/모니터 전환 시 key frame.
8. 권한 회수: 권한·역할 변경, 사용자 비활성화, 장비의 그룹 변경·그룹 삭제 직후 서버가 진행 중인 세션을 다시 판정해 더 이상 허용되지 않는 세션(FILE 포함)을 `revoked`로 종료. 세션을 연 관리자 토큰이 로그아웃·비밀번호 변경·만료(Console 없이 10분 미사용)로 무효가 되면 5초 주기 정리에서 `revoked`로 종료(만료도 `timeout`이 아닌 `revoked`).

### 특수키·전원 (CO-04, CO-06)
- Win, Alt+Tab 등은 Console이 `KeyEvent` 시퀀스로 보냄. Ctrl+Alt+Del은 Control `SasRequest` → 서버(control 권한 검사, 감사 `device.sas`) → Agent 서비스가 `SendSAS(FALSE)` (설치 시 `SoftwareSASGeneration=1` 정책 레지스트리 설정).
- 전원: `PowerCommand` → 서버 권한 검사·감사 `device.power` → Agent `ExitWindowsEx`/`InitiateSystemShutdownEx`(reboot), logoff는 활성 세션 `WTSLogoffSession`. 서버는 Console에 `CommandResult`. 감사(`device.sas`, `device.power`)를 못 쓰면 실행하지 않고 `audit_unavailable`.
- 재부팅 후 자동 재접속: Console 뷰어는 reboot 명령을 보낸 뒤 세션 종료를 받으면 "재접속 대기" 상태로 장비 online 전환(DeviceStatus push)을 기다렸다가 같은 mode/monitor로 SessionRequest 재전송 (최대 10분).
  - 로그인 화면에도 접속할 수 있으므로 장비가 온라인이 되면 사용자 로그인을 기다리지 않고 재전송. 서버는 Agent 재연결 시 이전 heartbeat의 `loggedInUser`를 비움(첫 heartbeat 전까지 재부팅 전 사용자가 보이지 않도록).
  - 재전송한 세션이 `no_user_session`으로 끝나면(콘솔 세션이 아직 없음, 또는 로그인 화면을 지원하지 않는 1.0.4 이하 Agent) "사용자 로그인 대기" → 다음 사용자 있는 DeviceStatus에서 재시도. 다른 사유로 끝나면 중단. Helper의 `MonitorList`를 받으면 완료.
- 연결이 끊긴 화면의 자동 재접속: 뷰어는 `agent_offline`, 또는 `peer_disconnected` 뒤 1분 안에 장비가 오프라인이 된 경우에 재부팅과 같은 방식으로(최대 10분) 기다렸다가 같은 mode/monitor로 다시 접속. 로그오프·제어권 회수·권한 회수처럼 장비가 온라인인 채 끝난 세션은 다시 접속하지 않음. 기다리는 중에 직접 "다시 연결"하면 자동 재접속은 취소.

### 썸네일 (CO-02)
Console `ThumbnailRequest` → 서버(view 이상 권한)가 upload_token 발급해 Agent에 전달 → 서비스가 Helper를 `--thumbnails --server --pin --token --request <id> --max-width <n> --proxy <url|"">`로 실행(썸네일 Helper는 동시에 1개만: 실행 중이면 새 요청은 로그만 남기고 버림 → 서버 20초 timeout) → Helper가 모니터별 JPEG를 `/api/agent/thumbnails`로 POST → 서버가 요청한 Console에 `ThumbnailResult` push. 20초 안에 안 오면 서버가 error로 응답. 장비당 진행 중인 Agent 요청은 1개뿐: 그 사이 들어온 요청(다른 Console 포함)은 Agent로 보내지 않고 같은 결과를 각자의 `request_id`로 받음(`max_width`는 첫 요청 값).

**그룹별 모니터링 화면** (Console 메뉴 보기 > 그룹별 모니터링): 그룹 하나, "그룹 없음" 또는 "전체"의 PC를 그룹·이름 순으로 3x3(9대) 페이지로 나눠 주 모니터 썸네일을 띄움. 위 썸네일 요청을 그대로 쓰며(서버 변경 없음, 스트림 세션·감사 행 없음) **보이는 페이지의 온라인 PC만** 갱신 주기(10/30/60초, 기본 30초)마다 요청하고 `max_width=640`. 자동 넘김(15/30/60초, 기본 꺼짐)을 켜면 페이지를 순환하며 넘어갈 때마다 그 페이지를 바로 갱신. 지난 썸네일은 Console 메모리에 남겨 페이지를 다시 열 때 먼저 보여 주고, 요청 실패 시에도 마지막 화면 유지 + 타일 아래 오류 표시. PC당 요청은 한 번에 1개(응답 대기 중이면 건너뜀), 페이지를 떠나면 그 페이지 요청은 취소. 장비 목록이 다시 불러와져도 그룹·페이지 유지(다시 요청하지 않음), 새로 보이거나 다시 켜진 PC는 다음 1초 틱에 요청. 오프라인 PC는 자리를 지킨 채 "오프라인" 표시, 타일 더블클릭 = 주 모니터 접속(제어 권한이 없으면 보기). 현장 PC 부하: 갱신 1회 = Helper 1회 실행(약 2~3초)이므로 30초 주기면 PC당 분당 2회.

### 파일 (FT-01, FT-02, SV-06)
- `SessionRequest{kind=FILE, mode=CONTROL}` (control 권한 필요) → Agent 서비스가 직접 `/ws/relay`에 Session 토큰으로 연결 (서비스 = SYSTEM 권한으로 파일 처리).
- 업로드: `FileUploadBegin` → Agent는 `<path>.rhpart` 크기로 `FileUploadReady{resume_offset}` (`.rhpart` 옆 `<path>.rhpart.sha256`에 기록된 최종 SHA-256이 이번 업로드와 같을 때만 이어받기, 다르거나 기록이 없으면 `.rhpart`를 지우고 0부터. 완료·해시 불일치 시 기록 삭제) → Console `FileChunk`(1 MiB) 순차 전송, 매 chunk `FileChunkAck` 받고 다음 (stop-and-wait) → 마지막 ACK 후 Agent가 전체 SHA-256 계산·비교, `.rhpart`→최종 이름, `FileComplete`. 검증 중 끊겨 두 세션이 같은 `.rhpart`를 검증하면 늦은 쪽에는 `.rhpart`가 없는데, 대상 파일의 해시가 같으면 성공으로 답한다.
- 다운로드: `FileDownloadBegin{offset}` → Agent `FileDownloadInfo{size,sha256}` 후 offset부터 chunk 전송, Console이 ACK → 끝나면 Console이 검증 후 `FileComplete`를 Agent로 보냄. Console은 로컬 `<local>.rhpart` 옆 `<local>.rhpart.sha256`에 원본 SHA-256을 기록하고, offset>0인데 기록이 없거나 이번 `FileDownloadInfo`의 해시와 다르면(원격 파일이 바뀜) `FileError{cancelled}`로 그 전송을 취소, 임시 파일을 지우고 0부터 다시 Begin. 완료·해시 불일치 시 기록 삭제.
- 전송 중 바뀌는 파일(로그): 시작 시점의 크기까지만 해시하고 보낸다. 그 뒤 늘어난 부분은 받지 않으며, 받은 파일은 시작 시점의 내용과 같다. 줄어들어 그 크기를 채울 수 없으면 `file_changed` 오류로 끝낸다.
- 끊기면(인계로 끝난 `taken_over`는 제외) Console이 새 FILE 세션을 열고 같은 경로로 다시 Begin → 이어받기. 장비가 `offline`이면 전송(폴더 전송 포함)은 "장비 복구 대기 중"으로 표시하고 3초마다 다시 요청하며 최대 10분 기다림(watchdog이 멈춘 Agent를 되살리는 데 약 6분). 목록·삭제 같은 단일 작업은 기다리지 않고 바로 오류.
- 같은 이름의 파일: 업로드는 `overwrite=false`로 시작해 Agent가 `exists`로 답하면, 다운로드는 시작 전에 로컬 파일을 보고 **덮어쓰기/건너뛰기/취소**를 묻는다(여러 개면 "모두 적용"). 취소는 그 묶음의 남은 전송도 멈춘다. Agent가 받아들인 뒤의 재시도와 재개는 묻지 않고 덮어쓴다.
- 응답 제한 시간: 응답 하나에 30초. 단 상대가 파일 전체의 SHA-256이나 하위 폴더 전체 목록을 만들어야 하는 응답(`FileDownloadInfo`, 업로드의 `FileComplete`, recursive 목록)과 recursive 삭제는 1시간. Agent는 메시지를 처리하는 동안에도 다음 수신을 걸어 두어 서버 ping에 답한다(아니면 약 45초 뒤 서버가 끊음).
- 동시 전송: 최대 3개, 나머지는 대기. 전송마다 FILE 세션을 따로 쓴다(Agent는 세션 안에서 메시지를 순서대로 처리하므로 한 세션으로는 병렬이 되지 않음). 모두 끝나면 세션 하나만 남긴다. 서버·Agent는 FILE 세션 수를 제한하지 않는다. 같은 대상으로 가는 전송은 중복해서 넣지 않는다.
- 전송 목록: 선택한 파일·폴더 하나가 한 줄(폴더 안의 현재 파일은 진행 창에만 표시). 진행·대기 중인 줄은 취소, 취소·실패한 줄은 재개(끝난 파일은 다시 보내지 않음). 한 번에 요청한 묶음이 모두 끝나면 결과 알림을 하나 띄운다(전부 취소하면 띄우지 않음).
- 파일 작업: 양쪽 목록 모두 새 폴더·이름 바꾸기·삭제·zip 압축. 원격 삭제는 바로 지우고, 로컬 삭제는 휴지통으로 보낸다(휴지통에 넣을 수 없는 항목은 Windows가 따로 묻는다). 드라이브 전체는 삭제·압축할 수 없고, 삭제는 Agent도 거부한다.
- zip 압축: 선택한 항목을 같은 위치의 새 zip 하나로 묶는다(`ZipPacker`, Console·Agent 공용). 원격은 `FileOp ZIP{path, paths}`로 Agent가 직접 만든다. 임시 파일(`<zip>.<guid>.rhpart`, 서비스가 죽어 남으면 업로드 조각처럼 7일 뒤 삭제)에 쓴 뒤 이름을 바꾸고, 같은 이름이 있으면 거부한다. 읽을 수 없는 파일이 하나라도 있으면 그 이름을 알리고 실패한다. 폴더 링크는 따라가지 않는다. 전송 목록에 한 줄로 올라가며(동시 3개에 포함) 응답 시간 제한은 없다. 취소는 세션을 닫는 것이고, 재개하면 처음부터 다시 만든다. 감사 `file.op`에 원본 경로(최대 50개)와 개수를 남긴다.
- 다운로드 전 로컬 디스크 여유 공간을 확인(부족하면 거부, 네트워크 경로는 확인하지 않음). 1초 넘게 걸리는 전송은 진행 창(진행률·속도·남은 시간·검사 단계·취소)을 띄운다. 취소해도 `.rhpart`는 남아 다음에 이어받는다.
- 폴더: 업로드는 Console이 로컬을 재귀 순회하며 `FileOp MKDIR` + 파일별 업로드, 다운로드는 `FileListRequest{recursive}` 후 파일별. Agent가 권한·입출력 오류로 읽지 못한 폴더와 따라가지 않은 폴더 링크는 `FileListResponse.skipped`에 경로로 담고, Console은 나머지를 받은 뒤 "완료 (읽지 못한 폴더 n개 제외)"로 알린다.
- Relay 감사: `file.upload`(UploadBegin: path,size,sha256), `file.download`(DownloadInfo), `file.complete`(ok,sha256), `file.op`(kind,path,new_path). `file.upload`·`file.op` 감사를 못 쓰면 서버가 그 메시지를 Agent로 넘기지 않고 Console에 `audit_unavailable` 오류 응답(`FileUploadReady`/`FileOpResult`).
- 전송 작업 단위 감사: 한 번 누른 업로드/다운로드가 작업 하나이고 `file.job_start`(방향, 항목 수, 선택한 경로. 한 번에 1000개를 넘으면 나머지는 건별 기록)와 `file.job_end`(정상완료/취소/실패, 항목별 개수, 첫 오류)만 남긴다. 작업이 열려 있는 동안 그 경로 아래의 `file.upload`·`file.download`·성공한 `file.complete`·MKDIR는 기록하지 않는다. 실패한 `file.complete`, 삭제·이름 변경·zip, 작업 경로 밖의 파일은 계속 건별로 기록. 작업 등록에 실패했거나 이전 Console이면 위의 건별 기록(fail-closed)이 그대로 적용된다. 하나라도 실패하면 실패, 실패 없이 취소가 있으면 취소. Console 연결이 2분 넘게 끊기거나, 시작 후 24시간이 지나거나, 서버가 멈추면 서버가 실패로 끝낸다(`console_disconnected`, `timeout`, `server_stopped`). 작업은 서버 메모리에만 있어 서버가 비정상 종료되면 종료 기록이 없다.
- **링크된 폴더:** Agent는 SYSTEM으로 쓰므로, PC 사용자가 폴더를 junction으로 바꿔 다른 곳에 쓰거나 지우게 할 수 있음. 그래서 업로드·삭제·이름 변경·폴더 생성·압축은 요청 경로와 실제 경로(`GetFinalPathNameByHandle`)가 다르면 언제나 거부하고 `linked_path`로 실제 위치를 알림(담당자가 일부러 만든 링크와 폴더에 마운트한 볼륨도 같음, 실제 위치에서는 됨). 대소문자, 8.3 이름, SUBST·네트워크 드라이브는 같은 경로로 봄. 아직 없는 경로는 가장 가까운 상위 폴더로 판단. 링크 자체의 삭제·이름 변경은 링크에만 적용. 네트워크 드라이브 안의 링크와, 실제 경로를 알려 주지 않는 볼륨은 검사하지 않음. 파일 삭제와 조각 쓰기는 확인한 핸들로 하고, 폴더·zip·빈 파일 생성, 이동·교체, 폴더 삭제에는 확인과 실행 사이에 짧은 틈이 남음. 버려진 업로드 조각의 자동 정리도 같은 규칙이며, 거부한 조각은 지우지 않고 로그에 남김. 업로드 조각(`.rhpart`)과 해시 기록(`.rhpart.sha256`)이 다른 이름도 가진 하드 링크면 내용을 바꾸기 전에 거부함(다른 파일의 내용이나 권한이 바뀌므로). 덮어쓸 대상 파일과 지울 파일은 이름에만 작용하므로 하드 링크여도 됨. 목록·다운로드는 검사하지 않음(`LinkGuard`).
- Agent 업로드 안전장치: 시작 시 남은 크기만큼 디스크 여유 공간을 확인(부족하면 거부), 기존 파일은 완료 시 `File.Replace`로 한 번에 교체, 7일 동안 이어받지 않은 `.rhpart`는 서비스가 삭제(`parts.list` 기록 기준).

### 터미널 (SV-08 원격 명령 실행)
- 대상: **Admin 역할만**(`SessionPolicy.Check`가 `forbidden`, 권한 회수 재판정에도 적용), `SessionRequest{kind=TERMINAL, mode=CONTROL}`(VIEW는 `invalid_request`). Console 장비 패널 "터미널" 버튼(Admin에게만 보임).
- Agent 서비스가 FILE과 같은 방식으로 직접 `/ws/relay`에 연결(`Channel.Terminal`)하고 **SYSTEM 권한**으로 `cmd.exe` 또는 `powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass`를 실행. 작업 폴더는 시스템 드라이브 루트.
- 메시지(4xx): Console `TerminalOpen{shell}`(셸 시작, 실행 중이면 기존 셸을 프로세스 트리째 `taskkill /T /F`로 끝내고 새로 시작 = 멈춘 명령 중단 수단) → `TerminalInput{text}`(한 줄, Agent가 CRLF를 붙여 stdin에 씀) → Agent `TerminalOutput{text}`(stdout·stderr, OEM 코드페이지로 디코드) / `TerminalExit{exit_code, error?}`(현재 셸이 스스로 끝났거나 시작 실패일 때만).
- PTY가 아님(Win7엔 ConPTY 없음, 리다이렉트된 stdio): Ctrl+C·전체 화면 프로그램(edit, 대화형 프롬프트 일부) 불가. cmd와 PowerShell 모두 현재 경로가 든 프롬프트와 입력한 줄을 셸이 직접 출력하므로 Console은 아무것도 덧붙이지 않음(PowerShell에 `-Command -`를 주면 프롬프트가 나오지 않음). Console 출력은 최근 200,000자만 유지, ↑/↓로 입력 기록.
- 감사(fail-closed): `terminal.open`(shell), `terminal.input`(**입력 전문**). 감사를 못 쓰면 서버가 그 메시지를 Agent로 넘기지 않고 `TerminalExit{error=audit_unavailable}` / `TerminalOutput`(안내 문구)로 응답. 출력은 기록하지 않음.
- 터미널 메시지는 TERMINAL 세션에서만 중계(다른 세션에서 보낸 4xx는 relay가 버림 → control 권한만 있는 사용자가 파일 세션으로 셸에 닿을 수 없음).
- 셸이 스스로 끝나면(`exit`) Console은 터미널 창을 닫는다. 셸을 시작하지 못한 경우는 이유를 보여주려고 열어 둔다.
- 세션이 끝나면(창 닫기·SessionEnd·Agent 연결 끊김) Agent가 셸 프로세스 트리를 종료. 한계: Agent 서비스가 비정상 종료되면 셸이 남을 수 있음(Job object로 보완 가능). 터미널 세션도 활성 세션이라 그동안 자동 업데이트 설치가 미뤄짐. 현장 PC에 접속 배너는 뜨지 않음(사용자 화면과 무관한 SYSTEM 세션).

### 자동 업데이트 (AG-06)
릴리스 서명은 UTF-8 `"<version>|<sha256 hex 소문자>"`에 대한 RSA 서명(`ReleaseSignature`) → 서명을 다른 버전 번호에 재사용할 수 없음. `tools/sign-package.ps1`이 MSI에서 ProductVersion을 직접 읽어 서명하고(안에 든 서비스 exe의 버전과 다르면 서명 거부. 그런 MSI는 설치돼도 Agent가 옛 버전으로 보고해 모든 PC가 실패로 나옴), 서버는 릴리스 등록 때 입력한 버전·해시와 서명이 맞는지 확인(불일치 시 거부). 서버는 MSI 내부를 열어보지 않음(서버 OS 미정).

배포 대상은 전체 또는 그룹 여러 개(그룹 없음 포함)이고 기본값은 전체(업로드할 때마다 전체로 돌아감). 아무것도 고르지 않으면 배포하지 않는다. 올린 뒤에는 릴리스 목록의 배포 대상 버튼에서 바꾸며, 가장 최근 버전만 바꿀 수 있다. 이전 버전은 대상을 비우는 것(목록의 배포 중지 버튼)만 되고 되돌릴 수 없다(2026-12-23 결정: 고친 새 버전을 시범 그룹에만 올린 동안, 결함 있는 이전 버전이 나머지 PC에 계속 나가지 않게). 서명은 `sign-package.ps1` 출력을 저장한 `signature.txt`를 골라 읽으며 버전도 함께 채운다. 서버는 장비의 현재 그룹이 대상에 든 Release 중 장비 버전보다 높은 가장 최신 것을 Agent 연결 시·릴리스 변경 시·장비의 그룹이 바뀔 때 `UpdateAvailable`로 보냄. 고른 것이 없으면 버전이 빈 `UpdateAvailable`을 보내, 배포를 중지했거나 대상에서 빠진 PC가 걸려 있던 재시도를 버리게 함(실패 기록은 그대로. 내려받는 중이면 설치하지 않고, 이미 설치를 시작한 PC는 멈출 수 없음). 그룹을 삭제하면 그 PC들은 그룹 없음으로 취급. 패키지 다운로드는 DB에서 스트리밍(전체를 메모리에 올리지 않음). Agent는 `updates\<random guid>\`(SYSTEM·Administrators 전용 DACL)로 다운로드 → 파일을 읽기 전용·`FileShare.Read`로 연 핸들로 읽어 SHA-256 확인 → 내장 공개키로 RSA 서명 검증 → 핸들을 쥔 채(쓰기·삭제·이름변경 불가) `upgrade.pending` 마커 기록 후 `%SystemRoot%\System32\msiexec.exe /i <msi> /qn /norestart` 실행 → msiexec 종료(최대 10분) 또는 업그레이드로 서비스가 멈출 때까지 핸들 유지 → 폴더 삭제. 실패(다운로드·검증 오류, msiexec 실패 코드 예: 1618 다른 설치 진행 중)는 로그를 남기고 1시간 뒤 같은 제공을 다시 시도(그 사이 새 제공이 오면 그쪽이 우선. 앞 제공을 처리하는 중에 온 제공도 1시간 뒤 시도하며, 기다리는 것은 마지막 제공 하나뿐). 같은 버전이 5번 실패하면 그 버전은 포기하고 다음 연결 또는 더 새 릴리스 때 다시 시도(매 재시도가 패키지 전체를 다시 받으므로).
- **x64만 지원(2026-12-23 결정, 32비트 PC 없음):** 릴리스는 플랫폼을 구분하지 않으므로 x64 MSI만 올린다. 32비트 PC가 대상이면 x64 MSI를 받아 Launch Condition에서 거부되고(`install` 실패로 보고, 옛 Agent는 계속 동작), 같은 버전의 x86 MSI는 `version_exists`로 등록할 수 없다. 32비트 PC는 배포 대상이 아닌 그룹에 두고 x86 MSI로 직접 업데이트한다(보호된 장비는 먼저 제거, 아래 "종료·제거 보호").
- **실패 기록과 보고:** 다운로드는 30분 안에 끝나지 않으면 `download` 실패로 셈(전송이 멈춘 연결이 다음 제공을 막지 않게). Agent는 마지막 실패를 `update-failure.json`에 저장하고 모든 `Heartbeat.update_failure`(버전, 단계 `download`/`verify`/`install`, msiexec 종료 코드, 횟수, 포기 여부, 시각)에 실어 보냄. 그 버전 이상이 되면 기록을 지움. 설치가 롤백되면 Windows Installer가 서비스를 다시 시작하므로, `upgrade.pending`에 적힌 버전이 지금 버전보다 높으면 설치 실패로 셈(종료 코드는 1분 뒤 msiexec 로그에서 읽음). 그래서 재시작 직후 서버가 다시 제공해도 1시간을 기다리고, 실패한 설치 때문에 생긴 재접속은 횟수를 되돌리지 않음.
- **롤백:** MSI는 `MajorUpgrade Schedule="afterInstallInitialize"`라 옛 버전 제거와 새 버전 설치가 한 트랜잭션. 새 버전 설치가 실패하면 옛 Agent가 되살아남(2026-12-22 VM 확인. 기본값이면 실패한 PC에 Agent가 남지 않음).
- **서버와 Console:** 서버는 실패마다 감사 `device.update_failed`를 한 번 기록(시각으로 중복 제거, 장비당 분당 최대 1회)하고 `DeviceDto.updateFailure`로 내려줌. Console 릴리스 목록은 장비 목록으로 `완료 n/m대`와 남은 PC·이유를 계산(인증 폐기 장비 제외). 1.0.8 이하 Agent는 실패를 보고하지 않아 이유가 "업데이트 대기 중"으로 보임.
- msiexec 상세 로그 `logs\update-<version>.msi.txt`는 7일 지나면(수정 시각 기준) 일일 로그와 함께 삭제. 서비스 시작 시 마커와 `updates\`를 정리.

설치는 서비스를 재시작해 진행 중인 세션(Helper·파일)을 끊으므로: 서버는 활성 세션(STREAM·FILE)이 있는 장비에는 `UpdateAvailable`을 보내지 않고, 그 장비의 마지막 세션이 끝날 때(`SessionEnd`를 Agent에 보낸 뒤) 다시 보냄. Agent도 msiexec 직전에 실행 중인 Helper·파일 세션이 있으면 패키지를 버리고 설치를 미룸(다운로드 중 시작된 세션 대비). 미룬 제공은 그 세션이 끝날 때 서버가 다시 보내고, Agent도 1시간 뒤 스스로 재시도(실패 횟수에 넣지 않음).

### 종료·제거 보호 (AG-07)
- 트레이 메뉴엔 종료 없음. 서비스는 SCM DACL로 Administrators의 stop 권한 제거(SYSTEM만 stop).
- 제거: ARP의 제거 버튼 숨김(`ARPNOREMOVE`). 모든 전체 제거(`REMOVE="ALL"`, 메이저 업그레이드의 구버전 제거 포함)에서 custom action이 `RemoteHub.Agent.Service.exe --verify-password "[UPGRADINGPRODUCTCODE]" "[UNINSTALL_PASSWORD]"` 종료코드로 검증.
  - 비밀번호는 마지막 인자이고 exe가 argv가 아닌 원본 명령줄에서 마지막 따옴표까지 그대로 읽음 → 따옴표·끝 역슬래시 포함 비밀번호도 안전.
  - `UPGRADINGPRODUCTCODE`는 public property라 `msiexec /x {PC} UPGRADINGPRODUCTCODE=…`로 누구나 넣을 수 있음 → 비밀번호 면제는 "GUID 형식 + 서비스가 직접 시작한 업데이트(`upgrade.pending`, 30분 이내)"일 때만. 관리자가 수동으로 새 MSI를 `msiexec /i` 하는 업그레이드는 보호된 장비에서 실패하므로, 먼저 `msiexec /x … UNINSTALL_PASSWORD=<pw>`로 제거 후 새로 설치(`%ProgramData%\RemoteHub`는 남으므로 재등록 불필요).
  - `protect.dat`은 AgentConfig를 받을 때마다 항상 기록(해시 또는 보호 없음 표식 `none`). device.dat(등록됨)이 있는데 protect.dat이 없으면 변조로 보고 제거 거부(fail-closed). 미등록 장비는 제거 허용.
  - 검사는 제거를 실행한 사용자의 토큰으로 돌기 때문에, 관리자 권한 없이 연 창에서는 데이터 폴더를 읽을 수 없음. 이때 파일이 없는 것으로 보고 통과시키지 않도록 폴더를 먼저 읽어 보고, 읽지 못하면 비밀번호가 맞아도 거부. 폴더가 실제로 없을 때만 미등록으로 봄. 자동 업데이트는 SYSTEM으로 실행되므로 영향 없음. 관리자가 새 MSI를 직접 실행하는 업그레이드는 보호가 없는 장비에서도 관리자 창에서 실행해야 함.
  - 한계: 이 보호는 **로컬 관리자에 대해서는 best-effort**. 관리자는 데이터 폴더를 직접 고치거나(마커·protect.dat 위조), 같은 UpgradeCode의 MSI를 만들거나, 소유권을 가져와 서비스를 지울 수 있음. 목적은 실수·일반 사용자에 의한 제거 방지.

### 보안 (SV-01, SV-02)
- 비밀번호: PBKDF2-SHA256 210,000회, 형식 `pbkdf2-sha256$<iter>$<salt>$<hash>` (Agent 보호 비밀번호도 동일 형식 → Agent에도 검증 코드 필요).
- 로그인은 아이디+비밀번호만(2026-12-16 결정: TOTP와 첫 로그인 비밀번호 변경 강제 제거). 비밀번호 유출 = 계정 탈취이며 Admin은 SYSTEM 터미널까지 가능(알려진 위험). 5회 실패 시 15분 잠금과 IP별 로그인 횟수 제한은 유지.
- 로그인 5회 연속 실패 → 15분 잠금. 관리자 토큰은 로그아웃(Console 종료 시 자동 로그아웃 포함)·폐기 전까지 유지. 절대 만료 없음. 열린 `/ws/console`이 있으면 Housekeeping이 5초마다 사용 중으로 갱신하고, Console 없이 10분 미사용(비정상 종료·네트워크 단절)이면 만료.
- 제어 세션(STREAM·CONTROL)은 Console의 키보드·마우스·클립보드 입력 없이 15분이 지나면 서버가 **보기 모드로 전환**(종료 아님, Ping은 입력 아님): `SessionModeChanged{mode=VIEW, reason="idle"}`를 Console·Helper에 보내고 감사 `session.mode_change`. 전환된 세션은 보기 세션으로 셈(다른 사람이 제어 가능). 뷰어의 "제어 다시 얻기" → `ControlRequest` → 서버가 control 권한과 다른 제어자 유무를 다시 검사해 `regained`(제어 복귀) 또는 `busy`(holder 표시)/`forbidden`/`audit_unavailable`(감사를 못 쓰면 보기로 되돌림, 그동안 입력은 Agent로 가지 않음). 보기·파일 세션은 해당 없음.
- 제어권 강제 회수: Admin이 `SessionRequest{takeover:true}`로 제어를 요청하면 기존 제어 세션과 **같은 사용자의 그 PC 파일 세션**을 `taken_over`로 종료(감사 `session.takeover`, detail `{sessionId, from}`)하고 새 세션을 염. 회수 판정과 새 세션 예약은 busy 검사와 같은 잠금 안에서 한 번에 처리. relay의 close 사유도 `taken_over`라서, 전송이 끊긴 Console은 자동으로 다시 시도하지 않고 대기 중인 전송까지 모두 취소한 뒤 이유를 표시(사용자가 [재개]하면 `.rhpart`로 이어받기). 보내던 중인 relay는(업로드·다운로드 모두) 사유가 나가기 전에 끊길 수 있으므로, Console은 제어 연결의 `SessionEnd{taken_over}`도 자기 창이 연 세션 id와 비교해 먼저 온 쪽에서 모두 멈춤. `SessionEnd`는 서버가 DB에 종료를 기록한 뒤 나가므로, 사유를 못 받았고 기록이 재시도 간격(1초)보다 늦으면 새 FILE 세션이 열려 `SessionEnd`가 올 때까지 전송이 이어질 수 있음(오면 그 세션도 닫음). Admin이 아니면 takeover 무시. 제어 `busy` 응답의 message는 `<login> 님이 제어 중입니다.` → Console은 Admin에게 강제 회수 확인 대화상자를 띄움.
- 뷰어: 제어 전환이 거절되거나 인계를 취소하면 Console이 이전 모드로 한 번만 다시 접속하고 이유를 상태 줄에 남긴다(그 사이 창을 닫았거나 새 접속이 시작됐으면 하지 않음). 연결이 없는 동안에는 화면을 어두운 막으로 덮고 상태를 그 위에 표시한다.
- 확인 창: 되돌리기 어려운 동작(장비 삭제·인증 폐기, 원격 파일 삭제, 역할 전환, 계정 비활성화, 보호 비밀번호 해제, 릴리스 업로드, 전송 중 창 닫기)은 결과를 적고 [아니요]가 기본 버튼이다.
- 로그인 엔드포인트 rate limit (IP당 분당 10회).
- 접속 IP: 요청 처리 중 쓰는 감사 행에는 detail `ip`를 기록. 리버스 프록시 뒤라면 `RemoteHub:KnownProxies`에 프록시 IP를 넣어야 그 프록시의 `X-Forwarded-For`만 신뢰(rate limit·감사 IP가 실제 클라이언트). 비워 두면(기본) forwarded 헤더 무시.
- 권한 수준 `control` = 그 PC의 SYSTEM 권한과 같음(파일 쓰기·전원·Ctrl+Alt+Del). Console 권한 화면에 경고 표시.
- 서버 인증서 pin: Agent는 pin **목록**(쉼표 구분)을 받아들임. 인증서 교체 전에 서버 설정 `RemoteHub:AgentCertPins`에 현재+다음 지문을 넣으면 `AgentConfig.cert_pins`로 내려가고, Agent는 지금 연결된 인증서가 목록에 있을 때만 agent.json에 저장. Console의 `certPin`도 목록이라 미리 넣어 둘 수 있음. 교체 절차는 `README.md` "서버 인증서 교체". 새 지문이나 주소를 받지 못한 PC는 클라이언트 setup의 "서버 정보 다시 적용"으로 고침(상태가 `cert_mismatch`·`unreachable`이고 `setup.json`이 `agent.json`과 다를 때만 보임, 설치된 exe의 `--write-config` 사용, 프록시·등록 유지). MSI는 `CERT_PIN`이 비어 있으면 설치 거부(Win7은 새 루트 CA가 없어 pin 없이는 검증 불가).
- 권한 판정(2026-12-21 결정): **보기는 모든 계정이 모든 장비에 가능**. 제어는 Admin이거나, 장비의 그룹에 대한 control 권한(그룹 없는 장비는 scopeId 0 "그룹 없음" 권한)이 있을 때만.
- 설정과 비밀값: 설치된 서버는 `%ProgramData%\RemoteHub Server\appsettings.json`(관리자와 서비스 계정만 접근, 환경 변수보다 우선, 함께 백업됨), 개발은 user-secrets.
- 첫 실행 부트스트랩: 사용자 0명이고 `RemoteHub:BootstrapAdmin`/`RemoteHub:BootstrapAdminPassword`가 있으면 Admin 계정 생성.

## 서버 설치 (`--setup`)
- 서버 setup이 관리자 권한으로 `RemoteHub.Server.exe --setup`을 실행하고 입력을 stdin JSON으로 넘김(비밀번호가 명령줄에 남지 않음). 결과는 stdout 마지막 줄의 JSON `{ok, certPin, adminCreated, error, warning, backup}`.
- 순서: 입력 검증 → DB에 이 버전이 모르는 마이그레이션이 있으면 거부 → (기존 DB면) 업데이트 전 백업 → 마이그레이션 → 서비스 계정 권한(`usp_GrantServiceAccount`) → 사용자가 없을 때만 최초 Admin → 인증서 → 설정 파일. 설정 파일이 있으면 설치된 것으로 보고, 기존 값은 바꾸지 않음.
- `%ProgramData%\RemoteHub Server\appsettings.json`은 Windows 서비스로 실행될 때만 읽음. DACL은 SYSTEM·Administrators 전체, 서비스 계정 읽기. 다른 계정이 미리 만든 폴더면 거부.
- 설정에 `Backup`이 없으면 `{Folder: D:\RH_Backup, Time: 02:00, KeepDays: 14}`를 넣고, 폴더를 SYSTEM·Administrators 전체, 서비스 계정·SQL Server 계정 수정 권한으로 만듦(인증서 개인키가 들어가므로 그 밖의 계정은 접근 불가). 디스크가 없으면 설치는 끝내고 결과의 `warning`으로 알림.
- 업데이트 전 백업은 정기 백업과 같은 형식의 `<yyyyMMdd-HHmmss>-before-update` 폴더(`Backup:Folder`, 없거나 쓸 수 없으면 데이터 폴더의 `backups`). 실패하면 업데이트하지 않음. 이름이 달라 정기 백업으로 세지도, 보관 기간으로 지우지도 않음. `usp_BackupBeforeUpdate`는 더 이상 쓰지 않음.
- setup의 업데이트 순서: 새 파일을 `RemoteHub Server.new`에 복사(서버는 켜진 채) → 서비스 중지 → `--setup` → 폴더 이름 바꾸기(옛 것은 `.old`) → 시작 → 443 응답 뒤 `.old` 삭제. 이름을 바꾸기 전이나 바꾸다 실패하면 옛 버전을 다시 시작함. 옛 버전도 시작할 때 모르는 마이그레이션이 있으면 스스로 멈추므로, 이미 바뀐 DB 위에서 돌지 않음. 되돌리기 절차는 `README.md` "업데이트 되돌리기".
- DB 초기화는 `BootstrapService`(hosted service)가 Kestrel보다 먼저 실행. 설계: `docs/superpowers/specs/2026-12-16-setup-design.md`.

## 백업과 상태 확인
- `BackupService`가 1분마다 확인해, 마지막 `Backup:Time` 이후 백업이 없으면 실행(꺼져 있던 시각의 백업은 시작할 때). `<yyyyMMdd-HHmmss>.partial`에 `BACKUP DATABASE … WITH CHECKSUM`, 설정, 인증서를 모은 뒤 이름을 바꿔 완료 표시, 그다음에만 `KeepDays` 지난 백업을 삭제하되 최신 `KeepDays`개는 날짜와 무관하게 남김(새 서버가 잃은 서버의 옛 백업을 복구 전에 지우지 않도록). 폴더가 setup이 만든 보호 폴더(관리자 소유, 상속 없음)가 아니면 백업하지 않음. 미래 날짜의 백업은 없는 것으로 봄. 실패는 이벤트 로그에 남기고 1시간 뒤 재시도.
- `GET /health`(로그인 없음, IP당 분당 30회): DB 조회(5초 제한)와 쓰기 시험, 마지막 백업 나이(26시간)를 `{database: ok|failed, backup: ok|failed|off}`로 응답, 하나라도 failed면 503. 다른 PC의 `tools/monitor-server.ps1`이 읽음. 쓰기 시험(`WriteProbe`)은 서버가 시작할 때와 1분마다 `Settings`에 약 80KB 행을 넣었다 롤백하며, 마지막 결과가 실패이거나 3분보다 오래됐으면 `database: failed`(디스크가 가득 차면 읽기는 되고 감사 기록만 막히므로). 요청은 결과만 읽고 직접 쓰지 않음.
- 복구는 `tools/restore-server.ps1`, 절차는 `README.md` "백업과 복구".

## 서버 재시작 (운영)
- 관리자 토큰·세션·Presence는 메모리에만 있음 → 재시작하면 **모든 Console이 로그아웃**(다음 연결에서 401 → 열린 뷰어·파일 전송·관리 창이 닫히고 로그인 화면, 비밀번호 재입력), 진행 중인 원격 세션·파일 전송은 끊김(업로드는 같은 파일을 다시 올리면 이어받기). Agent는 백오프(최대 60초) 후 재접속.
- 서버 업데이트·재부팅은 사용 시간 외(야간)에 공지 후 진행.
- 시작 시 이전 실행에서 열린 채 남은 `Sessions` 행(`EndedAt` NULL)을 `server_restart`로 닫고 감사 `session.end`를 기록.

## 감사 action 목록
Console은 코드 대신 한국어 이름을 보여 주고 같은 이름의 드롭다운으로 거른다(`Logic/AuditActions.cs`). action을 추가하면 이름도 함께 추가한다(테스트가 확인).

`auth.login`, `auth.login_failed`, `auth.locked`, `session.start`, `session.end`, `session.takeover`, `session.monitor_switch`, `device.power`, `device.sas`, `file.job_start`, `file.job_end`, `file.upload`, `file.download`, `file.complete`, `file.op`, `terminal.open`, `terminal.input`, `session.mode_change`, `device.hwid_missing`, `device.update_failed`, `admin.*`(관리 변경 전부: `admin.customer.create`, `admin.device.reset_hardware` 등), `device.enroll`, `device.enroll_failed`, `device.revoke`, `device.conflict`, `auth.password_change`.

## Agent 로컬 파일
- `%ProgramData%\RemoteHub`는 일반 사용자가 미리 만들어(소유자가 되어) 둘 수 있으므로, MSI(`LockDataDir` = `RemoteHub.Agent.Service.exe --secure-data-dir`, deferred·SYSTEM, `WriteAgentConfig` 전에 실행)와 서비스 시작 시 매번: junction/symlink 제거 → 폴더와 하위 전체 소유자 SYSTEM → 폴더 DACL 보호(SYSTEM·Administrators full만) → 하위 항목은 명시 ACE 없이 상속만. 신규 설치(`LockNewDataDir` = `--secure-new-data-dir`)에서는 폴더를 처음부터 잠긴 채 만듦(MSI의 `CreateFolder`는 `ProgramData`의 권한을 물려받아 잠글 때까지 열려 있으므로 쓰지 않음). 이미 있는 폴더의 소유자가 SYSTEM·Administrators가 아니거나 상위 권한을 상속하고 있으면(잠근 적 없음) 먼저 `RemoteHub.untrusted-<guid>`로 옮김: 다른 사람이 폴더나 그 안의 파일에 열어 둔 핸들은 권한을 잠근 뒤에도 유효하기 때문. 옮기지 못하면 설치 실패. 업그레이드·복구·서비스 시작 때는 옮기지 않음(그때의 다른 소유자는 관리자가 소유권을 가져간 경우이고, `device.dat`을 잃으면 안 됨). 제거 뒤 남은 폴더는 잠겨 있고 소유자가 SYSTEM이라 재설치에 그대로 쓰임. 확인 실패 시 서비스는 연결·등록·설정 기록·업데이트를 하지 않고 이벤트 로그에 오류를 남기며 60초마다 재시도.
- 파일 쓰기는 같은 폴더의 예측 불가 임시 이름(`<name>.<guid>.tmp`, CreateNew) → `File.Replace`/`Move`.
- `serverUrl`은 https만 허용(MSI `SERVER_URL`가 http면 설치 실패, Helper도 `--server` https만). 프록시 URL은 http 가능(TLS는 CONNECT 터널 안).
- MSI public property 중 `CERT_PIN`, `ENROLL_CODE`, `UNINSTALL_PASSWORD`는 Hidden(로그에 값 미기록).
- `%ProgramData%\RemoteHub\agent.json`: `{serverUrl, certPin, enrollCode?}`. MSI는 신규 설치와 업그레이드 때만 쓰고(`NOT Installed`) 복구 때는 쓰지 않음: 2024년 9월 이후 업데이트가 없는 Windows에서는 일반 사용자가 속성을 바꿔 복구를 실행할 수 있기 때문. 설치된 PC의 설정은 Agent setup(`--write-config`)으로 바꿈
- `%ProgramData%\RemoteHub\device.dat`: DPAPI(LocalMachine) 암호화 `{deviceId, deviceToken}`
- `%ProgramData%\RemoteHub\status.json`: 마지막 연결 결과 `{state, error, at}` (토큰·코드 없음). 클라이언트 setup이 설치 성공 여부를 판단할 때 읽음
- `%ProgramData%\RemoteHub\protect.dat`: 보호 비밀번호 해시 또는 `none`(보호 없음)
- `%ProgramData%\RemoteHub\update-failure.json`: 마지막 업데이트 실패(위 "자동 업데이트")
- `%ProgramData%\RemoteHub\upgrade.pending`: 서비스가 시작한 업데이트의 버전(제거 비밀번호 면제용, 30분 유효, 서비스 시작 시 삭제)
- `%ProgramData%\RemoteHub\updates\<guid>\`: 업데이트 MSI 임시 폴더
- `%ProgramData%\RemoteHub\logs\`: 일자별 로그, 7일 보관
- 설치 경로 `%ProgramFiles%\RemoteHub Agent\` (x86 OS는 x86 MSI)
- 서비스 이름 `RemoteHubAgent`, LocalSystem, 자동 시작, 실패 시 재시작
- 감시 서비스 `RemoteHubAgentWatchdog` (같은 exe `--watchdog`, LocalSystem, 자동 시작): 30초마다 `RemoteHubAgent`를 확인해 중지돼 있으면 시작, 실행 중인데 `%ProgramData%\RemoteHub\alive`가 5분 넘게 갱신되지 않으면(멈춤) 프로세스를 강제 종료하고 다시 시작. Agent는 하트비트(10초)와 재접속 시도(최대 60초 간격)마다 이 파일을 갱신하므로 네트워크 단절만으로는 재시작하지 않음(Agent가 스스로 재접속). 프로세스 시작 후 5분은 판정 유예, MSI 설치 중(`Global\_MSIExecute`)이나 `upgrade.pending` 30분 이내면 아무것도 안 함. 동작은 Windows 이벤트 로그(Application, 원본 RemoteHubAgentWatchdog)에 기록

## 보류한 개선
- **세션 종류별 "접속 중" 표시 (2026-12-21 보류).** 지금은 제어·보기·파일·터미널 세션이 하나라도 있으면 모두 "접속 중"으로 표시한다. 파일·터미널 세션도 `mode=CONTROL`이라 상세 칸의 "활성 세션"에 원격 제어와 똑같이 `control:<login>`으로 나와(`RelaySession.Label`) 구분되지 않는다. 하게 되면: "접속 중" 표시는 유지하고 종류를 덧붙인다(예: 목록 `● 접속 중 (터미널)`, 상세 `admin - 터미널`).
