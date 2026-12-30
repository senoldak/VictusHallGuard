# VictusHallGuard

![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D6?style=flat-square)
![Telemetry](https://img.shields.io/badge/Telemetry-PawnIO%20%7C%20HWiNFO%20%7C%20NVML-10B981?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-gray?style=flat-square)

A lightweight, native Windows (`.NET 8` WPF) thermal protection and telemetry guard designed for **HP Victus 16** laptops (specifically `16-s0xxx` / Motherboard `8BD4` / AMD Ryzen 7 7840HS + RTX 4060) operating with a disconnected **Hall/IR sensor (`JIR1`)** cable.

---

## Why This Exists

On the HP Victus 16 series, the Hall (lid) sensor and the chassis/heatpipe IR sensor share a single daughterboard (`JIR1`). When a faulty sensor cable is unplugged to prevent random black screens:

1. **Closing the lid no longer sleeps the laptop:** Modern Victus 16 models lack legacy `S3` sleep and only support Modern Standby (`S0ix`) and **Hibernate (`S4`)**. Putting the laptop in a backpack while awake creates a severe overheating hazard.
2. **OMEN Gaming Hub loses thermal telemetry:** Temperatures display as `--` and the BIOS/EC falls back to a 45W STAPM fail-safe limit.
3. **Legacy `WinRing0` monitors are obsolete:** Kernel drivers based on `WinRing0` are blocked by Windows Defender and conflict with modern anti-cheat systems (Riot Vanguard, Easy Anti-Cheat).

---

## Key Features

### Zero-`WinRing0` Multi-Layer Telemetry
- **HWiNFO64 Shared Memory:** Driverless primary source when HWiNFO64 is running.
- **Signed `PawnIO` Driver:** Native `LibreHardwareMonitorLib` integration for AMD `Ryzen 7 7840HS` `Tctl/Tdie` and Package Power without `WinRing0`.
- **Optimus `D3Cold`-Safe `NVML`:** Reads NVIDIA RTX 4060 metrics without waking a sleeping dGPU (`0 W` idle preserved, no phantom fan spin), shuts down the NVML handle whenever the GPU enters `D3Cold`, and filters out spurious `588 W` power glitches without hiding real elevated GPU temperatures. An idle GPU that repeats the same temperature for 60 seconds is treated as a frozen `NVML` reading and ignored until it changes or the GPU is under load.
- **Zero-Wake Battery & dGPU Diagnostics:** Tracks live battery discharge rate (`W`) via Windows WMI (`BatteryStatus.DischargeRate`) and flags background processes holding VRAM handles on the dGPU without calling `nvml.dll` or `nvidia-smi`.

### Zero-EC-Write by Default
- With default settings, the app never writes to the Embedded Controller (EC) or sends fan or charging commands; fan speeds are only read (`0x2D`).
- **Automatic Max Fan (Opt-In, Off by Default):** When enabled in Settings, runs both fans at full speed through the HP BIOS WMI interface once the CPU reaches 80°C or the GPU reaches 70°C for 6 seconds. Control returns to BIOS Auto after 20 seconds at or below 68°C (CPU) and 58°C (GPU), and also on hibernate, sleep, exit, or the next launch after a crash.
- Max Fan is reported as active only after both fans are measured at speed. Tested only on motherboard `8BD4`; other tools that control the fans may conflict with it.

### Hysteresis-Based Thermal Guard
- **82°C — Warning:** Visual alert in tray and dashboard.
- **90°C — Critical:** Engages CPU Boost throttling (`PROCTHROTTLEMAX = 99%`) via a **Crash-Safe Power Journal** (automatically restores original power settings even after an unexpected crash) with a subtle audible alert.
- **95°C (10s sustained) — Emergency:** Launches a 30-second cancellable countdown before triggering **Hibernate (`S4`)** (`0 W` power draw).

### Forgotten-Lid & Low-Battery Protection
- **Idle Auto-Hibernate:** Triggers a cancellable countdown to `S4` Hibernate after **10 min on battery** or **20 min on AC**, with a one-click **Bypass** toggle for long downloads or renders.
- **Low-Battery Failsafe:** Automatically hibernates (`S4`) below **8% battery**.
- **Cool Battery Mode (Enabled by Default):** Caps CPU Boost on battery using `PROCTHROTTLEMAX = 99%` and `PERFBOOSTMODE = 0` via the crash-safe Power Journal (automatically restored on AC, settings toggle, exit, or crash recovery).
- **Idle-Hot dGPU & Battery-Leak Warnings:** Raises non-destructive diagnostic warnings (with a 5-minute tray balloon cooldown) if the dGPU stays hot while idle (`>= 70°C`, `<= 5%` load for 20s) or if battery drain stays high while CPU power is low (`>= 25 W` discharge, `<= 12 W` CPU for 20s).

### Battery Health & Charge Limit
- **Charge Limit (Opt-In, Off by Default):** Stops charging at **80%** and resumes at **75%** through the HP BIOS charge-inhibit switch (`0x2B`), while the laptop keeps running on AC. **Charge to 100% once** lifts the limit for a single full charge. Normal charging returns when the limit is turned off, on exit, or on the next launch after a crash.
- The limit is reported as active only after the BIOS confirms it. It holds only while the app is running: the battery may charge past 80% during sleep, hibernate, or shutdown. A battery already above 80% stays there until it is used. Tested only on motherboard `8BD4` (BIOS F.31).
- **Battery Page:** Shows health against factory capacity, the health trend, the charge level over the last 7 days, and the number of charges in the last 14 days, all from the Windows battery report. The firmware cycle counter reads 0 on `8BD4`, so full cycles are estimated from the energy drawn from the battery.

### Daily Usability & Live Controls
- **Live System Tray Icon:** Displays real-time 2-digit CPU temperature directly in the taskbar.
- **Floating Mini HUD:** Compact, always-on-top overlay for at-a-glance thermal and power monitoring.
- **Top 3 CPU Consumers:** Live grouped process strip (e.g., `chrome ×2 6%`) with safe manual termination for single-PID background tasks.
- **Session Peak Stats:** Tracks `Max CPU`, `Max W`, `Max GPU`, `Max Pil W`, and critical event counts.
- **Global Hotkeys:**
  - `Ctrl + Alt + H` — 5-second safe Hibernate (`S4`)
  - `Ctrl + Alt + M` — Turn display off immediately
- **In-App Integration:** One-click toggles in Settings for Desktop Shortcut, Start Menu Shortcut, and Run at Windows Startup.

---

## Quick Start

1. **Install a CPU Telemetry Backend (One-Time Setup — Pick One):**
   - **Recommended:** Install the officially signed **PawnIO** driver from [pawnio.eu](https://pawnio.eu).
   - **Alternative:** If you already use `HWiNFO64`, enable *Settings → Shared Memory Support*.
2. **Run:** Launch `VictusHallGuard.exe` (automatically requests Administrator privileges via embedded `app.manifest` so `PawnIO` telemetry works out of the box).
3. **Configure Startup (Optional):** Open **Settings** inside the app to enable Windows Startup and create Desktop/Start Menu shortcuts.

---

## Building from Source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64.

```powershell
# Run unit tests
dotnet test -c Release

# Publish single-file executable (~5 MB, framework-dependent)
dotnet publish src/VictusHallGuard/VictusHallGuard.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:DebugSymbols=false -o dist
```

---

## Project Structure

```text
src/VictusHallGuard/
├── Models/          # Guard state, configuration, and session statistics
├── Services/
│   ├── Guard/       # Thermal guard engine, crash-safe power journal, HP BIOS fan and charge control
│   └── Telemetry/   # HWiNFO64, PawnIO/LHM, NVML, battery report, and sensor sanity filters
└── UI/              # Battery page, Floating Mini HUD, and Emergency Countdown
tests/VictusHallGuard.Tests/
```

---

## License

[MIT](LICENSE)
