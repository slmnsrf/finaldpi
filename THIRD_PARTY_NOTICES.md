# Third-party notices

FinalDPI's own code is MIT-licensed (see `LICENSE`). It ships the following third-party
components, each under its own licence. Full licence texts are installed in `licenses\`.

| Component | Version | Licence | Use | Notes |
|---|---|---|---|---|
| [GoodbyeDPI](https://github.com/ValdikSS/GoodbyeDPI) (ValdikSS) | commit `f593a27` (2026-01-19) | Apache-2.0 | Primary engine | **Modified** by FinalDPI: list generations, whitelist, IP lists, live reload, auto-add, observe mode. Modified files are listed in `licenses\NOTICE-GoodbyeDPI-modifications.md`; upstream files keep their notices. Bundles uthash and getline (BSD-style). |
| [WinDivert](https://github.com/basil00/WinDivert) (basil00) | 2.2.2 (signed driver, taken from the Zapret2 release) | LGPL-3.0 / GPL-2.0 (dual) | Packet capture driver for both engines | Unmodified. |
| [Zapret2](https://github.com/bol-van/zapret2) (bol-van) | v1.0.8 | MIT | Fallback engine (`winws2.exe`, Lua scripts) | Unmodified. Includes `cygwin1.dll` (LGPL-3.0). |
| [DNSCrypt-Proxy](https://github.com/DNSCrypt/dnscrypt-proxy) | 2.1.21 | ISC | Optional encrypted DNS | Unmodified. |
| [SplitWire-Turkey](https://github.com/cagritaskn/SplitWire-Turkey) (Çağrı Taşkın) | 1.5.7 | MIT | GoodbyeDPI and Zapret2 preset ideas, Discord/Roblox domain seeds | Data adapted (de-duplicated, DNS flags removed, QUIC-blocking presets dropped). |
| [OISD NSFW](https://oisd.nl) (sjhgvr/oisd) | daily snapshot, source `https://nsfw.oisd.nl/domainswild2` | GPL-3.0 | "Yetişkinlere yönelik siteler" group | Distributed unmodified as a separate data file (`data\lists\adult-oisd-nsfw.txt.gz`) and refreshed from its source at most daily. |

## .NET packages

| Package | Licence |
|---|---|
| .NET runtime (self-contained) | MIT |
| Microsoft.Extensions.Hosting.WindowsServices | MIT |
| System.ServiceProcess.ServiceController | MIT |
| CommunityToolkit.Mvvm | MIT |
| H.NotifyIcon.Wpf | MIT |
