<#
.SYNOPSIS
    Builds the Pi program on Windows and copies it to the Raspberry Pi (Windows twin of deploy.sh).

.DESCRIPTION
    Uses only tools built into Windows 10/11: the .NET SDK, OpenSSH (ssh/scp) and tar.
    WHY tar instead of copying the folder: the self-contained publish folder has ~300 files;
    one archive copies in seconds, and unpacking it into a fresh folder that then replaces the
    old one means a stale LidarPi.dll from an older version can never be left behind.

.EXAMPLE
    .\deploy.ps1                 # publish + copy only
    .\deploy.ps1 -Install        # ... then install the systemd service, udev and sudoers rules (once)
    .\deploy.ps1 -Restart        # ... then restart the service so the new version runs
    .\deploy.ps1 -Check          # ... then run the LiDAR check
    .\deploy.ps1 -GpioCheck      # ... then run the LED / E-stop wiring test (see WIRING.md)
    .\deploy.ps1 -LcdTest        # ... then scan I2C for the LCD backpack and show test patterns
    .\deploy.ps1 -Run            # ... then run the program in the foreground (Ctrl+C to stop)
    .\deploy.ps1 -Pi cdj5x@tikka.local -Check

.NOTES
    If PowerShell refuses to run scripts:  powershell -ExecutionPolicy Bypass -File .\deploy.ps1
    So ssh stops asking for the password, once:
      type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh cdj5x@192.168.1.100 "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys"
    (create the key first with  ssh-keygen -t ed25519  if that file does not exist).
#>
[CmdletBinding()]
param(
    # ssh login of the Pi.
    [string]$Pi = "cdj5x@192.168.1.100",
    # Program folder in the Pi user's home.
    [string]$Dest = "lidar-agv",
    [switch]$Install,
    [switch]$Restart,
    [switch]$Check,
    [switch]$GpioCheck,
    [switch]$LcdTest,
    [switch]$Run
)

$ErrorActionPreference = "Stop"
Set-Location -Path $PSScriptRoot

# Runs a native command and stops the script if it fails (PowerShell 5.1 does not do that by itself).
function Invoke-Native {
    param([string]$What, [scriptblock]$Command)
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

Write-Host "==> Publishing LidarPi for linux-arm64 (self-contained)"
Invoke-Native "dotnet publish" { dotnet publish LidarPi -p:PublishProfile=Pi5-linux-arm64 --nologo -v quiet }

$publishDir = Join-Path $PSScriptRoot "LidarPi\bin\publish\linux-arm64"
$archive = Join-Path $env:TEMP "lidarpi-publish.tgz"
Write-Host "==> Packing $publishDir"
Invoke-Native "tar" { tar -czf $archive -C $publishDir . }

Write-Host "==> Copying to ${Pi}:~/$Dest"
Invoke-Native "scp" { scp -q $archive "${Pi}:lidarpi-publish.tgz" }
# Unpack into a new folder, then swap it in. tar from Windows stores no Unix permissions,
# so the executable bits are set again here. Only single quotes inside: Windows PowerShell 5.1
# mangles double quotes in arguments passed to native programs such as ssh.
$unpack = "set -e; rm -rf '$Dest.new' '$Dest.old'; mkdir '$Dest.new'; " +
          "tar -xzf lidarpi-publish.tgz -C '$Dest.new'; rm lidarpi-publish.tgz; " +
          "chmod +x '$Dest.new/LidarPi' '$Dest.new/deploy/install.sh'; " +
          "if [ -d '$Dest' ]; then mv '$Dest' '$Dest.old'; fi; mv '$Dest.new' '$Dest'; rm -rf '$Dest.old'; " +
          "echo '==> Deployed. Version on the Pi:' `$(stat -c %y '$Dest/LidarPi.dll' | cut -d. -f1)"
Invoke-Native "unpack on the Pi" { ssh $Pi $unpack }
Remove-Item $archive -ErrorAction SilentlyContinue

# Stops the service if it is running, so a foreground run gets the LiDAR and GPIO pins.
$stopService = "if systemctl is-active --quiet lidar-agv; then echo '==> Stopping the lidar-agv service (start it again with .\deploy.ps1 -Restart)'; sudo systemctl stop lidar-agv; fi"

if ($Install)       { ssh -t $Pi "cd '$Dest' && sudo bash deploy/install.sh" }
elseif ($Restart)   { ssh -t $Pi "sudo systemctl restart lidar-agv && sleep 2 && systemctl --no-pager --lines=5 status lidar-agv" }
elseif ($Check)     { ssh -t $Pi "$stopService; cd '$Dest' && ./LidarPi --check --scans 20" }
elseif ($GpioCheck) { ssh -t $Pi "$stopService; cd '$Dest' && ./LidarPi --gpio-check" }
elseif ($LcdTest)   { ssh -t $Pi "$stopService; cd '$Dest' && ./LidarPi --lcd-test" }
elseif ($Run)       { ssh -t $Pi "$stopService; cd '$Dest' && ./LidarPi" }
else {
    ssh $Pi "systemctl is-active --quiet lidar-agv"
    if ($LASTEXITCODE -eq 0) { Write-Host "==> The service is still running the OLD version: .\deploy.ps1 -Restart" }
}
