# VictusHallGuard

![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)
![Windows 11 x64](https://img.shields.io/badge/Windows%2011-x64-0078D6?style=flat-square)
[![Latest release](https://img.shields.io/github/v/release/senoldak/VictusHallGuard?style=flat-square)](https://github.com/senoldak/VictusHallGuard/releases/latest)
[![Build](https://img.shields.io/github/actions/workflow/status/senoldak/VictusHallGuard/build.yml?branch=main&style=flat-square)](https://github.com/senoldak/VictusHallGuard/actions/workflows/build.yml)
[![MIT License](https://img.shields.io/badge/License-MIT-gray?style=flat-square)](LICENSE)

A small Windows tray app that keeps an HP Victus 16 from overheating when its lid sensor cable is unplugged. It watches temperatures, adjusts the fans, hibernates the laptop if you forget it, and can limit battery charging to 80%.

It is built for and tested on one model: Victus 16-s0xxx, motherboard `8BD4`, Ryzen 7 7840HS, RTX 4060. The interface is in Turkish.

## Why it exists

On the Victus 16, the lid (Hall) sensor and an infrared temperature sensor share one small board, connected by the `JIR1` cable. When that board fails, the screen can go black at random. Unplugging the cable stops the black screens and causes new problems:

- Closing the lid no longer puts the laptop to sleep, so it can overheat in a backpack.
- OMEN Gaming Hub shows `--` instead of temperatures, and the firmware can fall back to a 45 W processor limit.
- The fans can stay off while the processor heats up. On the test laptop with BIOS F.31, both fans read 0 RPM at 74°C.

Many monitoring tools are no help here because they rely on the `WinRing0` driver, which Windows Defender blocks and some anti-cheat systems reject. VictusHallGuard does not use it.

## Install

You need Windows 11 x64, the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0), and hibernation turned on in Windows.

1. Set up a source for processor temperatures. Install the signed [PawnIO](https://pawnio.eu) driver, or turn on *Shared Memory Support* in HWiNFO64 if you already use it.
2. Download `VictusHallGuard.exe` from the [latest release](https://github.com/senoldak/VictusHallGuard/releases/latest) and run it. It asks for administrator rights, which the sensors and HP BIOS calls need.
3. To start it with Windows, open **Ayarlar** (Settings) and turn on **Windows açılışında otomatik başlat**.

Closing the window leaves the app running in the tray. To quit, right-click the tray icon and choose **Çıkış**.

## What it does

### Overheating

| Processor temperature | Response |
| --- | --- |
| 82°C | Shows a warning |
| 90°C | Turns off CPU boost and plays a sound |
| 95°C for 10 seconds | Starts a 30-second countdown, then hibernates |

You can cancel the countdown, which pauses it for 10 minutes. The temperatures are adjustable in Settings. If the app crashes while boost is off, the next launch restores your original power settings.

### Forgotten laptop

With no keyboard or mouse input, the laptop hibernates after 10 minutes on battery or 20 minutes plugged in. A countdown gives you time to cancel. For long downloads or renders, turn on **Oturumu Açık Tut** (stay awake).

It also hibernates when the battery falls to 8%.

### Fans

**Akıllı Fan** (smart fan) is on by default. It looks for the lowest fan speed that holds the processor and GPU near 70°C.

| Temperature | Fans |
| --- | --- |
| 65°C | Start at 2000 RPM |
| Above 72°C | Speed up in small steps, to 5000 RPM at most |
| Below 66°C | Slow down in small steps |
| At or below 58°C for a minute | Go back to BIOS control |
| CPU at 85°C or GPU at 80°C for 6 seconds | Run at full speed until both stay at or below 75°C for 20 seconds |

A sudden rise in processor power also speeds up the fans before the temperature follows. Short spikes are smoothed out.

**Otomatik Max Fan** (Automatic Max Fan) is off by default and has no speeds in between. Both fans run at full speed once the CPU stays at 80°C or the GPU at 70°C for 6 seconds. The BIOS takes over again after 20 seconds at or below 68°C (CPU) and 58°C (GPU). Full speed is loud, and short temperature spikes can trigger it often. While Akıllı Fan is on, its higher limits for full speed apply instead.

Other fan control tools may conflict with either mode. Fan control was tested with BIOS F.31, but not yet under long gaming loads.

### Battery

The **Pil** page shows battery health against factory capacity, how it changed over time, the last 7 days of charge levels, and how many times you charged in the last 14 days. The data comes from the Windows battery report. This laptop reports a cycle count of 0, so the app estimates full cycles from the energy drawn from the battery.

The charge limit is off by default. When you turn it on, charging stops at 80% and resumes at 75%, and the laptop keeps running from the charger. **Bir kez %100 doldur** charges to 100% once, for example before a trip.

- The limit works only while the app is running. The battery can charge past 80% while the laptop sleeps, hibernates, or is shut down.
- A battery that is already above 80% stays at its level until you use it.
- The charge limit was tested with BIOS F.31.

On battery, the app also turns off CPU boost to reduce heat and power use. You can change this in Settings.

### Everyday use

- The tray icon shows the current CPU temperature.
- A small floating widget can stay on top of other windows. It is see-through until you point at it or a warning appears.
- The widget counts apps that keep running after you close their window, such as WhatsApp, and local servers such as `node :3000`. Click the count to see their RAM use and end them with **✕**.
- The main page lists the three programs using the most CPU and can close some of them.
- A warning appears if the GPU stays hot while idle, or if the battery drains fast while the CPU is quiet.
- `Ctrl+Alt+H` hibernates after 5 seconds. `Ctrl+Alt+M` turns off the screen.

About the widget's background list:

- **✕** ends the program at once, including anything it started, so a server loses unsaved state.
- An app appears after the widget has seen its window once, about 10 seconds after the window closes. Right-click an app and choose **Bunu Gösterme** to hide it.
- **Uygulamaları kapat** closes the apps but not the servers.
- Windows can start WhatsApp again to deliver a notification. It then returns to the list.

## Changes to your laptop

With default settings, the app reads sensors, sets fan speeds, and changes the Windows CPU boost settings, which it restores afterwards. To stop fan commands, turn off both fan modes in Settings. It sends no charging commands until you turn the charge limit on.

Fan and charge control go through HP's own BIOS interface and never write to the embedded controller directly. The app reports either feature as active only after measuring the fans at speed or reading the charge mode back. Both return to normal when you turn them off, when you exit, or at the next launch after a crash. The fans also return to normal before sleep or hibernation.

Settings and logs are in `%APPDATA%\VictusHallGuard`.

## Sensor details

- CPU data comes from HWiNFO64 if it is running, then PawnIO through `LibreHardwareMonitorLib`, then Windows ACPI. If no source works, the app shows a sensor warning instead of a normal status.
- GPU data comes from NVIDIA's `NVML`. The app does not wake a sleeping GPU to read it.
- `NVML` sometimes reports impossible values on this laptop, such as 588 W while idle. The app ignores those, and also ignores an idle GPU temperature that has not changed for 60 seconds.

## Build from source

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
# Run the tests
dotnet test -c Release

# Build a single exe in the dist folder
dotnet publish src/VictusHallGuard/VictusHallGuard.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:DebugType=none -p:DebugSymbols=false -o dist
```

The code is in `src/VictusHallGuard`: `Services/Guard` holds the protection logic and HP BIOS control, `Services/Telemetry` reads the sensors, and `UI` holds the windows and pages.

## License

[MIT](LICENSE)
