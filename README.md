# PC Monitor

A hardware monitor and gaming companion for Windows. It shows live sensors on one dashboard, tracks game sessions on its own, and draws an FPS overlay. A Checkup page explains in plain English what's holding your PC back.

Built with WPF on .NET 10, on top of [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor).

## Install

1. Download `PCMonitor-<version>-win-x64.zip` from Releases and unzip it anywhere. It's self-contained, so you don't need to install .NET.
2. Run `PCMonitor.exe`. Windows SmartScreen may warn you because the exe isn't code-signed. Choose **More info → Run anyway**.
3. For CPU temperature, clocks and fan sensors, click **Install PawnIO** on the Home banner. It downloads the [PawnIO](https://pawnio.eu/) driver's official installer and runs it only if it's signed by PawnIO's developer.
4. Most sensors need admin rights. Use **Restart as admin**, or turn on **Settings → Start with Windows**. That option offers to install the app into Program Files and start it as admin at sign-in (see [Security](#security)).

Requires 64-bit Windows 10 or 11. It has mainly been tested on one PC (Ryzen 7000, RTX 50, ASUS AM5 board), so reports from other hardware are welcome. **Settings → Report a problem** copies a short report to your clipboard.

## What it does

**Home and sensors**
- **Home:** CPU (temperature, load, clock, power, CCD), GPU (temperature, hot spot and memory junction where reported, load, clocks, power, fan, VRAM, and what's limiting it), memory, drives, network with live ping and jitter, and cooling. Cards can be hidden and reordered; hover a value to see its last 5 minutes.
- **Sensors** (tabs): every sensor with min and max, processes (CPU, memory, GPU and VRAM per app), CPU cores (load, clock, effective clock, temperature, power per core, by CCD) and drives (SMART health, wear and a wear forecast). Sensors the driver can't read show `--` instead of placeholder values.
- **History:** one row every 5 s, kept 14 days, charts from 1 h to 7 days, CSV export. The 90-day view plots one point a day at the *same load* (GPU at full power, CPU over 80%, CPU idle), so a slow climb really means dust or drying paste.

**Games**
- **Sessions & benchmarks:** every game you play is recorded by itself, including light games that barely use the GPU (anything run from a Steam, Epic, EA, Xbox or Riot folder). Each session keeps average and max temperatures, power, VRAM peak, FPS with 1% and 0.1% lows computed from **every frame**, a timeline of FPS and temperatures, and how much of the time heat or power held the hardware back.
- **Benchmarks** (Ctrl+Alt+B): record until you stop, or exactly 30 / 60 s. Every frame is saved as CSV in Documents\PCMonitor\Benchmarks; tick two runs to see their frame-time graphs and percentile curves side by side.
- **Overlay** (Ctrl+Alt+O): click-through, refreshed 4 times a second, on any monitor. FPS with 1% low (and the FPS actually shown when it differs), frame-time graph, stutters, CPU- or GPU-bound, click-to-photon latency, temperatures, clocks, VRAM, RAM, power, ping with jitter, session timer. Styles, sizes, corners or drag anywhere, FPS target colours, auto-hide and per-game layouts. Shows over borderless and windowed games; exclusive fullscreen covers it. Widgets for a second screen live on the same page.
- **FPS** comes from Intel's [PresentMon](https://github.com/GameTechDev/PresentMon) 2 (MIT licence). The zip includes it in `tools`. With the single exe, **Settings → Download PresentMon** fetches version 2.6.0 from Intel's GitHub and keeps it only if it matches the published hash or carries Intel's signature. PC Monitor reads PresentMon's columns by name: frame time, whether each frame was displayed, GPU busy time (to tell CPU-bound from GPU-bound) and click-to-photon latency. Stutters are frames over twice the moving median of the frames around them. The 1% low is the average FPS of the slowest 1% of frames, everywhere.

**Performance**
- **Profiles & game mode** (tabs): one-click setups (Quiet, Gaming, Max), rules such as "quiet at night", "when OBS runs" or "when the GPU is over 80 °C", and game mode (power plan, game priority, lowering apps you pick while a game runs).
- **GPU tuning (NVIDIA only; hidden on other cards):** power limit, fan curve, clock offsets and an efficiency preset (lower power limit plus a small core offset: most of an undervolt's benefit without a curve editor). Nothing is applied until you press Apply, and everything is undone when the app exits unless you choose to apply it at start.

**Health**
- **Checkup** (tabs: Checkup, Crashes & uptime, System, Stress test): RAM below its rated speed (EXPO/XMP off), monitor below its maximum refresh rate (with a one-click switch that reverts unless you keep it) or plugged into the motherboard, PCIe lanes, crashes, heat while gaming (against each CPU's own limit: 95 °C for most Ryzen, 89 °C for Ryzen 7000 X3D, 100 °C for Intel), full or worn drives, antivirus or firewall off, and more. The health score only counts real problems.
- **Network:** connection, drops, live per-app traffic, speed test, lag under load (bufferbloat) and ping to the game servers you add.

**Settings** start with **What's working**: admin rights, the PawnIO driver, PresentMon and Start with Windows, each with what it unlocks and a button to fix it. Alerts are in one place (thresholds, learned "hotter than usual" alerts, Windows / Discord delivery, quiet hours) with a history of recent alerts, and there's a list of keyboard shortcuts.

## Security

- **Start with Windows** uses a Task Scheduler task. To start as admin with no UAC prompt, the app must be installed into `C:\Program Files\PCMonitor`, where normal programs can't change files. A portable copy can only start without admin.
- An admin copy only runs PresentMon from its own `tools` folder, and only if the file carries a valid Intel signature.
- **Updates** are staged as a full app folder and offered only when strictly newer. For a Program Files install the staging folder is inside the install folder (admins only). A copy running as admin from anywhere else refuses staged updates and asks to be restarted without admin.
- **Settings and data files** are written crash-safe (temp file, then swapped in, with a `.bak`), and settings are range-checked when loaded.

## Privacy

No accounts, no telemetry. The app only connects to the internet for these:
- **Pinging** the ping target you set (1.1.1.1 by default) and any game servers you add.
- **PresentMon**, downloaded from github.com, only when you click Download.
- **PawnIO's installer**, downloaded from github.com, only when you click Install PawnIO.
- **The update check**, which asks api.github.com for the latest release every 12 hours. It can be turned off in Settings → Updates.
- **The network speed test**, which uses speed.cloudflare.com, only when you run it.
- **Discord notifications**, sent only to a webhook URL you paste in.

Data stays on your PC:
- `%AppData%\PCMonitor` holds settings and `errors.log`.
- `%LocalAppData%\PCMonitor` holds history, sessions, benchmarks and the alert history. Benchmark frame times go to Documents\PCMonitor\Benchmarks.

## Build

```
powershell -ExecutionPolicy Bypass -File publish.ps1
```

This builds a self-contained single-file app into `dist\PCMonitor\`, runs the self-tests, and zips the app as `dist\PCMonitor-<version>-win-x64.zip`. For day-to-day work, `dotnet build -c Release` is enough.

Test hooks:
- `--selftest <file>` runs the logic tests, writes PASS/FAIL lines and exits non-zero if any fail.
- `--screenshot <folder>` saves a PNG of every page, the overlay and a widget. It hides your Wi-Fi name.
- `--dump <file>` writes every sensor reading.
- `--theme Light` (or `Dark`, `"OLED black"`) forces a theme.

The test hooks don't take over from a copy that's already running. Errors go to `%AppData%\PCMonitor\errors.log` (rotated at 1 MB to `errors.old.log`). An error on a page is logged and the app keeps running. Failures the app deliberately carries on after are logged once per run, marked `[ignored]`.

## Known limits

- **Sensor library version:** LibreHardwareMonitorLib 0.9.7-pre785, the newest build. Newer builds mostly add support for new chips; update it and check a `--dump` as admin before shipping.
- **Some motherboard fan chips** (for example the Nuvoton NCT6701D on ASUS B850 boards) are detected but not yet read by any library version. Their fans and voltages are hidden rather than shown as placeholders.
- **RTX 50-series cards** don't report a hot spot temperature.
- **Without admin rights**, per-core clocks, CPU and board temperatures, fans, SMART data and FPS aren't available.
- **GPU tuning** is NVIDIA-only. AMD and Intel cards are monitored but not tuned. GeForce has no public voltage/frequency-curve API, so true undervolting still needs MSI Afterburner.
- **Frame generation:** PresentMon 2.6 can't tell NVIDIA DLSS frame-generated frames from real ones, so with frame generation on, FPS includes generated frames.
- **Ryzen power limits** (PPT/TDC/EDC) aren't exposed by the sensor library, so the CPU "limited by" only knows about heat.
- **Per-process GPU use** is the busiest GPU engine for that process, as in Task Manager.
