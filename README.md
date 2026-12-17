# vcf-skydive

VMware Cloud Foundation(VCF)과 ANS(NSX·vDefend·Avi) 운영 화면을 한국어 명령으로 조작하는 **내부망 전용 Windows 에이전트 콘솔**입니다.
[falcons-eyes/open-skydive](https://github.com/falcons-eyes/open-skydive)의 Rust 코어(실시간 스트리밍·즉시 실행·영속 타임라인)를 그대로 쓰고,
Windows 호스트와 금융권 내부망에 맞춘 정책·승인·감사 계층을 더했습니다.

> 실제 마우스·키보드를 움직이는 에이전트입니다. 운영 환경에서는 감독 모드(`ui.confirmEveryAction`)와 읽기 전용 런북부터 시작하세요.

## 핵심

- **사내 LLM만 사용**: VCF Private AI Services(PAIS)·vLLM 등 OpenAI/Anthropic 호환 엔드포인트. 외부 주소로 조회되면 시작하지 않음
- **Windows 호스트**: UI Automation(COM) 관측, 실제 클릭·입력(SendInput), 사용자 개입 즉시 정지, 화면 변화 감지
- **정책**: 프로그램·호스트 허용 목록, 주소창 가드, 암호 필드·위험 단축키 차단, 읽기 전용 모드, 변경 허용 시간대, 워치독
- **승인**: 위험 동작 확인 게이트(기본 거부), 승인 사유 필수, 고위험 동작 2차 승인자 Windows 실제 인증
- **감사**: 해시 체인 감사 로그(일자 간 연결), 단계별 스크린샷 타임라인, SIEM Syslog 전송, 변경 작업 결과서
- **VCF/ANS 운영 프로필**: vCenter·VCF Operations·SDDC Manager·NSX·Avi 런북 32개(점검 세트 포함), 변경 후 검증 규칙
- **실기 자체 시험**: `SkydiveVcf.exe --selftest`로 설치한 PC에서 LLM 없이 20개 항목 점검

설치·설정·사용법·안전 모델은 **[windows/README.md](windows/README.md)**에 있습니다.

## 빠른 시작

```powershell
# 인터넷이 되는 Windows 빌드 PC (Rust stable MSVC, .NET 8 SDK)
powershell -ExecutionPolicy Bypass -File .\windows\scripts\build.ps1
# → windows\dist\SkydiveVCF-0.11.0-win-x64.zip 을 내부망 PC로 반입

# 내부망 PC (관리자 PowerShell)
.\scripts\install.ps1
& "$env:ProgramFiles\SkydiveVCF\SkydiveVcf.exe" --selftest | Out-Host
```

GitHub Actions(`.github/workflows/windows-console.yml`)가 Linux에서 전체 테스트를 돌리고, Windows에서 zip을 만든 뒤 자체 시험을 실행해
결과 보고서를 아티팩트로 올립니다. Windows 없이 개발할 때는 `bash windows/scripts/test.sh`.

## 구조

| 경로 | 내용 |
|---|---|
| `windows/` | Skydive VCF Console (C#/.NET 8): 공용 로직, Windows 호스트, 로컬 웹 HUD, 테스트, 설정·프로필·스크립트 |
| `core/` | Rust 코어 `skydive-agent` (upstream + Windows 플랫폼·운영 프로필·사내 CA 지원) |
| `mac/`, `docs/`, `scripts/` | upstream open-skydive의 macOS 호스트와 문서 ([UPSTREAM-README.md](UPSTREAM-README.md)), upstream `b421ff0`(에이전트 포인터)까지 반영 |

## 라이선스

MIT. upstream 저작권 표시는 [LICENSE](LICENSE)를 따릅니다.
