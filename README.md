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
- The live speed (top cards) comes from the network adapters and includes all apps.
- Per-app live speed ("Now" columns) comes from the collector, which rewrites `C:\ProgramData\NetMonitor\live.txt` every second. It is empty while the collector is not running.
- Any local user can read and change the files in `C:\ProgramData\NetMonitor`, because the app (not elevated) must read the database.
