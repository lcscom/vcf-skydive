<#
.SYNOPSIS
  Skydive VCF Console 빌드·패키징 (Windows 빌드 PC, 인터넷 또는 사내 미러 필요).

.DESCRIPTION
  1) Rust 코어(skydive-agent.exe)를 release로 빌드
  2) 테스트 실행 (mock LLM + 실제 코어 통합 테스트 포함, -SkipTests로 생략)
  3) 콘솔을 win-x64 self-contained 단일 파일로 게시 (.NET 런타임 설치 불필요)
  4) dist\SkydiveVCF-<버전>-win-x64.zip 생성 — 이 zip을 내부망으로 반입해 install.ps1로 설치

.PARAMETER NuGetSource
  win-x64 런타임 팩을 받을 NuGet 소스. 사내 Nexus/Artifactory 미러나 오프라인 폴더 경로도 됩니다.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1
.EXAMPLE
  .\scripts\build.ps1 -NuGetSource \\fileserver\nuget-offline -CargoOffline
#>
param(
    [string]$Configuration = "Release",
    [string]$NuGetSource = "https://api.nuget.org/v3/index.json",
    [switch]$SkipTests,
    [switch]$CargoOffline
)
$ErrorActionPreference = "Stop"
$win = Split-Path -Parent $PSScriptRoot          # ...\open-skydive\windows
$repo = Split-Path -Parent $win                  # ...\open-skydive
$dist = Join-Path $win "dist"
[xml]$props = Get-Content (Join-Path $win "Directory.Build.props")
$version = $props.Project.PropertyGroup.Version
$stage = Join-Path $dist "SkydiveVCF-$version-win-x64"

function Step($m) { Write-Host "`n== $m ==" -ForegroundColor Cyan }
function Check($what) { if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" } }

Step "Rust core (skydive-agent, mock-llm)"
Push-Location (Join-Path $repo "core")
$cargoArgs = @("build", "--release", "-p", "skydive-agent", "-p", "mock-llm")
if ($CargoOffline) { $cargoArgs += "--offline" }
cargo @cargoArgs; Check "cargo build"
if (-not $SkipTests) { cargo test --release -p skydive-core; Check "cargo test" }
Pop-Location
$agent = Join-Path $repo "core\target\release\skydive-agent.exe"
$mock = Join-Path $repo "core\target\release\mock-llm.exe"

if (-not $SkipTests) {
    Step "C# tests (unit + real core with mock LLM)"
    $port = Get-Random -Minimum 38000 -Maximum 39000
    $env:MOCK_LLM_API_KEY = "e2e-dummy-key"
    $mockProc = Start-Process -FilePath $mock -ArgumentList "--host", "127.0.0.1", "--port", "$port" -PassThru -WindowStyle Hidden
    try {
        Start-Sleep -Milliseconds 800
        $env:SKYDIVE_AGENT_PATH = $agent
        $env:SKYDIVE_TEST_LLM_URL = "http://127.0.0.1:$port/v1"
        dotnet run --project (Join-Path $win "tests\Skydive.Tests") -c $Configuration; Check "dotnet tests"
    } finally {
        Stop-Process -Id $mockProc.Id -ErrorAction SilentlyContinue
    }
}

Step "Publish console (win-x64, self-contained, single file)"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
dotnet publish (Join-Path $win "src\Skydive.Console\Skydive.Console.csproj") -c $Configuration -r win-x64 `
    --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none --source $NuGetSource -o $stage
Check "dotnet publish"

Step "Assemble package"
Copy-Item $agent $stage
New-Item -ItemType Directory -Force (Join-Path $stage "config"), (Join-Path $stage "profiles"), (Join-Path $stage "scripts") | Out-Null
Copy-Item (Join-Path $win "config\console.json") (Join-Path $stage "config\")
Copy-Item (Join-Path $win "profiles\*") (Join-Path $stage "profiles\")
Copy-Item (Join-Path $win "scripts\install.ps1"), (Join-Path $win "scripts\uninstall.ps1") (Join-Path $stage "scripts\")
Copy-Item (Join-Path $win "README.md") $stage
Copy-Item (Join-Path $repo "LICENSE") $stage
Get-ChildItem $stage -Recurse -File | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.FullName.Substring($stage.Length + 1)
} | Set-Content -Encoding UTF8 (Join-Path $stage "SHA256SUMS.txt")

$zip = "$stage.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
Write-Host "`n패키지: $zip" -ForegroundColor Green
Write-Host ("SHA256: " + (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())
