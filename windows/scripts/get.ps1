# Skydive VCF Console - download the latest self-tested build from GitHub and install it.
# Run in an administrator PowerShell on the Windows server (internet access to github.com needed):
#
#   irm https://raw.githubusercontent.com/lcscom/vcf-skydive/main/windows/scripts/get.ps1 | iex
#
# Existing settings (%ProgramData%\SkydiveVCF\console.json) and audit logs are kept; a running console is stopped.
# Another repository or release: set $env:SKYDIVE_REPO = "owner/repo" before running.
function Install-SkydiveVcf {
    $ErrorActionPreference = "Stop"
    $ProgressPreference = "SilentlyContinue"   # Invoke-WebRequest is many times faster without the progress bar (PowerShell 5.1)
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Write-Host "관리자 권한 PowerShell에서 실행하세요 (시작 메뉴 → PowerShell 우클릭 → 관리자 권한으로 실행)." -ForegroundColor Red
        return
    }
    $repo = if ($env:SKYDIVE_REPO) { $env:SKYDIVE_REPO } else { "lcscom/vcf-skydive" }
    $base = "https://github.com/$repo/releases/latest/download"
    $work = Join-Path $env:TEMP ("skydive-" + [guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        $zip = Join-Path $work "SkydiveVCF-win-x64.zip"
        Write-Host "내려받는 중: $base/SkydiveVCF-win-x64.zip"
        # A new build may be uploading right now (zip and hash a few seconds apart): try again before giving up.
        for ($try = 1; $try -le 3; $try++) {
            Invoke-WebRequest "$base/SkydiveVCF-win-x64.zip" -OutFile $zip -UseBasicParsing
            Invoke-WebRequest "$base/SkydiveVCF-win-x64.zip.sha256" -OutFile "$zip.sha256" -UseBasicParsing
            $expected = ((Get-Content "$zip.sha256" -Raw).Trim() -split "\s+")[0].ToLower()
            $actual = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
            if ($expected -eq $actual) { break }
            if ($try -eq 3) { throw "SHA-256 불일치 (받은 파일 $actual, 게시된 값 $expected) - 설치하지 않습니다" }
            Write-Host "새 빌드를 게시하는 중일 수 있어 30초 뒤 다시 받습니다..." -ForegroundColor Yellow
            Start-Sleep -Seconds 30
        }
        Write-Host "SHA-256 확인: $actual" -ForegroundColor DarkGray

        $pkg = Join-Path $work "pkg"
        Expand-Archive $zip -DestinationPath $pkg -Force
        $install = Join-Path $pkg "scripts\install.ps1"
        if (-not (Test-Path $install)) { throw "패키지에 scripts\install.ps1이 없습니다" }
        Get-ChildItem $pkg -Recurse | Unblock-File
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $install
        if ($LASTEXITCODE -ne 0) { throw "install.ps1 실패 (exit $LASTEXITCODE)" }
        Write-Host "`n완료. 시작 메뉴 'Skydive VCF Console'로 실행하세요 (관리자 창이 아닌 평소 계정으로)." -ForegroundColor Green
    }
    catch {
        Write-Host "설치 실패: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host "인터넷이 막힌 서버라면 다른 PC에서 https://github.com/$repo/releases/latest 의 zip을 받아 옮긴 뒤 scripts\install.ps1을 실행하세요." -ForegroundColor Yellow
    }
    finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Install-SkydiveVcf
