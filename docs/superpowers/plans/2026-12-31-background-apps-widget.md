# Background Apps Widget Implementation Plan

**Goal:** Show and close apps left running without a window from the floating widget.

**Architecture:** A pure finder decides what is a background app from a process/window snapshot. A Win32 service takes snapshots and ends apps. The widget renders the result; `MainWindow` owns config and scheduling.

**Spec:** `docs/superpowers/specs/2026-12-31-background-apps-widget-design.md`

## Review Focus

- Reused parent PID: a process must not be attached to a newer "parent".
- App update changes the versioned path: the app must still be recognized.
- Window reopened just before the click: nothing is ended.
- Guard launched by a listed app: that app is never listed.
- Widget at the right screen edge: the count must not push it off screen.

## Tasks

- [x] 1. `BackgroundAppFinder.Find(...)` and `KeyFor(path)` in `Services/Telemetry/BackgroundAppFinder.cs`, tests first in `BackgroundAppFinderTests.cs`.
- [x] 1b. `BackgroundAppFinder.FindServers(...)` for listening runtimes, tests first in the same file.
- [x] 2. `BackgroundAppService.Scan(...)` and `Close(...)` in `Services/Telemetry/BackgroundAppService.cs`.
- [x] 3. `SeenWindowApps` and `HiddenBackgroundApps` in `AppConfig`; count, popup and menu in `FloatingWidgetWindow`; scheduling and event log in `MainWindow`.
- [x] 4. Full test run, then a live check with a real tray app and the real widget. Update README.
