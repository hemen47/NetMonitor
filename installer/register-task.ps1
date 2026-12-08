# Run by Setup (as administrator). Registers the collector to run as SYSTEM at every boot:
# admin rights without a UAC prompt, no time limit, restarted by Windows if it crashes.
param([Parameter(Mandatory)][string]$InstallDir)

$ErrorActionPreference = 'Stop'
$TaskName = 'NetMonitor Collector'

$action = New-ScheduledTaskAction -Execute (Join-Path $InstallDir 'NetMonitor.Collector.exe') -WorkingDirectory $InstallDir
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal `
    -Settings $settings -Description 'Records network usage per application for NetMonitor.' -Force | Out-Null
Start-ScheduledTask -TaskName $TaskName
