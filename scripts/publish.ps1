# Builds release versions of the collector and the app into .\publish
# Self-contained: the .NET runtime is included, so the target PC needs nothing installed.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'publish'

if (Test-Path $out) { Remove-Item $out -Recurse -Force }

foreach ($project in 'NetMonitor.Collector', 'NetMonitor.App') {
    dotnet publish "$root\src\$project\$project.csproj" -c Release -r win-x64 --self-contained true `
        -p:DebugType=none -o $out
    if ($LASTEXITCODE -ne 0) { throw "Publishing $project failed." }
}
Write-Host "Published to $out"
