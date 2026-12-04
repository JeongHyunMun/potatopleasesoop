# Potato Please Central 서버

`C:\Users\gusan\st\StardewSOOPBridge-Central`과 같은 구조의 후원 중앙서버다. 위치는 `d:\Potato Please\server`.
스타듀밸리 서버와 다른 점: 게임 서버가 없는 싱글플레이용이라 **스트리머 한 명 = AgentToken 하나**이고, 같은 토큰을 여러 게임 모드가 쓴다.

## 흐름

```
게임 모드 ── /api/agent/link/start ──> 로그인 주소 + 세션 키
   │ 브라우저로 pageUrl#k=세션키 열기, 스트리머는 loginUrl에서 SOOP 로그인
   ▼
연결 페이지(link.html, SOOP Chat SDK) ── 후원 이벤트 ──> /api/link/donation ──> jobs(PENDING)
게임 모드 ── /api/agent/poll {game} ──> 게임별 보상표로 계산한 job + 알림 ──> 지급 후 /api/agent/ack
```

- SOOP 토큰은 서버가 교환·갱신하고 AES-256-GCM으로 암호화해 저장한다. Client Secret은 브라우저에 가지 않는다.
- 후원자 닉네임은 알림 문구(메모리)에만 쓰고 디스크에 저장하지 않는다.
- 보상 계산은 poll 때 게임 ID(`game`)로 `config/rules/<game>.json`을 읽어서 한다. 파일을 고치면 재시작 없이 반영된다.
- 게임이 꺼져 있는 동안 쌓인 후원은 `JOB_MAX_AGE_MIN`(기본 60분)이 지나면 `REVIEW`로 바뀌어 지급되지 않는다.

## 설정

`server\.env`

| 키 | 설명 |
|---|---|
| `SOOP_CLIENT_ID`, `SOOP_CLIENT_SECRET` | SOOP 앱 정보 |
| `SESSION_SECRET` | 32자 이상. 세션 서명과 토큰 암호화 키의 바탕. 바꾸면 저장된 SOOP 토큰은 다시 로그인해야 한다 |
| `ADMIN_USERNAME`, `ADMIN_PASSWORD` | 최초 실행 때 최고 관리자 계정을 만드는 값 (이후 바꿔도 기존 계정은 그대로) |
| `DONATION_INGEST_TOKEN` | `/api/ingest/donation` 공용 토큰 |
| `PORT`, `HOST` | 기본 `47213`, `127.0.0.1` |
| `JOB_MAX_AGE_MIN` | 미처리 후원 보관 시간(분) |

`server\config\central.json`의 `publicBaseUrl`: 스트리머 브라우저가 접속하는 주소. **SOOP 앱의 Redirect URL = `publicBaseUrl` + `/oauth/callback`**
(로컬 테스트: `http://127.0.0.1:47213/oauth/callback`). 앱 Scope는 `broad_access_chatinfo`.

## 게임 모드용 API (헤더 `X-Agent-Token`)

| 메서드 | 경로 | 설명 |
|---|---|---|
| POST | `/api/agent/poll` | body `{ "game": "potato-please", "acceptJobs": true, "wait": true }`. 롱 폴링: `wait`이면 줄 것이 없을 때 최대 `LONG_POLL_MS`(기본 25초) 동안 응답을 붙잡고, 후원·알림이 들어오는 즉시 응답한다. 모드는 응답을 받자마자 다시 요청한다. 응답 `{ job: {id, kind, count, rewards:[{rewardType, amount}]} \| null, notices:[{kind, message}], rulesLoaded }` |
| POST | `/api/agent/ack` | `{ jobId, status: "COMPLETED" \| "RETRY" \| "REVIEW", message? }` |
| POST | `/api/agent/register` | 토큰 없이 호출. 새 AgentToken을 발급한다. 공용 설치 파일로 설치한 모드가 처음 켜질 때 부른다. 관리자 승인은 없다: F9로 SOOP 로그인하면 바로 후원을 받는다 |
| POST | `/api/agent/grants` | 직접 지급(F7) 목록. 보상표의 별풍선 개수 규칙(효과를 찾을 수 있는 것만)을 `{ count, label }`로 준다 |
| POST | `/api/agent/grant` | `{ game, count }` 직접 지급. 실제 후원과 같은 경로(보상표·룰렛)로 작업을 만든다. 승인된 연결만, 2초에 한 번. 관리자 페이지 "스트리머 직접 지급"에 3일 보관(`selfGrants`), 감사 로그에는 남기지 않는다 |
| POST | `/api/agent/unregister` | 모드 삭제(uninstall.bat). 이 연결과 SOOP 정보, 직접 지급 기록을 모두 지운다 |
| POST | `/api/agent/link/start` | 응답 `{ loginUrl, pageUrl, sessionKey }`. 모드는 `loginUrl`을 스트리머 브라우저로, `pageUrl + "#k=" + sessionKey`를 연결 페이지로 연다 |
| POST | `/api/agent/link/remove` | SOOP 연동 해제(F10). SOOP 토큰과 아이디·닉네임을 지운다. AgentToken은 남아서 F9로 다시 연동할 수 있다 (관리자 삭제는 AgentToken까지 폐기) |

`game`은 소문자, 숫자, `-`, `_`만 쓴다(최대 40자). 모드가 게임 중에는 계속 poll해야 연결 페이지가 유지된다(60초 안에 poll이 없으면 "게임 꺼짐"으로 보고 연결을 끊는다).

## 보상표 (`config/rules/<game>.json`)

```json
{ "rules": [ { "kind": "balloon", "min": 10, "reward": "spawnPotato", "per": 10, "max": 5 } ] }
```
`kind`: balloon, adBalloon, videoBalloon, sticker, battleMission, challengeMission, subscribe, subscribeRenew. 배열로 여러 개를 적을 수 있다(예: `["balloon", "adBalloon", "battleMission", "challengeMission"]`). 생략하면 모든 종류. `per`가 있으면 `floor(개수/per)`개, 없으면 1개. 규칙에 걸리지 않는 후원은 자동 완료된다. `reward` 이름은 게임 모드가 해석한다. 현재 `potato-please.json`은 자리표시 예시다.

## 관리자

`http://127.0.0.1:47213/admin`: 스트리머 등록(AgentToken 최초 1회 표시), 중지/삭제, 최근 작업과 재시도.

자동 가입 설정(`.env`): `SELF_REGISTER=false`로 끔, `REGISTER_PER_HOUR`(IP당 1시간 가입 수, 기본 5), 중지 = 403 `disabled`(모드가 기다림), 삭제 = 401 `unknown_token`(모드가 토큰을 지우고 다시 가입).

## 배포 (installer)

- 공용 패키지: `installer\make-package.ps1` (토큰 없음, 공개 배포 가능). 개인 패키지: `-Name 이름 -Token 토큰`.
- 스트리머는 zip을 풀고 `install.bat` → Steam에서 PLAY → 게임에서 F9로 SOOP 로그인. MelonLoader 0.7.3과 .NET 6 런타임은 설치 스크립트가 공식 배포처에서 받아 해시를 확인하고 설치한다.

## 실행과 테스트

```
cd "d:\Potato Please\server"
npm start
npm test
```

## 게임 모드 (`d:\Potato Please\mod\PotatoDonation`)

- MelonLoader v0.7.3 (게임: Unity 6000.3.11 IL2CPP). 빌드: `dotnet build -c Release` 후 `bin\Release\net6.0\PotatoDonation.dll`을 게임 `Mods\`에 복사.
- 설정: 게임 폴더 `UserData\PotatoDonation.json` (`ServerUrl`, `AgentToken`). 서버와 롱 폴링으로 연결하고, 지급 결과(ack)는 즉시 따로 보낸다.
- 키: F9 = SOOP 연동 시작(로그인 창 + 연결 페이지 Edge 앱 창), F10 두 번(5초 안) = SOOP 연동 해제, F7 = 직접 지급 창.
- 알림은 게임의 `SystemNoticeHUD`(`UIEventBus.Publish(SystemNoticeEvent)`)로 띄운다.
- 게임 화면(근무 중)일 때만 작업을 받는다(`acceptJobs`). 메뉴에서는 알림만 받는다.
- 보상(Effects.cs). 별풍선 개수와 설정은 `server/config/rules/potato-please.json`:

| 개수 | reward | 구현 |
|---|---|---|
| 1 | snow | 눈보라 연출(눈 파티클 양·옆바람·안개) + 추위 가속(BodyTemperature.outsideSecondsToFreeze ÷ chillFactor) |
| 2 | vegetableOrder | 게임 자체 채소 상자와 별도로, 후원이 올 때 플레이어 앞의 빈 바닥(막혀 있으면 조금 멀리·비스듬히·옆)에 후원 상자를 직접 놓음. 화면 상단 타이머. 제한시간 초과나 최소 개수 미달로 보내면 상자 제거 후 감자 증가(failPercent). 게임 보상·벌금 없음. params: seconds, failPercent, crate("CucumberCrate"/"CarrotCrate", 없으면 무작위) |
| 3 | machineBreak | 깎는 기계 걸림(TryJam), 호퍼가 비었으면 그 기계 전원 스위치 내림 |
| 4 | exhaust | 이동 속도 × factor |
| 5 | carousel | 시야를 초당 degreesPerSecond만큼 회전 |
| 6 | slipperyHands | 1초마다 확률로 잡은 물건 놓침(PhysicsGrabber.ForceRelease) / 깎던 감자 놓침(PeelSession.ForceEnd) |
| 7 | fine | EconomyManager.Fine(amount 루블) |
| 8 | puppyBoost | 강아지 깎기·이동 속도 × factor, 지치지 않음. 강아지가 없으면 기계 속도 × factor |
| 9 | ghost | 이동 속도 × factor |
| 10 | goldenHand | 잡은 감자·깎던 감자를 기계로 깎은 상태로 바꾸고 손으로 깎은 것으로 집계 |
| 11 | prize | EconomyManager.AddIncome(amount 루블) |
| 12 | potatoUp | 다 깎은 감자 × percent% 만큼 더미 증가 (PotatoPileActivator.RefillPile) |
| 13 | potatoDown | 다 깎은 감자 × percent% 만큼 더미 감소 (PotatoPileActivator.CullPile) |
| 17 | potatoAdd | 더미에 감자 count개 추가 (potatoUp과 같은 방식) |
| 18 | potatoRemove | 더미에서 감자 count개 제거 (PotatoPileActivator.CullPile) |
| 20 | potatoChat | seconds(기본 60)초 동안 시청자가 채팅에 정확히 "감자"를 치면 perChat개씩 감자 추가(max = 최대 개수, 0 = 무제한). 화면 왼쪽에 "추가한 감자 : N개"와 남은 시간. 연결 창(link.html)이 횟수만 1초마다 `/api/link/potato`로 보내고, 서버는 창이 열린 동안만 받아 poll 응답의 `potatoChat`으로 준다(메모리에만 보관) |
| 22 | magnetHand | seconds초 동안 반경 radius 안의 안 깎은 감자가 손앞으로 끌려옴 |
| 19 | coneVision | 고깔고깔 대작전. seconds초 동안 화면 가운데 감자 크기 원(radius)만 보이고 나머지는 검게, 화면은 흑백 (uGUI Canvas + URP Volume) |
| 20 | drunk | 만취. seconds초 동안 시야 출렁임(sway) + 시야각 출렁임(fovSwing) + 딸꾹 (PlayerLook.SetRotation, Camera.fieldOfView) |

- 관리자 페이지의 "테스트 별풍선"으로 실제 후원과 같은 경로로 시험할 수 있다.
- 게임 메서드 호출 관계는 `tools\isil`(Cpp2IL ISIL 덤프)와 `tools\isilcalls.ps1 <클래스> <메서드정규식>`으로 확인한다.
- 게임 클래스 목록: `d:\Potato Please\tools\dump\types.txt` (Il2CppPotatoPeeler 네임스페이스).

## 아직 안 된 것

- SOOP 로그인 교환과 SDK 채팅 연결의 실제 시험 (SOOP 앱 Redirect URL 등록 필요)
- 모드 게임 내 시험, 감자 스폰 등 추가 보상
- 외부 공개용 Caddy HTTPS 설정, 스트리머 계정별 개인정보 삭제 요청 처리 정책




