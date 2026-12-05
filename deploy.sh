#!/usr/bin/env bash
# Build the Pi program on this Linux laptop and copy it to the Raspberry Pi (Linux twin of deploy.ps1).
#
#   ./deploy.sh               publish + copy only
#   ./deploy.sh --install     ... then install the systemd service, udev and sudoers rules (once; asks for the Pi password)
#   ./deploy.sh --restart     ... then restart the service so the new version runs
#   ./deploy.sh --check       ... then run the LiDAR check on the Pi
#   ./deploy.sh --gpio-check  ... then run the LED / E-stop wiring test on the Pi (see WIRING.md)
#   ./deploy.sh --lcd-test    ... then scan I2C for the LCD backpack and show test patterns
#   ./deploy.sh --run         ... then run the program in the foreground (Ctrl+C to stop)
#
# --check, --gpio-check, --lcd-test and --run stop the service first (two copies cannot share the LiDAR and
# the GPIO pins); start it again afterwards with  ./deploy.sh --restart.
#
# Settings (override on the command line, e.g.  PI=cdj5x@tikka.local ./deploy.sh):
#   PI    ssh login of the Pi            (default cdj5x@192.168.1.100)
#   DEST  folder in the Pi user's home   (default lidar-agv)
# Tip: run  ssh-copy-id cdj5x@192.168.1.100  once so ssh/rsync stop asking for the password.
set -euo pipefail

PI="${PI:-cdj5x@192.168.1.100}"
DEST="${DEST:-lidar-agv}"
cd "$(dirname "$0")"
OUT="LidarPi/bin/publish/linux-arm64/"

case "${1:-}" in
  ""|--install|--restart|--check|--gpio-check|--lcd-test|--run) ;;
  *) echo "Unknown option $1 (use --install, --restart, --check, --gpio-check, --lcd-test or --run)"; exit 1 ;;
esac

echo "==> Publishing LidarPi for linux-arm64 (self-contained)"
dotnet publish LidarPi -p:PublishProfile=Pi5-linux-arm64 --nologo -v quiet

echo "==> Copying to $PI:~/$DEST"
# rsync only sends changed files (fast after the first copy); --delete removes files of old
# versions so the Pi can never run a stale LidarPi.dll. Falls back to scp if rsync is missing.
if ssh "$PI" command -v rsync >/dev/null 2>&1 && command -v rsync >/dev/null 2>&1; then
  rsync -az --delete --info=stats1 "$OUT" "$PI:$DEST/"
else
  ssh "$PI" "mkdir -p '$DEST'"
  scp -q -r "$OUT"* "$PI:$DEST/"
fi
# The publish copy does not keep the executable bit on scripts.
ssh "$PI" "chmod +x '$DEST/LidarPi' '$DEST/deploy/install.sh'"
echo "==> Deployed. Version on the Pi: $(ssh "$PI" "stat -c '%y' '$DEST/LidarPi.dll'" | cut -d. -f1)"

# Stops the service if it is running, so a foreground run gets the LiDAR and GPIO pins.
STOP_SERVICE="if systemctl is-active --quiet lidar-agv; then echo '==> Stopping the lidar-agv service (start it again with ./deploy.sh --restart)'; sudo systemctl stop lidar-agv; fi"

case "${1:-}" in
  --install)    ssh -t "$PI" "cd '$DEST' && sudo bash deploy/install.sh" ;;
  --restart)    ssh -t "$PI" "sudo systemctl restart lidar-agv && sleep 2 && systemctl --no-pager --lines=5 status lidar-agv" ;;
  --check)      ssh -t "$PI" "$STOP_SERVICE; cd '$DEST' && ./LidarPi --check --scans 20" ;;
  --gpio-check) ssh -t "$PI" "$STOP_SERVICE; cd '$DEST' && ./LidarPi --gpio-check" ;;
  --lcd-test)   ssh -t "$PI" "$STOP_SERVICE; cd '$DEST' && ./LidarPi --lcd-test" ;;
  --run)        ssh -t "$PI" "$STOP_SERVICE; cd '$DEST' && ./LidarPi" ;;
  "")           if ssh "$PI" "systemctl is-active --quiet lidar-agv"; then
                  echo "==> The service is still running the OLD version: ./deploy.sh --restart"
                fi ;;
esac
