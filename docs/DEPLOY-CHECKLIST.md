# 배포 전 결정사항과 할 일

기준: 2026-12-17, `main` `a7960ce`. 아직 어디에도 배포하지 않았다. 배포는 담당자가 지시할 때만 한다.

## 1. 결정할 것

추천은 제안이며 아직 확정된 것이 아니다. 정하면 "결정" 칸에 적는다.

| # | 항목 | 추천 | 이유 | 결정 |
| --- | --- | --- | --- | --- |
| 1 | 서버를 둘 PC와 주소 | 고정 IP보다 DNS 이름 | 모든 PC의 설정에 들어가 나중에 바꾸기 어렵다. 64비트 Windows 10 또는 Windows Server 2016 이상 필요 | |
| 2 | 현장에서 서버로 접속하는 방법 | 사내망·VPN만 허용 | 서버 setup에서 허용할 IP 대역을 꼭 입력해야 한다. 본사와 완전히 분리된 망은 그 안에 서버를 따로 둔다 | |
| 3 | 감사 로그 보관 기간 | 1년 (`Audit__RetentionDays=365`) | 지금은 무기한(0). SQL Server Express는 DB 크기 제한이 있다 | |
| 4 | DB 정기 백업 | 매일, 다른 PC나 디스크에 | 지금은 서버 업데이트 때만 백업한다. DB를 잃으면 계정과 장비 등록도 잃는다 | |
| 5 | 코드 서명 인증서 구매 | 시범 운영에서 백신이 막는지 보고 결정 | 없으면 "알 수 없는 게시자" 경고가 뜨고 백신이 막을 수 있다 | |
| 6 | 첫 시범 현장과 일정 | 사내 PC 몇 대 → 현장 1곳 | 문제가 생겨도 영향이 작다 | |
| 7 | 접속 배너를 끌 수 있게 할지 | 지금처럼 항상 표시 | 현장에서 원격 접속 중임을 알 수 있어야 한다 | |

## 2. 배포 전에 할 일

### 개발 쪽

- [ ] **업데이트 서명 키 교체 (첫 배포 전 필수).** 지금은 개발용 키다. 배포한 뒤에 바꾸면 이미 설치된 Agent가 새 업데이트를 거부한다.
  - 공개키: `src/RemoteHub.Protocol/ReleaseSignature.cs`, 개인키: `secrets/update-signing-key.xml`(git 제외)
  - 새 개인키는 이 PC 말고 안전한 곳에도 보관한다. 잃어버리면 업데이트를 서명할 수 없다.
- [ ] **Microsoft 오프라인 설치 파일 준비.** `ndp48-x86-x64-allos-enu.exe`(.NET 4.8), `SQLEXPR*.exe`(SQL Server Express x64)
- [ ] **설치 exe 다시 만들기.** 서명 키를 바꾼 뒤, 기존 `dist\Server`와 `dist\Agent`를 지우고 실행한다: `pwsh tools/build-setup.ps1 -Prereqs <폴더>`
  - 지금 `dist`의 exe는 위 두 파일이 빠진 작은 빌드라, .NET 4.8과 SQL Server Express가 이미 있는 PC에서만 쓸 수 있다.
- [ ] **Console 배포 폴더 만들기.** Console은 setup이 없어 폴더째 복사한다.
- [ ] **PRD "미결정 사항" 정리.** DB 종류(SQL Server), 같은 PC 동시 접속(제어권 가져오기), 장비 대수(50대 이하)는 이미 정했는데 목록에 남아 있다.

### 장비가 필요한 확인

- [ ] **설치 시험.** Windows 7 SP1 x86·x64, Windows 10, Windows 11, Windows Server에서 설치·업데이트·제거 (자세한 항목: `README.md` "새 버전을 배포하기 전 VM 확인").
  - 2026-12-17 Hyper-V VM으로 시작했다. 서버 VM과 Windows 11 Agent에서 설치, 재부팅 뒤 자동 재연결, 1.0.1 자동 업데이트, 마우스 제어를 시험했다. 키보드 입력은 확인 중이다.
  - 이 시험에서 찾은 문제 4건은 고쳤다: 연결 중 Agent 서비스가 멈추지 않아 MSI 업데이트 실패(1921), 연결 중 서버 중지 시 30초 뒤 비정상 종료, Console 시각 9시간 오차, 서버 정보 로그가 이벤트 로그에 안 남음.
  - 남은 것: Windows 11 키보드 입력, Windows 7·10·Server, 모든 OS에서 제거.
- [ ] **Windows 7 성능 측정.** 실제 현장 PC에서 `RemoteHub.Agent.Helper.exe --bench`. 기준은 10 fps 이상. 끝나면 `--bench` 코드(`Bench.cs`)를 지운다.
- [ ] **전체화면 확인.** 실제 원격 화면과 모니터 여러 대에서 막대 펼치기와 전체화면 동작

## 3. 배포할 때 순서

1. 서버 PC에서 `RemoteHubServerSetup.exe` 실행 → `setup.json`, `console.json` 저장
2. 관리자 PC의 `%APPDATA%\RemoteHub`에 `console.json`을 넣고 Console 폴더 복사
3. Console 관리 > 설정에서 **"Agent 보호 비밀번호"** 설정 (Agent를 제거할 때 필요, 현장 설치 전에)
4. 고객사·현장 등록, 계정별 권한 설정, 등록 코드 발급 (코드 1개에 PC 1대)
5. `dist\Agent`에 `setup.json`을 넣어 폴더째 현장에 전달 → `RemoteHubAgentSetup.exe` 실행

배포 후 주의할 점은 `README.md` "운영 주의"를 본다.

## 4. 급하지 않은 것

- Agent 서비스 테스트가 테스트용 포트 충돌(`HttpListenerException`)로 가끔 실패한다. 제품 동작과 관계없다.
- GitHub에 병합이 끝난 원격 브랜치가 남아 있다.
