using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PCMonitor;

public static class Changelog
{
    public static readonly Dictionary<string, string[]> Notes = new()
    {
        ["3.5.4"] = new[]
        {
            "Has its own icon, and adds desktop and Start menu shortcuts after installing. Settings has an Add desktop shortcut button if you deleted it.",
            "With Start with Windows on, the shortcut opens the app with admin rights and no UAC prompt.",
            "Install PawnIO button: downloads PawnIO's official installer, checks it's signed by PawnIO's developer and runs it.",
            "The zip now includes PresentMon, so FPS works without a separate download.",
            "Laptops: if the sensor library misses the NVIDIA GPU, it's read from NVIDIA's driver instead. If it can't be read at all, Home and Checkup say why, for example when the laptop's GPU mode has switched it off.",
            "Laptops no longer get told their screen is plugged into the motherboard.",
            "Laptops: the NVIDIA GPU's sensors are only read while something is using it, so the app doesn't keep it awake and drain the battery. While it's idle, load and VRAM still come from Windows.",
        },
        ["3.5.3"] = new[]
        {
            "Updates itself: checks GitHub every 12 hours, downloads a new version in the background, and offers Restart to update once its signature checks out. Settings → Updates.",
        },
        ["3.5.2"] = new[]
        {
            "Fixed: Start with Windows couldn't install into Program Files when the app was run from the single-file download.",
        },
        ["3.5.1"] = new[]
        {
            "GPU tuning and Overlay explain whatever you hover or tab to in a panel on the right.",
            "Temperature gauges colour each segment from cool to hot, units sit smaller beside big numbers, and the History chart's readout is easier to scan.",
        },
        ["3.5.0"] = new[]
        {
            "Much less text. Each card has one line saying what it does; the rest sits behind a ? or More. Hardware safety limits stay in view.",
            "Admin rights come up once: on Home, and as Limited in the sidebar (click it to restart as admin). Locked values show a lock instead of --.",
            "Each metric keeps one colour everywhere, overlay and widgets included. Your accent colour is now only for the interface.",
            "Icons in the sidebar and Checkup, clearer Checkup groups (to fix, suggestions, passed), readable contrast in every theme, larger dashboard stats.",
        },
        ["3.4.1"] = new[]
        {
            "Darker theme with sharper cards, segmented gauges and monospace numbers.",
        },
        ["3.4.0"] = new[]
        {
            "Runs on .NET 10 with the newest sensor library, which knows more recent CPUs, GPUs and boards.",
        },
        ["3.3.0"] = new[]
        {
            "Leaner: 24 pages became 10. Sensors, Checkup and Profiles group their pages as tabs. Removed the phone view, lighting, DNS switcher, cleanup, startup apps, security page, wallpaper stats, crosshair, stats pictures, energy estimate and the game library page (games are still detected).",
            "FPS from PresentMon 2: frames actually shown, CPU- or GPU-bound from GPU busy time, click-to-photon latency, and stutters measured against the frames around them. The overlay refreshes 4 times a second and can sit on any monitor.",
            "Session FPS, 1% and 0.1% lows now come from every frame, and each session has a timeline of FPS and temperatures.",
            "Benchmarks save every frame (Documents → PCMonitor → Benchmarks), draw a frame-time graph and compare two runs. 30 s and 60 s runs.",
            "CPU heat limit per model (89 °C on Ryzen X3D, 100 °C on Intel), ping jitter and loss bursts, an efficiency (undervolt-style) GPU preset, and the dust chart compares the same load each day.",
            "Settings: what's working (admin, PawnIO, PresentMon) with one-click fixes, all alerts in one place with a history, and a list of keyboard shortcuts.",
            "Safer and sturdier: an admin copy outside Program Files no longer runs staged updates, the GPU power limit is undone on exit, the old phone-view firewall rule is removed, errors no longer close the app, and all data files are written crash-safe.",
        },
        ["3.2.1"] = new[]
        {
            "Sessions now catch light games: anything you play from your Steam, Epic, EA, Xbox or Riot game folders is recorded, even when it barely uses the GPU.",
        },
        ["3.2.0"] = new[]
        {
            "Safer admin start: Start with Windows now installs PC Monitor into Program Files first, and an admin copy only runs PresentMon and updates from its own folder.",
            "One-click PresentMon download for FPS (checked for Intel's signature). The overlay can show GPU and CPU clocks and the GPU hot spot, and the frame-time graph has a scale.",
            "Lighter in the background: no redrawing while minimised, slower process sampling when nothing needs it.",
            "Health score only counts real problems; suggestions like an old BIOS no longer lower it. Extra pages moved under More tools in the sidebar.",
            "Share a session as a picture, EA app and Xbox games in the library, phone view logs in once with a cookie, settings saves can't be cut off half-way.",
        },
        ["3.1.0"] = new[]
        {
            "Light, dark and OLED-black themes, plus a size setting for high-resolution desktops (Settings → Look and units).",
            "Overlay editor (Gaming → Overlay): styles, size, drag-anywhere, FPS target colours, auto-hide, stutter counter, per-game layouts, crosshair (Ctrl+Alt+X).",
            "Profiles & rules: one-click setups (Quiet, Gaming, Max) and rules like \"quiet at night\" or \"dim when away\". Smart alerts learn your normal temperatures.",
            "Dashboard: hover any value for its last 5 minutes, click a gauge to open its history, show/hide/reorder cards, compact mode, health score.",
            "Search (Ctrl+F), page shortcuts (Ctrl+1-9), game library, multiple widgets, weekly report, drive wear forecast, lag-under-load test and more.",
        },
    };
}
