# Developer install: builds LMonitor from source and installs it for the current user
# (needs the .NET 8 SDK; the built exe needs the .NET 8 Desktop Runtime).
# End users should download the release exe instead: it is its own installer.
#   powershell -ExecutionPolicy Bypass -File install.ps1
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$exe = Join-Path $env:LOCALAPPDATA 'Programs\LMonitor\LMonitor.exe'

if ($Uninstall) {
    if (-not (Test-Path $exe)) { Write-Host 'LMonitor is not installed.'; return }
    & $exe --uninstall --quiet | Out-Host
    return
}

$publish = Join-Path ([IO.Path]::GetTempPath()) 'lmonitor-dev-publish'
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish (Join-Path $PSScriptRoot 'src') -c Release -o $publish -nologo -v q -p:PublishSingleFile=true -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

# Installs (stops a running LMonitor first), connects Claude, registers autostart and the uninstall entry.
& (Join-Path $publish 'LMonitor.exe') --install --quiet --no-launch | Out-Host

# Start through Explorer so the tray app does not belong to the process tree that ran this script.
Start-Process explorer.exe -ArgumentList "`"$exe`""
Write-Host "Done: $exe"
