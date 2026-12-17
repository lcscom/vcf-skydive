<#
.SYNOPSIS
  Skydive VCF Console 설치 (관리자 PowerShell에서 실행).

.DESCRIPTION
  - 프로그램: %ProgramFiles%\SkydiveVCF (사용자 읽기 전용)
  - 관리 설정: %ProgramData%\SkydiveVCF\console.json (관리자만 수정, 사용자 읽기 전용)
    이미 있으면 덮어쓰지 않습니다. 콘솔은 이 파일을 우선 사용하므로 사용자 프로세스가 LLM 주소나
    허용 목록을 바꿀 수 없습니다.
  - 감사 로그: %ProgramData%\SkydiveVCF\audit (사용자: 파일 생성·추가 가능, 삭제 불가)
  - 시작 메뉴 바로 가기: "Skydive VCF Console"
  LLM API 키는 설치 후 각 사용자가 콘솔의 ⚙ 설정에서 등록합니다 (Windows 자격 증명 관리자, 사용자별).

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles "SkydiveVCF"),
    [switch]$OverwriteConfig
)
$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "관리자 권한 PowerShell에서 실행하세요."
}
$pkg = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $pkg "SkydiveVcf.exe"))) { throw "패키지 폴더에서 실행하세요 (SkydiveVcf.exe 없음): $pkg" }

# Well-known SIDs: localized group names differ (Users = 사용자).
$admins = "*S-1-5-32-544"; $system = "*S-1-5-18"; $users = "*S-1-5-32-545"

Write-Host "프로그램 복사 → $InstallDir"
Get-Process SkydiveVcf, skydive-agent -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Copy-Item (Join-Path $pkg "*") $InstallDir -Recurse -Force
icacls $InstallDir /inheritance:r /grant:r "${admins}:(OI)(CI)F" "${system}:(OI)(CI)F" "${users}:(OI)(CI)RX" | Out-Null

$data = Join-Path $env:ProgramData "SkydiveVCF"
$audit = Join-Path $data "audit"
New-Item -ItemType Directory -Force $data, $audit | Out-Null
$cfg = Join-Path $data "console.json"
if ((-not (Test-Path $cfg)) -or $OverwriteConfig) {
    Copy-Item (Join-Path $pkg "config\console.json") $cfg -Force
    Write-Host "관리 설정 생성: $cfg  ← 환경에 맞게 수정하세요 (llm.baseUrl, network.allowedHosts, endpoints)" -ForegroundColor Yellow
} else {
    Write-Host "기존 관리 설정 유지: $cfg"
}
icacls $data /inheritance:r /grant:r "${admins}:(OI)(CI)F" "${system}:(OI)(CI)F" "${users}:(OI)(CI)RX" | Out-Null
# Audit: users create and append; they cannot delete (tamper-evident with the hash chain, see README).
icacls $audit /inheritance:r /grant:r "${admins}:(OI)(CI)F" "${system}:(OI)(CI)F" "${users}:(OI)(CI)(RX,WD,AD,WEA,WA)" | Out-Null

$lnk = Join-Path ([Environment]::GetFolderPath("CommonPrograms")) "Skydive VCF Console.lnk"
$shell = New-Object -ComObject WScript.Shell
$s = $shell.CreateShortcut($lnk)
$s.TargetPath = Join-Path $InstallDir "SkydiveVcf.exe"
$s.WorkingDirectory = $InstallDir
$s.Description = "VCF / ANS 운영 에이전트 콘솔 (내부망 전용)"
$s.Save()

Write-Host "`n설정 점검:" -ForegroundColor Cyan
& (Join-Path $InstallDir "SkydiveVcf.exe") --check-config --config $cfg | Write-Host
if ($LASTEXITCODE -ne 0) {
    Write-Host "  → 설치는 끝났습니다. 위 설정 오류는 console.json을 이 환경에 맞게 고치면 사라집니다 (처음 설치 직후에는 예시 주소라 정상)." -ForegroundColor Yellow
    Write-Host "    notepad `"$cfg`"   고친 뒤:  & `"$InstallDir\SkydiveVcf.exe`" --check-config | Out-Host" -ForegroundColor Yellow
}
Write-Host "`n설치 완료. 시작 메뉴 'Skydive VCF Console'로 실행하고, 처음 실행 시 ⚙ 설정에서 LLM API 키를 등록하세요." -ForegroundColor Green
