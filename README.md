# NetMonitor

Personal network monitor for Windows 11. Shows live speed, and download/upload per application
for any date range, with a chart.

## Download

Get `NetMonitor-Setup-<version>.exe` from the [Releases page](https://github.com/hemen47/NetMonitor/releases/latest)
and run it. It includes the .NET runtime, so nothing else is needed. See [Build the installer](#build-the-installer)
for what Setup does and the SmartScreen warning.

## How it works

```
 Windows kernel ──ETW events (PID + bytes)──▶ NetMonitor.Collector (SYSTEM, no window)
                                                    │ every 15 s
                                                    ▼
                                C:\ProgramData\NetMonitor\usage.db (SQLite)
                                                    │ reads
                                                    ▼
                                 NetMonitor.App (window + tray icon, runs as you)
```

| Project | What it is |
|---|---|
| `src/NetMonitor.Core` | Shared code: SQLite database, models, byte formatting |
| `src/NetMonitor.Collector` | Background program. Listens to Windows kernel network events (ETW) and saves bytes per app per minute. Needs admin rights. |
| `src/NetMonitor.App` | WPF app with Windows 11 look (WPF-UI), charts (LiveCharts2) and tray icon |
| `installer/` | Inno Setup script that builds `NetMonitor-Setup.exe` |
| `scripts/` | Publish and build-installer scripts |

Startup:
- The collector runs from a **scheduled task** at boot, as SYSTEM. This gives it admin rights without a UAC prompt, and Windows restarts it if it crashes.
- The app starts at logon from `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` with `--minimized`, so it goes straight to the tray. The "Start with Windows" switch in the app controls this entry.

Data: rows are per minute for 30 days, then merged into 15-minute rows.

## Proxy and VPN apps (v2rayN, xray, sing-box, ...)

When a proxy carries an app's traffic, Windows reports the same bytes twice: once for the app
(through the TUN adapter, or to the local proxy port such as `127.0.0.1:10808`), and again for the
relay (xray, sing-box, ...) when it sends them on to the server. NetMonitor charges the bytes to the app,
and keeps for the relay only what is left over: protocol overhead and traffic that came from
elsewhere (for example other devices using the proxy). Android does the same for VPN apps.

- Known relays are listed in `src/NetMonitor.Core/ProxyRelays.cs`.
- Tunnel adapters (Wintun, sing-tun, Tailscale) are left out of the live speed, so it is not doubled either.
- Version 0.2.0 fixes older data once, when the collector starts: for each stored minute it takes off
  the relays up to what the other apps moved. A copy of the database is saved first as
  `C:\ProgramData\NetMonitor\usage.before-relay-fix.db`. The result is written to `collector.log`.

## Using the app

- **Charts:** mouse wheel zooms the time axis, dragging pans it, the zoom button resets it. The zoom
  stays when the data refreshes; it resets only when you pick other days or another bar size. Drag the
  gap between the table and the charts, or between the two charts, to resize them.
- **Select an app** in the table: both charts show only that app. Select it again, or "Show all apps",
  to go back to all apps.
- **Over time:** download and upload stacked in one bar. Pick the bar size (15 minutes, hour, day) or
  leave it on Auto.
- **Last 5 minutes:** live speed of the PC, or of the selected app.
- **Update every:** how often speeds, the live chart and a recording update (0.25 s to 5 s). Per-app
  speeds come from the collector every 0.5 s.
- **Record:** press Record, do something, press Stop. "Show recording" shows only that session in the
  table, donut and bars; "Show dates" shows the selected days again. A recording only reads the
  collector's running totals: it changes nothing that is stored and keeps counting while the days are
  shown. It is not saved; the X button discards it.

## Requirements

- Windows 10/11, an administrator account
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), or Visual Studio 2022/2026 with the ".NET desktop development" workload

## Build

```powershell
dotnet build NetMonitor.sln
```

## Run while developing

1. Start the collector from an **administrator** terminal (Ctrl+C stops it):
   ```powershell
   dotnet run --project src\NetMonitor.Collector
   ```
2. Start the app from a normal terminal, or press F5 in Visual Studio with `NetMonitor.App` as startup project:
   ```powershell
   dotnet run --project src\NetMonitor.App
   ```

## Build the installer

Needs [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`).

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-installer.ps1
```

Output: `dist\NetMonitor-Setup-<version>.exe`. It is self-contained: the .NET runtime is
included, so the target PC needs nothing else. To release a new version, change `<Version>`
in `Directory.Build.props` and build again; installing over the old version upgrades it and keeps the data.

Setup does this (`installer\NetMonitor.iss`):
1. Copies the app to `C:\Program Files\NetMonitor` and adds a Start menu entry.
2. Registers the "NetMonitor Collector" scheduled task (SYSTEM, at boot) and starts it.
3. If "Start with Windows" is ticked, adds the app to your startup.

Uninstall from Settings > Apps > Installed apps. It asks whether to delete the usage history.

Logs: `C:\ProgramData\NetMonitor\collector.log`

The installer is not code-signed. On another PC, after downloading it, Windows SmartScreen shows
"Windows protected your PC": click "More info", then "Run anyway".

## Known limits

- Traffic of Windows services is shown as "Host Process for Windows Services" (`svchost.exe`), not per service.
- ETW counts TCP/UDP payload bytes, so totals are a little lower than your router or ISP reports.
- Traffic to the PC itself (127.0.0.1 / ::1) is ignored.
- Nothing is recorded while the collector is not running.
- The live speed (top cards) comes from the network adapters that have a gateway and includes all apps.
- The repair of old data is an estimate: traffic of other apps that did not go through the proxy
  in the same minute (LAN copies, for example) is also taken off the relays, and minutes where only
  the system proxy was used (no TUN) lose some relay traffic they really had.
- Per-app live speed ("Now" columns) comes from the collector, which rewrites `C:\ProgramData\NetMonitor\live.txt` every half second. It is empty while the collector is not running.
- Any local user can read and change the files in `C:\ProgramData\NetMonitor`, because the app (not elevated) must read the database.
