<#
.SYNOPSIS
  Downloads and verifies FinalDPI's third-party engine dependencies.

.DESCRIPTION
  Pinned versions; every download is SHA256-verified before extraction.
  WinDivert 2.2.2 (driver, DLL, header, import library) is taken from the Zapret2
  release, which ships the same signed WinDivert 2.2.2 build.

  Output:
    engine/zapret2/        winws2.exe, cygwin1.dll, WinDivert.dll, WinDivert64.sys, lua/, files/fake/
    engine/windivert/      include/windivert.h, x64/libWinDivert.a, x64/WinDivert.dll, x64/WinDivert64.sys
    engine/dnscrypt-proxy/ dnscrypt-proxy.exe, LICENSE
    data/lists/adult-oisd-nsfw.txt.gz   (unpinned: daily list, validated instead)
#>
[CmdletBinding()]
param([switch]$Force)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cache = Join-Path $root 'out/deps-cache'
New-Item -ItemType Directory -Force $cache | Out-Null

$deps = @(
    @{ Name = 'zapret2'; Url = 'https://github.com/bol-van/zapret2/releases/download/v1.0.8/zapret2-v1.0.8.zip';
       Sha256 = 'f2b84934a72536ec0ab4fdf71881a7d596ba67aef3f241dc8c9bc6260e534dd2' },
    @{ Name = 'dnscrypt-proxy'; Url = 'https://github.com/DNSCrypt/dnscrypt-proxy/releases/download/2.1.21/dnscrypt-proxy-win64-2.1.21.zip';
       Sha256 = 'd4eaf32b53ed47351d7d4a92675fecd578f1a47f4fcdda0b31464ee6132ee033' }
)

function Get-Verified([hashtable]$dep) {
    $file = Join-Path $cache ([IO.Path]::GetFileName($dep.Url))
    if ($Force -or -not (Test-Path $file)) {
        Write-Host "Downloading $($dep.Url)"
        Invoke-WebRequest -Uri $dep.Url -OutFile $file -UseBasicParsing
    }
    $hash = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $dep.Sha256) { throw "SHA256 mismatch for $file`n expected $($dep.Sha256)`n got      $hash" }
    return $file
}

function Expand-To([string]$zip, [string]$dest) {
    if (Test-Path $dest) { Remove-Item -Recurse -Force $dest }
    Expand-Archive -Path $zip -DestinationPath $dest
}

$tmp = Join-Path $cache 'extract'

# --- Zapret2 + WinDivert ---
$z = Get-Verified $deps[0]
Expand-To $z $tmp
$zr = Join-Path $tmp 'zapret2-v1.0.8'
$zdst = Join-Path $root 'engine/zapret2'
if (Test-Path $zdst) { Remove-Item -Recurse -Force $zdst }
New-Item -ItemType Directory -Force (Join-Path $zdst 'files/fake') | Out-Null
foreach ($f in 'winws2.exe', 'cygwin1.dll', 'WinDivert.dll', 'WinDivert64.sys') {
    Copy-Item (Join-Path $zr "binaries/windows-x86_64/$f") $zdst
}
Copy-Item -Recurse (Join-Path $zr 'lua') (Join-Path $zdst 'lua')
Copy-Item (Join-Path $zr 'files/fake/*.bin') (Join-Path $zdst 'files/fake')
Copy-Item (Join-Path $zr 'docs/LICENSE.txt') (Join-Path $zdst 'LICENSE.txt')
Remove-Item -Force (Join-Path $zdst 'lua/zapret-tests.lua'), (Join-Path $zdst 'lua/zapret-pcap.lua') -ErrorAction SilentlyContinue

$wdst = Join-Path $root 'engine/windivert'
if (Test-Path $wdst) { Remove-Item -Recurse -Force $wdst }
New-Item -ItemType Directory -Force (Join-Path $wdst 'include'), (Join-Path $wdst 'x64') | Out-Null
Copy-Item (Join-Path $zr 'nfq2/windows/windivert/windivert.h') (Join-Path $wdst 'include/windivert.h')
Copy-Item (Join-Path $zr 'nfq2/windows/windivert/libwindivert64.a') (Join-Path $wdst 'x64/libWinDivert.a')
Copy-Item (Join-Path $zr 'binaries/windows-x86_64/WinDivert.dll') (Join-Path $wdst 'x64')
Copy-Item (Join-Path $zr 'binaries/windows-x86_64/WinDivert64.sys') (Join-Path $wdst 'x64')

# --- DnsCrypt-Proxy ---
$d = Get-Verified $deps[1]
Expand-To $d $tmp
$ddst = Join-Path $root 'engine/dnscrypt-proxy'
if (Test-Path $ddst) { Remove-Item -Recurse -Force $ddst }
New-Item -ItemType Directory -Force $ddst | Out-Null
Copy-Item (Join-Path $tmp 'win64/dnscrypt-proxy.exe'), (Join-Path $tmp 'win64/LICENSE') $ddst

# --- OISD NSFW (daily list; validated, not pinned) ---
$listDir = Join-Path $root 'data/lists'
New-Item -ItemType Directory -Force $listDir | Out-Null
$raw = Join-Path $cache 'oisd-nsfw.txt'
if ($Force -or -not (Test-Path $raw) -or ((Get-Item $raw).LastWriteTime -lt (Get-Date).AddDays(-1))) {
    Invoke-WebRequest -Uri 'https://nsfw.oisd.nl/domainswild2' -OutFile $raw -UseBasicParsing
}
$lines = Get-Content $raw
if ($lines[0..5] -notcontains '# Title: oisd nsfw' -or ($lines | Where-Object { $_ -and -not $_.StartsWith('#') }).Count -lt 100000) {
    throw 'OISD NSFW download failed validation (header or size).'
}
$gz = Join-Path $listDir 'adult-oisd-nsfw.txt.gz'
$in = [IO.File]::OpenRead($raw)
$out = [IO.File]::Create($gz)
$gzs = New-Object IO.Compression.GZipStream($out, [IO.Compression.CompressionLevel]::SmallestSize)
$in.CopyTo($gzs); $gzs.Dispose(); $out.Dispose(); $in.Dispose()

Remove-Item -Recurse -Force $tmp
Write-Host 'Dependencies ready.'
