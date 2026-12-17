# Skydive VCF Console (Windows)

VCF와 ANS(NSX·vDefend·Avi) 운영 화면을 **말이나 글 한 줄로 조작하는 내부망 전용 Windows 콘솔**입니다.
open-skydive의 Rust 코어(실시간 스트리밍·즉시 실행·영속 타임라인)를 그대로 쓰고, macOS 호스트 대신
Windows 호스트(UI Automation·SendInput)와 금융권 내부망에 맞춘 정책·감사 계층을 얹었습니다.

> ⚠️ 실제 마우스·키보드를 움직이는 에이전트입니다. 운영 환경에서는 먼저 **감독 모드**(`ui.confirmEveryAction`)로
> 검증하고, 변경 작업은 항상 승인 단계를 거치게 두세요.

## 무엇을 하나요

- **콘솔 조작**: vSphere Client, VCF Operations, SDDC Manager, NSX Manager, Avi Controller, VCF Automation 웹 콘솔을
  전용 Edge 창에서 읽고 클릭·입력합니다. "NSX에서 Down 상태 세그먼트 알려줘", "web-seg-01 세그먼트 만들고 저장 직전에 멈춰줘".
- **VCF/ANS 운영 프로필**: 콘솔별 메뉴 구조, VCF 9에서 SDDC Manager UI → VCF Operations 이전, "변경은 저장·Publish
  직전에 멈춤", "로그인 화면이면 사용자에게 넘김" 같은 운영 규칙을 시스템 프롬프트에 고정해 둡니다
  (`profiles/vcf-ans.prompt.md`).
- **런북**: 경보 요약, 응답 없는 호스트, 인증서 만료, DFW 미게시 변경, Avi VS·Pool 상태 등 15개 기본 런북.
  `console.json`의 `runbooks`에 조직 런북을 추가합니다.
- **HUD**: 화면 오른쪽 아래 항상 위 창. 실행 로그, 대상 창·주소와 허용 여부, 승인 카드, 런북, 콘솔 바로 열기.
  `Ctrl+Alt+Space`로 언제든 불러옵니다. 클릭·휠·키 입력을 하면 즉시 멈춥니다.
- **단계별 스크린샷 타임라인**: 명령, 매 화면 관측, 각 동작 직전(누를 대상에 빨간 테두리), 승인 요청, 사용자 개입·정지,
  결과마다 화면을 찍어 `0001_163012-345_command.jpg`처럼 순번·시각을 붙여 저장합니다. 각 사진은 감사 로그에 SHA-256과 함께
  기록되고, 같은 폴더의 `timeline.html`이 기록과 사진을 시간순으로 묶습니다. HUD의 📷로 그 시점 화면을, 카메라 버튼으로
  전체 타임라인을 봅니다.
- **운영 통제 (v0.5)**
  1. **읽기 전용 모드**: HUD 스위치 또는 `operations.readOnlyDefault`. 변경 승인 요청은 자동 거부, 입력은 검색·필터 칸에만.
  2. **변경 허용 시간대**: `operations.changeWindows`(예: `Mon-Fri 22:00-06:00`) 밖에서는 변경 승인 요청을 자동 거부.
  3. **승인 사유 필수 + 고위험 2인 승인**: 승인할 때 사유(변경번호 등)를 적어야 하고, Power Off·Delete·Decommission·Publish·재부팅 같은
     고위험 동작은 작업자와 다른 2차 승인자 ID가 필요. 모두 감사 로그에 기록.
  4. **워치독**: 목표당 시간(`goalTimeoutSec`, 기본 600초)·동작 수(`maxActionsPerGoal`, 기본 80) 초과 시 자동 정지.
  5. **민감정보 마스킹**: 감사 로그·Syslog·HUD·보고서에서 주민등록번호, 카드번호, `password=…` 같은 비밀값을 가리고,
     스크린샷의 암호 입력란은 검게 칠함(`audit.redactPatterns`로 정규식 추가).
  6. **SIEM 실시간 전송**: `audit.syslog`(`udp://…:514`, `tcp://…:601`)로 모든 감사 기록을 RFC 5424 Syslog로 전송.
  7. **명령 큐**: `Ctrl+Enter`(큐에 추가)로 여러 명령을 쌓아 차례로 실행. 실패·정지 시 큐를 멈추고 HUD에서 재개·삭제.
  8. **런북 매개변수**: 런북의 `{{이름:기본값}}`이 입력 폼으로 바뀜(세그먼트 이름, 호스트, Pool 등).
  9. **점검 보고서**: 세션의 명령·결과·소요 시간·동작·승인·스크린샷 목록을 Markdown으로 내보냄(⚙ → 보고서, `report.md`).
  10. **명령 기록·즐겨찾기**: 입력창에서 `↑`/`↓`로 이전 명령 호출, 기록 창에서 ★ 즐겨찾기.
- **실기 자체 시험 (v0.6)**: `SkydiveVcf.exe --selftest`가 NSX 세그먼트 화면을 본뜬 로컬 시험 페이지를 전용 Edge로 열고,
  LLM 없이 실제 UI Automation·마우스·키보드·화면 캡처로 20개 항목을 점검해 `report.html`(항목별 스크린샷)과 `report.json`을 남깁니다.
  내부망 PC에 설치한 직후 이 PC에서 콘솔이 정상 동작하는지 바로 확인하는 용도이며, CI(windows-latest)에서도 같은 시험을 돌립니다.
- **보안 통제 실체화 (v0.6)**: 고위험 동작의 2차 승인을 **Windows 자격 증명 창 + LogonUser로 실제 인증**(본인 계정 거부, 승인 그룹 지정 가능),
  관리 설정 파일을 일반 사용자가 쓸 수 있으면 에이전트를 시작하지 않음, 설정 파일 SHA-256을 감사 기록, 감사 로그를 **일자 간에도 체인**으로 잇고
  `--verify-audit <폴더>`가 모든 스크린샷 해시까지 재검사.
- **신뢰성 (v0.6)**: UI 트리 읽기 일시 오류 재시도, 페이지가 다시 그려져 사라진 요소를 역할·라벨·위치로 재획득, 로딩 중 안내,
  데이터그리드 행을 "셀 | 셀 | 셀" 라벨로 읽기, 가려진 웹 요소는 접근성 경로로도 누르지 않음, 에이전트 비정상 종료 시 자동 재시작(2·5·15초, 5분에 3회까지).
- **VCF/ANS 깊이 (v0.6)**: 변경 후 목록을 다시 열어 상태를 읽고 "검증: …"으로 보고하는 규칙, Edge 노드·BGP 요약·Fleet Management 경로 보강,
  런북 32개(일일 인프라 점검·주간 만료 점검 **세트**는 큐로 한 번에 실행), **변경 작업 결과서**(개요·설정 해시·명령별 결과와 검증·승인 내역과
  2차 승인 인증 여부·정책 거부·스크린샷 색인).
- **에이전트 포인터 (v0.7, upstream open-skydive 반영)**: 에이전트가 사용자 마우스를 빼앗지 않습니다.
  일반 Windows 컨트롤은 UI Automation 패턴으로 눌러 커서가 움직이지 않고, Edge 웹 화면은 실제 입력만 받으므로
  실제 클릭·휠 직후 커서를 사용자가 둔 자리로 바로 되돌립니다(약 15 ms 방문). 사용자가 마우스 버튼을 누르고 있는 동안은 누르지 않습니다.
  보라색 **에이전트 커서**(클릭 통과·항상 위·화면 캡처 제외)가 클릭·스크롤 지점으로 미끄러져 가서 어디를 누르는지 보여 줍니다.
  마우스를 **움직이기만 하는 것은 개입이 아닙니다**(클릭·휠·키는 여전히 즉시 정지). `ui.systemCursor: true`면 예전 방식
  (커서를 실제로 옮기고, 12 px 넘게 움직이면 정지)으로 돌아갑니다.
- **변경관리 체계 (v0.8)**
  - **변경 계획 승인**: 📋 **계획**(`Ctrl+Shift+Enter`)을 누르면 에이전트가 **읽기 전용으로** 화면을 조회해 현재 상태·번호 붙은 단계
    (콘솔 > 메뉴 경로·입력값)·검증·되돌리기·영향을 계획으로 씁니다. 운영자가 검토해 **승인**(사유 필수)하면 그 계획만 실행하고,
    **수정 요청**을 적으면 고친 계획을 다시 받습니다. 계획 본문의 SHA-256, 승인자·사유·실행 결과가 감사 로그와 결과서 **2.1 변경 계획**에 남습니다.
    `operations.requirePlan: true`면 승인된 계획 실행 중이 아닐 때 변경 승인 요청을 모두 자동 거부합니다.
  - **변경요청(CR) 번호**: HUD 상단에 ITSM 변경요청 번호를 넣습니다(형식은 `operations.changeTicket.pattern` 정규식, 예: ServiceNow `^CHG\d{7}$`).
    `changeTicket.required: true`면 번호 없이는 변경 승인·계획 승인이 거부됩니다. 번호는 명령·승인·계획 기록과 결과서·SIEM 전송에 함께 남습니다.
  - **증적 패키지**: ⚙ → **증적 패키지 만들기**가 결과서·이 세션의 감사 기록(행마다 SHA-256, seq 연속)·스크린샷·타임라인·manifest를
    zip 하나로 묶습니다(`%ProgramData%\SkydiveVCF\audit\evidence`). 감사 대응 시 `SkydiveVcf.exe --verify-evidence <zip>`이
    파일 해시, 감사 행 해시, 빠진 기록(seq 공백), 스크린샷 해시를 오프라인으로 검증합니다. manifest의 마지막 해시는 PC의 감사 로그 체인에서 찾을 수 있습니다.
  - 다듬기: 고해상도(150 % 등) 화면에서 에이전트 커서 크기 보정, 구형 Windows에서 화면 감시가 에이전트 커서를 화면 변화로 보지 않음,
    설정 파일 권한 점검이 상속된 일반 권한(GENERIC_WRITE 등)을 실제 파일 권한으로 해석하고 "수정·쓰기"처럼 읽기 쉽게 표시.
- **Claude Code 연동 (v0.9, [skydive-tandem](https://github.com/junhyeongkim2/skydive-tandem) 방식)**: Claude Code가 두뇌, 콘솔이 손입니다.
  `SkydiveVcf.exe --mcp-setup`이 Claude Code에 MCP 서버 `skydive-vcf`(`SkydiveVcf.exe --mcp`, stdio)를 등록하고
  VCF/ANS 운영 스킬(`~/.claude/skills/skydive-vcf/SKILL.md`)을 설치합니다. 도구: `skydive_status`, `skydive_observe`(화면을 텍스트로),
  `skydive_run`(작은 단계 하나, `expected_text`로 화면 검증), `skydive_result`, `skydive_cancel`, `skydive_jobs`, `skydive_report`.
  작업은 번호가 붙은 job으로 큐에 들어가 운영자가 콘솔을 쓰지 않을 때 하나씩 실행되고, 상태(`queued → running → awaiting_approval/plan_ready →
  completed/failed/rejected/cancelled/timeout`)와 다음 행동 힌트를 돌려줍니다. **승인 도구는 일부러 없습니다**: 변경 승인·2차 승인·계획 승인은
  HUD에서 사람만 합니다. 기본값은 망분리에 맞췄습니다: 조회(`inspect`)는 강제 읽기 전용, 변경은 계획(`plan`)으로만
  (`integrations.claudeCode.allowChanges=false`), 스크린샷은 보내지 않음(`screenshots=false`), 비밀 값이 든 작업은 거부.
  HUD에는 🤖 표시가 붙고 감사 로그에 `source: claude-code`가 남습니다. 콘솔은 실행할 때마다 새 토큰으로 `%LOCALAPPDATA%\SkydiveVCF\agent-link.json`을 쓰고
  종료 시 지웁니다(브라우저 요청은 거부). Claude Code 자체의 모델 연결(사내 승인 게이트웨이 등)은 별도로 정해야 합니다.
- **실행 방식: 실행 / 🧪 리허설 / 🧭 안내 (v0.9, Freefall·localdive·Altitude 참고)**: 리허설은 에이전트가 단계를 모두 정하되 입력은 보내지 않고
  대상만 링으로 표시하며, 승인이 필요한 지점을 기록합니다(런북 사전 점검). 안내는 눌러야 할 곳을 가리키고 메뉴 경로를 설명만 합니다(교육·질문).
- **빠른 명령 (v0.9, Freefall·Opensky 참고)**: "뒤로", "새로고침", "아래로 스크롤", "맨 위로", "다음 탭", "조금 더" 같은 말은 LLM 없이 즉시 실행합니다
  (정책·감사·스크린샷은 같음).
- **승인 카드 확대 화면 (v0.9, Opendive 참고)**: 누를 대상 주변을 잘라 승인 카드 안에 바로 보여 줍니다.
- **음성 인식도 내부망만 (v0.9, Freefall 참고)**: `network.requirePrivateLlm`이 STT 주소에도 적용됩니다.
- **실기 종단 시나리오 (v0.9)**: `--selftest`가 NSX 세그먼트 화면을 본뜬 시험 콘솔(인라인 추가, 커스텀 드롭다운, 기본 select, 확인 모달,
  비동기 상태, ⋮ 메뉴, 삭제 확인)에서 실제 코어와 시나리오형 시험 LLM으로 CR 없이 거부 → 계획 승인 → 생성 → 계획 없는 직접 변경 거부 →
  2차 승인 삭제 → 읽기 전용 조회 → 결과서·증적 검증까지 실제 Edge를 조작해 확인합니다(페이지가 직접 보고한 결과로 판정).
- **세션 만료 처리 (v0.10)**: 작업 도중 로그인 화면(암호 칸)이 새로 나타나면 콘솔 세션 만료로 보고 즉시 멈추고, HUD에 🔐 카드와 감사 기록
  (`login_required`)을 남깁니다. 운영자가 직접 로그인한 뒤 **이어서 계속**을 누르면(아직 로그인 화면이면 거부) 같은 작업을 현재 화면부터 이어 갑니다
  (승인된 계획 실행·계획 작성 중이었다면 그 상태로). Claude Code 작업은 그동안 `awaiting_login` 상태로 기다립니다.
- **백그라운드 상태 대기 (v0.10, 코어)**: NSX 실현·vCenter 작업·SDDC/Fleet 워크플로처럼 스스로 바뀌는 상태는 `wait`로 실제로 기다리며,
  기다린 턴은 단계 수(`llm.maxSteps`)에 넣지 않고 따로 60회로 제한합니다.
- **vSphere Client 실기 시나리오 (v0.10)**: `--selftest`가 vSphere Client를 본뜬 화면(인벤토리 트리, 탭, VM 1,500대 가상 스크롤 그리드,
  ACTIONS 메뉴, 2단계 스냅샷 마법사, Recent Tasks 진행률, iframe 스냅샷 목록, 세션 만료 로그인 화면)에서 스크롤로 VM 찾기, 계획 승인 스냅샷 생성,
  작업 중 세션 만료 → 정지 → 로그인 후 이어서를 실제 Edge로 확인하고, 요소 수천 개 화면의 관측 시간과 요소 상한도 잽니다.
- **웹 설정 화면 (v0.11)**: console.json을 메모장으로 고칠 필요 없이 탭별 양식으로 바꿉니다. 저장 전 연결 테스트(TLS·인증·모델),
  사내 CA 지문 확인 후 신뢰, 바뀌는 항목 확인 → UAC 관리자 승인 → 백업·감사 기록 → 콘솔 자동 재시작. 설정 오류가 있으면 실행 시 자동으로 열립니다.
- **음성(선택)**: 사내 Whisper 호환 엔드포인트(`/audio/transcriptions`)를 지정하면 🎤 버튼이 생깁니다.
  녹음을 시작하는 순간 에이전트가 화면을 미리 읽어 둡니다(warm-up).

## 구조

```
┌──────────── Windows PC (내부망) ─────────────────────────────────────────┐        ┌──────── 사내 LLM ────────┐
│ SkydiveVcf.exe                                                          │        │ VCF PAIS / vLLM          │
│  ├ HUD: 127.0.0.1 로컬 웹(토큰·Origin·Host 검사) → Edge 앱 창(항상 위)   │        │ OpenAI·Anthropic 호환    │
│  ├ 정책: 프로그램 허용목록 · 호스트 허용목록 · 주소창 가드 · 차단 단축키 │        └────────────▲─────────────┘
│  ├ UiaDesktop: UI Automation(COM) 캐시 트리 → 안정 ID → 관측            │                     │ HTTPS(사내 CA)
│  │             실제 클릭(웹)·UIA 패턴·SendInput(입력·키) → 실행          │                     │ 내부 주소만 허용
│  ├ 화면 감시(GDI 4fps, HUD 영역 제외) · 사용자 개입 감지(LL 후킹)        │   NDJSON stdio      │
│  ├ 감사 로그(해시 체인, %ProgramData%\SkydiveVCF\audit)                  │ ◀────────────▶ skydive-agent.exe
│  └ API 키: Windows 자격 증명 관리자 → 에이전트 환경 변수로만 전달          │     (Rust 코어, 같은 폴더)
└─────────────────────────────────────────────────────────────────────────┘
```

| 경로 | 내용 |
|---|---|
| `src/Skydive.Shared` | 프로토콜, `LiveSession`(macOS 호스트와 같은 규칙), `FrameDiffer`, 정책(`HostAllowlist`, `KeyChord`, `ConsoleConfig`, `AppPolicy`), 감사 로그, JPEG 인코더, 시뮬레이터 |
| `src/Skydive.Windows` | UI Automation COM 인터롭(Wine IDL로 vtable 순서 검증), `UiaDesktop`, `InputInjector`, `Win32Loop`(단축키·후킹·전경 창 추적), `ScreenWatcher`, `CredentialStore`, `HudWindow` |
| `src/Skydive.Console` | `SkydiveVcf.exe`: 로컬 HUD 서버(ASP.NET Core, 루프백 전용), `ConsoleHost`, 웹 HUD(`wwwroot`) |
| `tests/Skydive.Tests` | 의존성 없는 테스트 러너: 단위 + **실제 Rust 코어 + mock LLM** 통합 테스트 |
| `config/console.json` | 설정 견본 (엔드포인트 8개, 런북 15개) |
| `profiles/` | VCF/ANS 운영 프롬프트, 확인 게이트 위험어 |
| `scripts/` | `build.ps1`(패키징), `install.ps1`/`uninstall.ps1`, `test.sh`(Linux·macOS에서 전체 테스트) |

Rust 코어 변경점(`core/`): `SKYDIVE_PLATFORM=windows`(프롬프트를 ctrl/alt 단축키로), `SKYDIVE_PROMPT_EXTRA_FILE`(운영 프로필),
`SKYDIVE_RISKY_WORDS_FILE`(위험어 추가), `SKYDIVE_CA_FILE`(사내 CA)·OS 인증서 저장소 신뢰, `SKYDIVE_NO_PROXY`,
Windows 단축키 허용목록·민감 앱 목록, `alt+left`/`f5` 화면 전환 인식. 기존 macOS 동작은 바뀌지 않습니다.

## 안전 장치

| 계층 | 동작 |
|---|---|
| 사내 LLM 강제 | `llm.baseUrl`이 공인 IP이거나 DNS가 외부 주소로 풀리면 시작하지 않음(`network.requirePrivateLlm`). 평문 HTTP는 명시적으로 허용해야 함 |
| 프로그램 허용목록 | 기본 `msedge`, `chrome`만 관측·조작. 셸·원격 셸(PowerShell, cmd, Terminal, PuTTY, MobaXterm, mstsc, VMRC), 관리 도구, 자격 증명 저장소, IDE는 **설정으로도 허용 불가** |
| 호스트 허용목록 | 브라우저 주소가 `network.allowedHosts`(도메인·와일드카드·CIDR) 밖이면 페이지 내용을 LLM에 보내지 않고, 그 페이지에서는 주소창·뒤로 가기로 벗어나는 동작만 허용. 주소를 못 읽으면 거부(fail-closed). `edge://settings` 등 브라우저 내부 페이지도 차단 |
| 동작 직전 재검사 | 관측 후 페이지가 바뀌었을 수 있으므로 클릭·입력 직전에 프로그램과 주소를 다시 확인 |
| 주소창 가드 | 주소창에는 허용 호스트의 전체 URL만 입력 가능(검색어 입력 차단) |
| 암호 필드 | 암호 필드에는 입력하지 않음. 로그인은 사용자가 직접 |
| 단축키 하드 블록 | Win 키 조합, Ctrl+Alt+…, Ctrl+Shift+Esc, Alt+Tab, Alt+F4는 승인해도 보내지 않음 |
| 확인 게이트 | 코어 위험어(삭제·전송 등) + VCF 위험어(Apply, Save, Publish, Power Off, Maintenance Mode, Remediate, 적용, 재부팅 …). 승인 카드의 기본 버튼은 **거부** |
| 감독 모드 | `ui.confirmEveryAction: true`면 모든 동작을 승인 후 실행 |
| 사용자 개입 | 실제 마우스·키보드 입력이 들어오면 즉시 일시정지, 늦게 도착한 동작은 실행하지 않음 |
| 운영 통제 | 읽기 전용, 변경 허용 시간대, 승인 사유, 2인 승인(기본: 2차 승인자가 Windows 자격 증명 창에서 직접 로그인 → LogonUser 검증, 본인 계정 거부, 승인 그룹 확인. 암호는 비관리 메모리에서 즉시 지움), 워치독, 민감정보 마스킹 |
| 설정 보호 | `%ProgramData%` 관리 설정을 일반 사용자(Users·Authenticated Users·Everyone·INTERACTIVE)가 쓸 수 있으면 에이전트를 시작하지 않음. 실행마다 설정 SHA-256을 감사 기록 |
| 감사 무결성 | 일자 파일 사이도 체인으로 연결(하루치 파일 삭제·교체 감지), `--verify-audit <폴더>`가 모든 날짜와 스크린샷 해시를 재검사 |
| 감사 | 명령, 모든 동작(대상 역할·라벨, 앱, URL), 승인 요청과 응답, 거부, 결과를 일자별 JSONL로 기록. 줄마다 이전 줄의 SHA-256을 이어 붙여 삭제·수정 시 `--verify-audit`가 감지. 사용자는 파일 생성·추가만 가능(삭제 불가 ACL) |
| 스크린샷 | 기본은 작업 대상 창만 촬영하고 HUD 영역은 지움(`recording.scope`). 사진은 감사 폴더 `shots\날짜\세션\`에 저장되며, 감사 로그의 SHA-256로 교체·삭제를 확인할 수 있음 |
| HUD 보호 | 127.0.0.1에만 바인딩, 실행마다 바뀌는 토큰, Host·Origin 검사(DNS rebinding·CSRF 차단), CSP |
| 키 보관 | API 키는 Windows 자격 증명 관리자(사용자·PC 한정). argv·로그·메시지에 남기지 않음 |

한계: 키워드·규칙 기반이라 모든 위험을 잡지 못합니다. 같은 사용자 권한의 악성 프로세스는 막지 못합니다.
감사 로그는 변조 **감지**용이므로 SIEM(Splunk UF, syslog 등)으로 실시간 전송하기를 권장합니다.

## 빌드 (인터넷이 되는 빌드 PC 또는 GitHub Actions)

필요: Windows 10/11 x64, Rust stable(MSVC), .NET 8 SDK.

```powershell
cd open-skydive\windows
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
# → windows\dist\SkydiveVCF-0.11.0-win-x64.zip (+ SHA256)
```

- 테스트(코어 + C# 단위 + 실제 코어·mock LLM 통합)를 먼저 돌리고, 콘솔을 self-contained 단일 파일로 게시합니다.
  대상 PC에 .NET 런타임이 필요 없습니다.
- 사내 NuGet 미러를 쓰려면 `-NuGetSource https://nexus.bank.local/repository/nuget/`, 반입한 crate로 빌드하려면
  `cargo vendor` 후 `-CargoOffline`.
- GitHub에 올리면 `.github/workflows/windows-console.yml`이 Linux에서 테스트하고 Windows에서 zip을 아티팩트로 만듭니다.

zip과 SHA256 값을 반출·반입 절차에 따라 내부망으로 옮깁니다.

## 실기 자체 시험

설치한 PC(또는 빌드 PC)에서 LLM 없이 Windows 쪽 동작을 점검합니다. 몇십 초 동안 Edge 창이 열리고 마우스가 움직이니 손을 떼고 기다리세요.

```powershell
& "$env:ProgramFiles\SkydiveVCF\SkydiveVcf.exe" --selftest | Out-Host
# → %LOCALAPPDATA%\SkydiveVCF\selftest\<시각>\report.html  (종료 코드 = 실패 항목 수)
```

점검 항목: 전용 브라우저 실행, UIA 관측(버튼·필터·링크·체크박스·암호 필드), UIA 응답 시간, 주소 읽기·허용 판정, 데이터그리드 행 라벨,
실제 마우스 클릭, **에이전트 포인터(클릭 후 사용자 커서 제자리·에이전트 커서 표시)**, 한글 포함 텍스트 입력, 체크박스 상태, 필터 입력+Enter, 스크롤, **가려진 버튼 거부**, **암호 필드 입력 거부**,
**Win+R 차단**, **주소창 외부 주소 거부**, **허용 목록 밖 페이지 차단과 뒤로 가기만 허용**, 화면 변화 감지, 스크린샷 캡처, 자격 증명 관리자,
입력 감시 후킹, 관리 설정 파일 권한, 사내 LLM 연결(참고). 시험 페이지의 접근성 트리와 이벤트는 이 저장소에서 Chrome으로 확인했습니다.

## 설치 (관리자 PowerShell)

인터넷(github.com)이 되는 Windows 서버라면 한 줄로 받아서 설치합니다. 자체 시험을 통과한 최신 빌드를 받아 SHA-256을
확인한 뒤 `install.ps1`을 실행하며, 같은 명령으로 업데이트합니다 (기존 설정·감사 로그 유지, 실행 중인 콘솔은 종료).

```powershell
irm https://raw.githubusercontent.com/lcscom/vcf-skydive/main/windows/scripts/get.ps1 | iex
```

인터넷이 막힌 내부망 PC는 [Releases](https://github.com/lcscom/vcf-skydive/releases/latest)의 `SkydiveVCF-win-x64.zip`을
반입해 설치합니다.

```powershell
Expand-Archive SkydiveVCF-win-x64.zip C:\Temp\SkydiveVCF
cd C:\Temp\SkydiveVCF
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

설치 위치: 프로그램 `%ProgramFiles%\SkydiveVCF`(사용자 읽기 전용), 관리 설정 `%ProgramData%\SkydiveVCF\console.json`
(관리자만 수정), 감사 로그 `%ProgramData%\SkydiveVCF\audit`. 제거: `scripts\uninstall.ps1` (`-Purge`면 설정·감사 로그까지).

### 설정 화면 (메모장 불필요)

시작 메뉴 **Skydive VCF Console**로 실행합니다. 설정에 오류가 있으면(설치 직후의 예시 주소 포함) **설정 화면이 자동으로
열립니다**. 이후에는 HUD의 ⚙ → **설정 열기**.

| 탭 | 내용 |
|---|---|
| AI 모델 서버 | PAIS/vLLM 주소·API 형식·모델, **인증 없음 / API 키**, 사내 CA, 프록시·평문 HTTP, 단계·토큰 한도 |
| 음성 입력 | Whisper 등 STT 주소·모델·언어 |
| 콘솔 바로가기 | vCenter·NSX·Avi 주소 표 (추가·삭제·순서·접속 확인) |
| 네트워크·프로그램 | 허용 호스트, 내부망 전용 규칙, 조작 허용·차단 프로그램, 실행기 |
| 운영 규칙 | 승인 사유·계획 승인·2차 승인 단어·변경 허용 시간·변경요청 번호·한도 |
| 기록·감사 | 감사 폴더·SIEM(syslog)·가림 패턴, 스크린샷 범위·품질 |
| Claude Code 연동 / 화면 / 런북 / 전체 JSON | MCP 연동 권한, HUD·커서, 런북 편집, 파일 전체 직접 편집 |

- **연결 테스트**: 저장 전 값으로 실제 요청을 보냅니다 — 내부망 주소 확인 → TLS → `/models`(인증 없음이면 헤더 없이) →
  모델 이름 존재 → 짧은 응답 1회. 서버 모델 목록이 나오면 눌러서 고릅니다.
- **사내 CA**: 인증서 오류가 나면 서버가 보낸 루트 인증서의 주체·만료·**SHA-256 지문**을 보여 주고, 확인 후 **CA로 신뢰**를
  누르면 저장 시 `%ProgramData%\SkydiveVCF\ca\llm-ca.pem`에 보관하고 `llm.caFile`로 지정합니다 (PEM 붙여 넣기도 가능,
  개인 키 블록은 버림).
- **저장**: 바뀌는 항목 목록을 보여 준 뒤 저장합니다. 관리 설정은 관리자만 쓸 수 있으므로 **UAC 관리자 승인 창**이 뜨고,
  승인된 관리자 실행(`SkydiveVcf.exe --apply-config`)이 화면에서 본 내용과 해시가 같은지 확인한 뒤에만 씁니다.
  이전 파일은 `backup\`에 최근 20개 보관, 변경 항목은 감사 로그(`config_changed`)에 남고, 콘솔은 새 설정으로 다시 시작합니다.
  작업·대기열·계획이 진행 중이면 저장하지 않습니다.
- API 키는 설정 파일이 아니라 Windows 자격 증명 관리자에 저장됩니다. PAIS가 인증 없이 열려 있으면 **인증 없음**을 고르면
  요청에 `Authorization` 헤더를 넣지 않습니다.

## 설정 (`console.json`)

| 키 | 기본값 | 설명 |
|---|---|---|
| `llm.baseUrl` | `https://pais.vcf.local/v1` | OpenAI 호환 엔드포인트 (VCF PAIS Model Endpoint, vLLM 등) |
| `llm.model` | `qwen4-35b-a3b` | 엔드포인트의 모델 이름 |
| `llm.api` | `openai` | `openai`(`/chat/completions`) 또는 `anthropic`(`/messages`) |
| `llm.reasoningEffort` | `low` | `none`/`low`/`high`; 비우면 서버 기본값(추론 모델에선 느림) |
| `llm.caFile` | `""` | 사내 CA PEM. Windows 인증서 저장소도 함께 신뢰 |
| `llm.sendScreenshot` | `false` | 바뀐 영역의 JPEG 조각을 첨부(비전 모델 전용) |
| `llm.maxSteps` | `30` | 목표당 최대 LLM 호출 수 |
| `network.allowedHosts` | `.vcf.local`, 사설 대역 | 에이전트가 읽고 조작할 수 있는 콘솔 주소 |
| `network.requirePrivateLlm` | `true` | LLM 주소가 내부망인지 DNS까지 확인 |
| `network.llmHosts` | `[]` | 내부로 간주할 LLM 게이트웨이 호스트(예외) |
| `apps.allowedProcesses` | `msedge`, `chrome` | 조작 가능 프로그램 |
| `apps.launchers` | `VCF Browser` | `open_app`과 콘솔 바로 열기가 실행할 수 있는 유일한 프로그램. 기본은 전용 프로필·접근성 강제 Edge |
| `audit.dir` / `audit.logTypedText` | `%ProgramData%\SkydiveVCF\audit` / `false` | 입력 텍스트는 기본적으로 길이만 기록 |
| `recording.enabled` / `recording.scope` | `true` / `window` | 단계별 스크린샷. `screen`이면 전체 화면 |
| `recording.beforeEachAction` | `true` | 동작 직전 사진(대상 강조). 끄면 관측·승인·결과만 촬영 |
| `recording.maxWidth` / `recording.quality` | `1600` / `60` | 저장 크기와 JPEG 품질 (한 장 대략 100~300KB) |
| `recording.dir` | `""` | 비우면 `<audit.dir>\shots` |
| `operations.readOnlyDefault` | `false` | 읽기 전용으로 시작 |
| `operations.changeWindows` | `[]` | 변경 허용 시간대(현지 시각). 비우면 항상 허용 |
| `operations.requireApprovalReason` | `true` | 승인 시 사유 필수 |
| `operations.fourEyesWords` | Power Off·Delete·재부팅 등 | 2차 승인자가 필요한 단어 |
| `operations.approverAuth` / `approverGroup` | `windows` / `""` | 2차 승인 방식(Windows 실제 인증 또는 ID 기록)과 승인자 그룹(예: `BANK\VCF-Approvers`) |
| `operations.goalTimeoutSec` / `maxActionsPerGoal` | `600` / `80` | 워치독 한도(0이면 끔) |
| `operations.stopQueueOnFailure` | `true` | 명령이 완료되지 않으면 큐 정지 |
| `audit.syslog` | `""` | SIEM 전송 대상 `udp://host:514` / `tcp://host:601` |
| `audit.redactPatterns` | `[]`(기본 규칙 사용) | 마스킹 정규식 |
| `ui.hotkey` | `ctrl+alt+space` | HUD 호출 |
| `ui.confirmEveryAction` | `false` | 감독 모드 |
| `operations.requirePlan` | `false` | 승인된 변경 계획 실행 중에만 변경 허용 |
| `operations.changeTicket.required` / `pattern` / `label` | `false` / `^[A-Za-z]{2,8}-?\d{3,12}$` / `변경요청 번호` | 변경요청 번호 필수 여부·형식·표시 이름 |
| `integrations.claudeCode.enabled` / `allowChanges` / `allowPlans` / `screenshots` / `maxJobSec` | `false` / `false` / `true` / `false` / `900` | Claude Code(MCP) 연동과 허용 범위 |
| `ui.systemCursor` | `false` | `false`: 에이전트 커서(사용자 마우스 유지), `true`: 시스템 커서를 직접 이동 |
| `ui.maxElements` | `250` | 관측당 요소 수 상한(페이지 내용 우선) |
| `stt.baseUrl` | `""` | 음성 인식 엔드포인트. 비우면 음성 끔 |
| `endpoints`, `runbooks` | 견본 8개 / 15개 | HUD 바로 열기와 런북 목록 |

PAIS 예시: PAIS에 띄운 모델의 OpenAI 호환 URL을 `llm.baseUrl`에, 모델 이름을 `llm.model`에 넣고, PAIS 인증서를 발급한
사내 CA를 `llm.caFile`로 지정합니다.

## 사용법

1. HUD 위쪽 콘솔 칩(vCenter·NSX·Avi …)으로 전용 브라우저를 엽니다. 로그인은 직접 합니다.
2. 런북을 고르거나 직접 입력하고 **Enter**. HUD에 보이는 순서대로 동작합니다.
3. 승인 카드가 뜨면 내용을 확인하고 **승인하고 실행**. `Enter`·`Esc`는 거부입니다.
4. 📷를 누르면 그 단계의 화면이 열리고(◀ ▶로 이동), 머리글의 카메라 버튼은 세션 전체 타임라인을 엽니다.
   감사용 사본은 `%ProgramData%\SkydiveVCF\audit\shots\<날짜>\<세션>\timeline.html`에 남습니다.
5. 멈추려면 아무 곳이나 클릭하거나 키를 누르거나 **정지**(`Esc`). 마우스를 움직이기만 해서는 멈추지 않습니다. 이어서 말하면 같은 맥락에서 계속합니다. **새 대화**는 맥락을 지웁니다.

명령행: `SkydiveVcf.exe --check-config`, `--verify-audit <파일>`, `--verify-evidence <zip>`, `--mcp`, `--mcp-setup [--print-only]`, `--config <경로>`, `--no-hud`, `--sim`.

## 개발과 테스트 (Windows 없이)

```bash
bash windows/scripts/test.sh
```

Rust 코어 테스트 → mock LLM 기동 → C# 전체 빌드(경고=오류) → 33개 테스트(실제 코어와 VCF 프로필로 다중 명령·후속 명령·
승인·거부·사용자 개입, 스크린샷 순서·강조·해시, 읽기 전용·변경 시간대·승인 사유·2인 승인·큐·워치독을 실제 코어로, Syslog UDP 수신, 마스킹·보고서) → 시뮬레이터로 HUD API 종단 테스트(토큰·Origin 거부, 명령 완료,
타임라인·스크린샷 제공, 경로 조작 차단, 감사 체인 검증).
`SkydiveVcf --sim`은 어느 OS에서나 시뮬레이터 데스크톱으로 HUD를 띄웁니다.

## 검증 상태

- 이 저장소에서 확인한 것: Rust 코어 31개 테스트, C# 전 프로젝트 빌드(net8.0, 경고 0), C# 33개 테스트(실제 코어 통합 포함),
  HUD API 종단 테스트, 헤드리스 브라우저로 HUD 화면 확인, JPEG 인코더 출력의 Pillow 디코딩.
- **실기 검증은 `--selftest`로**: 아래 항목을 설치한 PC에서 자동으로 점검합니다. CI(windows-latest)에서도 실행되도록 워크플로에 넣었지만,
  이 작업 공간에는 GitHub 저장소 접근 권한이 없어 아직 CI에서 돌려 보지는 못했습니다.
- Windows 실기에서 처음 확인할 것: UI Automation 관측(Edge의 vSphere Client·NSX 페이지 요소 수와 라벨),
  웹 링크 실제 클릭과 히트 테스트, 입력·단축키, GDI 스크린샷(다중 모니터·DPI), 화면 감시·후킹, 자격 증명 저장, 단일 파일 게시본 실행.
  COM 인터페이스는 vtable 순서를 Wine의 `uiautomationclient.idl`과 대조했지만 Windows에서 실행해 보지는 않았습니다.
  처음에는 `ui.confirmEveryAction: true`로 읽기 전용 런북부터 돌려 보세요.

## 문제 해결

| 증상 | 확인 |
|---|---|
| HUD에 "설정 오류" | 배너의 **설정 열기** → 연결 테스트, 또는 `SkydiveVcf.exe --check-config` |
| 연결 테스트 "TLS 인증서를 신뢰할 수 없습니다" | 지문 확인 후 **CA로 신뢰** → 저장 |
| 저장 시 "관리자 승인(UAC)이 취소" | 관리자 계정으로 승인해야 관리 설정이 바뀝니다 |
| "LLM 호스트가 외부 주소로 조회됩니다" | 사내 DNS, 또는 `network.llmHosts`에 게이트웨이 등록 |
| 페이지 요소가 거의 없음 | 전용 브라우저(`VCF Browser`, `--force-renderer-accessibility`)로 열었는지 |
| "Blocked page" | 주소가 `network.allowedHosts` 밖. 정상 콘솔이면 허용 목록에 추가 |
| 입력이 안 됨 | 대상 창이 관리자 권한으로 실행 중이면 Windows가 입력을 막습니다(UIPI). 콘솔도 같은 권한이 필요 |
| 로그 | `%LOCALAPPDATA%\SkydiveVCF\logs\console.log` (API 키·입력 텍스트는 남기지 않음) |
