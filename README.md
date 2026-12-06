<p align="center"><img src=".github/assets/logo.png" width="112" alt="FinalDPI"></p>

<h1 align="center">FinalDPI</h1>

<p align="center"><b>Discord ve Roblox'u açar — otomatik, yalnızca seçtiğin siteler için.</b><br>
<i>Unblocks Discord and Roblox in Türkiye — automatically, and only for the sites you choose.</i></p>

<p align="center">
  <a href="https://github.com/slmnsrf/finaldpi/releases/latest"><img alt="Download" src="https://img.shields.io/github/v/release/slmnsrf/finaldpi?label=indir%20%C2%B7%20download&color=F5BD00&labelColor=1B1B1B"></a>
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-1B1B1B">
  <a href="LICENSE"><img alt="MIT" src="https://img.shields.io/badge/license-MIT-1B1B1B"></a>
</p>

FinalDPI is a small Windows app for getting past ISP-level blocking (DNS redirection and
SNI/DPI resets) in Türkiye. It is not a VPN: your traffic never leaves through someone else's
server, and sites that aren't on your list are never touched.

## How it works

- **One button.** On first run FinalDPI detects your ISP, checks what is actually blocked, and
  tries known-good methods for that ISP first. It keeps the first one that makes Discord and the
  Roblox website reachable **without slowing down** other popular sites (Reddit, LinkedIn,
  YouTube, Google, Instagram, X, e-Devlet).
- **Engines.** A lightly modified [GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) is the
  primary engine. If none of its settings works well, FinalDPI falls back to
  [Zapret2](https://github.com/bol-van/zapret2), which can also help Discord voice.
- **Only your list.** Bypass applies to the domains/IPs in *Siteler*: Discord, Roblox, an
  optional adult-sites list ([OISD NSFW](https://oisd.nl)), your own entries, and sites added
  automatically when they fail 3 times in a row because of blocking (on by default, switchable).
  The **Asla dokunma** (never touch) list always wins.
- **Live editing.** List changes apply in about half a second, without a restart.
- **Sorun mu var? Başka yöntem dene.** Always one click away (window footer and tray). It marks
  the current method as not working for you on this network and finds the next one that works.
- **DNS.** Automatic by default: your DNS is kept unless your provider is redirecting the sites
  you need, in which case encrypted DNS (Cloudflare via DNSCrypt-Proxy) is turned on. You can
  also pick Cloudflare, Google, AdGuard, a custom resolver, or keep your own DNS. Your original
  settings are journalled and restored on uninstall or on any failure.
- **Runs as a service.** It starts with Windows; the window is only needed to change things.

## Install

1. Download `FinalDPI-Setup-<version>.exe` and run it (administrator permission is needed once,
   to install the service and the WinDivert packet driver).
2. If another bypass tool (e.g. SplitWire's GoodbyeDPI) is running, FinalDPI asks before
   pausing it, and can restore it later.
3. Press **Başlat**.

Unsigned builds trigger SmartScreen ("More info → Run anyway"). Some antivirus products flag
WinDivert-based tools as "HackTool/RiskWare"; WinDivert is a legitimate, signed packet-capture
driver used by many networking tools.

## Build

Requirements: Windows 10/11 x64, .NET SDK 10+ (11 works), MinGW-w64 GCC (e.g. WinLibs), Inno Setup 6/7.

```powershell
pwsh build/fetch-deps.ps1     # pinned, SHA256-verified: Zapret2 v1.0.8 (+ WinDivert 2.2.2), DNSCrypt-Proxy 2.1.21, OISD NSFW
pwsh build/build-engine.ps1 -Test   # GoodbyeDPI fork + C unit tests
dotnet test                   # C# unit tests (real-network tests: set FINALDPI_NETWORK_TESTS=1)
pwsh build/publish.ps1        # everything above + self-contained publish + installer -> out/
```

Layout: `src/FinalDPI.Core` (platform-neutral logic), `src/FinalDPI.Service` (Windows service),
`src/FinalDPI.App` (WPF app), `engine/goodbyedpi` (fork, see `NOTICE-FinalDPI.md`),
`installer/`.

## Legal note

FinalDPI does not host, route or relay anyone's traffic; it only changes how your own computer
sends its connection requests. We found no Turkish law that makes using or publishing such a
tool a crime (blocking is enforced with access bans), but this is not legal advice. You are
responsible for how you use it. The optional adult-sites list is off by default.

## Licences

FinalDPI: MIT. Bundled components keep their own licences — see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
