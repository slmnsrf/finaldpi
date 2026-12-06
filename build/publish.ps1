<#
.SYNOPSIS
  Builds, tests and packages FinalDPI into out/FinalDPI-Setup-<version>.exe.
.DESCRIPTION
  fetch deps (if missing) -> build engine + C tests -> dotnet test -> self-contained publish
  -> stage -> Inno Setup. Fails on the first error. Never installs or runs anything.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Iscc = $(if ($env:ISCC) { $env:ISCC } else { 'E:\DevCache\tools\innosetup\ISCC.exe' }),
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

function Step($name, [scriptblock]$block) {
    Write-Host "==> $name" -ForegroundColor Cyan
    & $block
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE)" }
}

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = $props.Project.PropertyGroup.Version
if (-not $version) { throw 'Version missing in Directory.Build.props' }

if (-not (Test-Path 'engine/zapret2/winws2.exe') -or -not (Test-Path 'engine/dnscrypt-proxy/dnscrypt-proxy.exe') -or -not (Test-Path 'data/lists/adult-oisd-nsfw.txt.gz')) {
    Step 'Fetch dependencies' { & pwsh -NoProfile -File build/fetch-deps.ps1 }
}

Step 'Build engine' { & pwsh -NoProfile -File build/build-engine.ps1 -Clean -Test:(!$SkipTests) }

if (-not $SkipTests) {
    Step 'Unit tests' { dotnet test FinalDPI.sln -c $Configuration --nologo }
}

$stage = Join-Path $root 'out/stage'
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null

$publishArgs = @('-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=none', '-p:GenerateDocumentationFile=false', '--nologo', '-o', $stage)
Step 'Publish service' { dotnet publish src/FinalDPI.Service/FinalDPI.Service.csproj @publishArgs }
Step 'Publish app' { dotnet publish src/FinalDPI.App/FinalDPI.App.csproj @publishArgs }
Remove-Item -Force (Join-Path $stage '*.pdb'), (Join-Path $stage 'appsettings*.json') -ErrorAction SilentlyContinue

# Engines, resolver, data, notices
$copy = @{
    'engine/goodbyedpi/bin/*' = 'engine/goodbyedpi'
    'engine/zapret2/*' = 'engine/zapret2'
    'engine/dnscrypt-proxy/*' = 'engine/dnscrypt-proxy'
    'data/lists/*' = 'data/lists'
    'data/presets/*' = 'data/presets'
}
foreach ($src in $copy.Keys) {
    $dst = Join-Path $stage $copy[$src]
    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item -Recurse -Force $src $dst
}
New-Item -ItemType Directory -Force (Join-Path $stage 'licenses') | Out-Null
Copy-Item LICENSE (Join-Path $stage 'licenses/LICENSE-FinalDPI.txt')
Copy-Item THIRD_PARTY_NOTICES.md (Join-Path $stage 'licenses/THIRD_PARTY_NOTICES.md')
Copy-Item engine/goodbyedpi/LICENSE (Join-Path $stage 'licenses/LICENSE-GoodbyeDPI.txt')
Copy-Item engine/goodbyedpi/NOTICE-FinalDPI.md (Join-Path $stage 'licenses/NOTICE-GoodbyeDPI-modifications.md')
Copy-Item engine/zapret2/LICENSE.txt (Join-Path $stage 'licenses/LICENSE-zapret2.txt')
Copy-Item engine/dnscrypt-proxy/LICENSE (Join-Path $stage 'licenses/LICENSE-dnscrypt-proxy.txt')
Copy-Item data/lists/LICENSE-oisd.txt (Join-Path $stage 'licenses/LICENSE-oisd-nsfw.txt')

foreach ($must in 'FinalDPI.exe', 'FinalDPI.Service.exe', 'engine/goodbyedpi/goodbyedpi.exe', 'engine/zapret2/winws2.exe', 'engine/dnscrypt-proxy/dnscrypt-proxy.exe') {
    if (-not (Test-Path (Join-Path $stage $must))) { throw "Stage is missing $must" }
}

if (-not (Test-Path $Iscc)) { throw "Inno Setup compiler not found at $Iscc (set `$env:ISCC)" }
Step 'Installer' { & $Iscc "/DAppVersion=$version" "/DStageDir=$stage" "/O$(Join-Path $root 'out')" (Join-Path $root 'installer/FinalDPI.iss') }

$setup = Join-Path $root "out/FinalDPI-Setup-$version.exe"
if (-not (Test-Path $setup)) { throw 'Installer was not produced' }
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash
Write-Host "Built $setup`nSHA256 $hash" -ForegroundColor Green
