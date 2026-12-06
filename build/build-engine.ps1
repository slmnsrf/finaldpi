<#
.SYNOPSIS
  Builds the FinalDPI GoodbyeDPI fork (x64) with MinGW-w64.

.DESCRIPTION
  Runs the upstream Makefile in engine/goodbyedpi against the fetched WinDivert 2.2.2
  (engine/windivert, see build/fetch-deps.ps1) and copies goodbyedpi.exe, WinDivert.dll
  and WinDivert64.sys to engine/goodbyedpi/bin/. Fails loudly on any compiler error or
  warning. With -Test it also builds and runs the C unit tests (no admin, no WinDivert).

  If gcc is not on PATH, the portable toolchain at E:\DevCache\tools\winlibs\mingw64\bin
  (or $env:FINALDPI_MINGW_BIN) is prepended.

  This script never runs goodbyedpi.exe except with --help.
#>
[CmdletBinding()]
param(
    [switch]$Clean,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'engine/goodbyedpi'
$wd = Join-Path $root 'engine/windivert'
$bin = Join-Path $src 'bin'

if (-not (Get-Command gcc -ErrorAction SilentlyContinue)) {
    $mingw = if ($env:FINALDPI_MINGW_BIN) { $env:FINALDPI_MINGW_BIN } else { 'E:\DevCache\tools\winlibs\mingw64\bin' }
    if (-not (Test-Path (Join-Path $mingw 'gcc.exe'))) { throw "gcc not found on PATH or in $mingw" }
    $env:PATH = "$mingw;$env:PATH"
}
foreach ($tool in 'gcc', 'mingw32-make', 'windres') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "$tool not found on PATH" }
}

foreach ($f in 'include/windivert.h', 'x64/libWinDivert.a', 'x64/WinDivert.dll', 'x64/WinDivert64.sys') {
    if (-not (Test-Path (Join-Path $wd $f))) { throw "Missing engine/windivert/$f (run build/fetch-deps.ps1)" }
}

function Invoke-Make([string]$dir, [string[]]$makeArgs) {
    Push-Location $dir
    try {
        # Capture compiler output so warnings fail the build, not only errors.
        $out = & mingw32-make @makeArgs 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
        $out | ForEach-Object { Write-Host $_ }
        if ($code -ne 0) { throw "mingw32-make failed in $dir (exit $code)" }
        $warnings = $out | Where-Object { $_ -match '(?i)\bwarning\b|merge failure' }
        if ($warnings) { throw "Build produced $(@($warnings).Count) warning line(s) in $dir" }
    } finally { Pop-Location }
}

# MinGW-w64 GCC links its own default-manifest.o (asInvoker). This toolchain builds it
# with language 0x409, the same as windres gives upstream's manifest, so ld cannot tell
# which is the default and keeps both ("multiple non-default manifests"): two RT_MANIFEST
# #1 entries in one exe. Shadow it with an empty object via -B so only upstream's
# manifest (requireAdministrator) is linked, as upstream intends.
$toolDir = Join-Path $root 'out/engine-toolchain'
New-Item -ItemType Directory -Force $toolDir | Out-Null
$emptyManifest = Join-Path $toolDir 'default-manifest.o'
if (-not (Test-Path $emptyManifest)) {
    '' | & gcc -c -x c - -o $emptyManifest
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the empty default-manifest.o' }
}
$bPrefix = ($toolDir -replace '\\', '/') + '/'

# Upstream Makefile paths are relative to engine/goodbyedpi.
$makeArgs = @('BIT64=1', 'CPREFIX=', "CC=gcc -B$bPrefix",
              'WINDIVERTHEADERS=../windivert/include', 'WINDIVERTLIBS=../windivert/x64')

if ($Clean) {
    Push-Location $src
    try {
        Get-ChildItem -Recurse -Include '*.o' -File | Remove-Item -Force
        Remove-Item -Force -ErrorAction SilentlyContinue 'goodbyedpi.exe'
    } finally { Pop-Location }
}

Invoke-Make $src $makeArgs

New-Item -ItemType Directory -Force $bin | Out-Null
Copy-Item (Join-Path $src 'goodbyedpi.exe') $bin -Force
Copy-Item (Join-Path $wd 'x64/WinDivert.dll') $bin -Force
Copy-Item (Join-Path $wd 'x64/WinDivert64.sys') $bin -Force

$exe = Join-Path $bin 'goodbyedpi.exe'
# The upstream manifest requires elevation; RunAsInvoker lets an unelevated shell run
# --help (which never opens WinDivert) without a UAC prompt.
$env:__COMPAT_LAYER = 'RunAsInvoker'
$help = & $exe --help 2>&1 | Out-String
Remove-Item Env:__COMPAT_LAYER
if ($help -notmatch '--blacklist') { throw "goodbyedpi.exe --help did not print usage:`n$help" }
Write-Host "Built $exe"

if ($Test) {
    $tests = Join-Path $src 'tests'
    if ($Clean) { Push-Location $tests; try { & mingw32-make clean | Out-Null } finally { Pop-Location } }
    Invoke-Make $tests @()
    $result = & (Join-Path $tests 'test_fdpi.exe') 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $result | ForEach-Object { Write-Host $_ }
    if ($code -ne 0 -or -not ($result -match '^ALL PASS$')) { throw "C unit tests failed (exit $code)" }
}
