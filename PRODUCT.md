# VictusHallGuard — Product Truth

## What It Is
VictusHallGuard is a lightweight native Windows (.NET 8 WPF) thermal and unattended-lid protection utility purpose-built for the HP Victus 16-s0xxx (motherboard 8BD4, AMD Ryzen 7 7840HS, NVIDIA RTX 4060 Laptop GPU) whose faulty Hall/IR daughterboard cable (`JIR1`) has been physically disconnected.

## Audience & Real Usage Scene
The owner of this gaming/workstation laptop using it at a desk or carrying it in a backpack, often under dim or mixed indoor lighting while gaming, coding, or running long tasks. They open the window briefly to verify thermal safety at a glance, toggle stay-awake bypass during downloads/renders, or trigger a one-click safe `Hibernate (S4)` before closing the lid and packing the laptop.

## Core Mechanism & Guarantees
- **Multi-layer zero-WinRing0 telemetry:** HWiNFO64 Shared Memory → signed PawnIO (`LibreHardwareMonitorLib 0.9.6`) → native `nvml.dll` with D3Cold anomaly filtering → Windows ACPI/PerfCounter fallback. Never shows false-green Healthy when CPU temperature is unavailable.
- **No raw EC writes:** Smart Fan (on by default; holds about 70°C at 2000–5000 RPM, with full speed as backup) and the opt-in Automatic Max Fan use HP BIOS WMI, never raw EC registers, and hand control back to BIOS Auto on cooldown, sleep, hibernate, exit, or the next launch after a crash.
- **Opt-in charge limit:** Stops charging at 80% and resumes at 75% through HP BIOS WMI while the app runs, claims protection only after BIOS readback, and restores normal charging when turned off, on exit, or on the next launch after a crash.
- **Graduated thermal protection:** 82°C Warning → 90°C Critical (crash-safe journaled CPU boost cap via `PROCTHROTTLEMAX`) → 95°C Emergency (30s cancellable countdown → `Hibernate S4`).
- **Unattended-lid protection:** Replaces the missing Hall sensor with idle-based `Hibernate (S4)` (10 min battery / 20 min AC) plus a one-click `Hibernate (S4)` action and Stay-Awake bypass.

## Constraints
- Native Windows WPF desktop application (`net8.0-windows`), 960×640 default window, resizable down to 840×580, plus System Tray icon and topmost 30s emergency countdown modal.
- Turkish UI copy, crisp legibility, zero webview/Electron overhead, instant 2-second live updates.
