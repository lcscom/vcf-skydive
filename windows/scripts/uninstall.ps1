<#
.SYNOPSIS
  Skydive VCF Console 제거 (관리자 PowerShell). 감사 로그와 관리 설정은 -Purge를 줄 때만 지웁니다.
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles "SkydiveVCF"),
    [switch]$Purge
)
$ErrorActionPreference = "Stop"
Get-Process SkydiveVcf, skydive-agent -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item (Join-Path ([Environment]::GetFolderPath("CommonPrograms")) "Skydive VCF Console.lnk") -ErrorAction SilentlyContinue
if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
if ($Purge) {
    Remove-Item (Join-Path $env:ProgramData "SkydiveVCF") -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "관리 설정과 감사 로그까지 삭제했습니다."
} else {
    Write-Host "프로그램을 제거했습니다. 감사 로그·설정은 %ProgramData%\SkydiveVCF 에 남아 있습니다 (-Purge로 삭제)."
}
Write-Host "사용자별 데이터(%LOCALAPPDATA%\SkydiveVCF)와 자격 증명 'SkydiveVCF/llm-api-key'는 각 사용자가 지울 수 있습니다:"
Write-Host "  cmdkey /delete:SkydiveVCF/llm-api-key"
