#!/usr/bin/env bash
# One-time setup of the Raspberry Pi for LidarPi. Run it ON THE PI from the program folder:
#
#   cd ~/lidar-agv && sudo bash deploy/install.sh              # install / update everything
#   cd ~/lidar-agv && sudo bash deploy/install.sh --uninstall  # remove the service and the rules
#
# What it does (each step is safe to repeat):
#   1. adds the user to the gpio, i2c and dialout groups
#   2. enables the I2C bus for the LCD (raspi-config)
#   3. installs the udev rule that creates /dev/rplidar
#   4. installs the sudoers rule that allows only "/sbin/shutdown -h now" (checked with visudo)
#   5. installs, enables and starts the systemd service lidar-agv (auto-start at boot)
# The files in deploy/ are templates for the user "cdj5x" in /home/cdj5x/lidar-agv; this script
# fills in the real user (the one who ran sudo) and the real folder.
set -euo pipefail

if [[ $EUID -ne 0 ]]; then
  echo "Run with sudo:  sudo bash deploy/install.sh" >&2
  exit 1
fi

DEPLOY_DIR="$(cd "$(dirname "$0")" && pwd)"
APP_DIR="$(dirname "$DEPLOY_DIR")"
USER_NAME="${SUDO_USER:-}"
if [[ -z "$USER_NAME" || "$USER_NAME" == "root" ]]; then
  echo "Run this with sudo from your normal account (not as root), so the service runs as that user." >&2
  exit 1
fi

if [[ "${1:-}" == "--uninstall" ]]; then
  echo "==> Removing the lidar-agv service, sudoers rule and udev rule"
  systemctl disable --now lidar-agv 2>/dev/null || true
  rm -f /etc/systemd/system/lidar-agv.service /etc/sudoers.d/lidar-agv /etc/udev/rules.d/99-rplidar.rules
  systemctl daemon-reload
  udevadm control --reload-rules
  echo "Done. The program folder ($APP_DIR) and /var/lib/lidar-agv/config.json were kept."
  exit 0
fi

if [[ ! -x "$APP_DIR/LidarPi" ]]; then
  echo "$APP_DIR/LidarPi not found or not executable. Copy the publish folder first (deploy.sh / deploy.ps1)." >&2
  exit 1
fi

echo "==> 1/5 Groups gpio, i2c, dialout for $USER_NAME"
for g in gpio i2c dialout; do
  getent group "$g" >/dev/null || groupadd --system "$g"
done
usermod -aG gpio,i2c,dialout "$USER_NAME"

echo "==> 2/5 I2C bus for the LCD"
if command -v raspi-config >/dev/null; then
  raspi-config nonint do_i2c 0    # 0 = enable
else
  echo "    raspi-config not found: enable I2C yourself (dtparam=i2c_arm=on in /boot/firmware/config.txt)"
fi

echo "==> 3/5 udev rule for /dev/rplidar"
install -m 0644 "$DEPLOY_DIR/99-rplidar.rules" /etc/udev/rules.d/99-rplidar.rules
udevadm control --reload-rules
udevadm trigger --subsystem-match=tty

echo "==> 4/5 sudoers rule (only /sbin/shutdown -h now)"
TMP_SUDOERS="$(mktemp)"
sed "s/^cdj5x /$USER_NAME /" "$DEPLOY_DIR/lidar-agv.sudoers" > "$TMP_SUDOERS"
# visudo checks the syntax first: a broken file in /etc/sudoers.d could disable sudo entirely.
visudo -cf "$TMP_SUDOERS" >/dev/null
install -m 0440 -o root -g root "$TMP_SUDOERS" /etc/sudoers.d/lidar-agv
rm -f "$TMP_SUDOERS"

echo "==> 5/5 systemd service lidar-agv"
sed -e "s#/home/cdj5x/lidar-agv#$APP_DIR#g" -e "s/^User=cdj5x$/User=$USER_NAME/" -e "s/^Group=cdj5x$/Group=$(id -gn "$USER_NAME")/" \
  "$DEPLOY_DIR/lidar-agv.service" > /etc/systemd/system/lidar-agv.service
chmod 0644 /etc/systemd/system/lidar-agv.service
systemctl daemon-reload
systemctl enable lidar-agv >/dev/null
systemctl restart lidar-agv

sleep 3
echo
systemctl --no-pager --lines=8 status lidar-agv || true
echo
echo "Installed. The service now starts at every boot."
echo "  Live log:        journalctl -u lidar-agv -f"
echo "  Stop / start:    sudo systemctl stop lidar-agv   /   sudo systemctl start lidar-agv"
if [[ ! -e /dev/i2c-1 ]]; then
  echo "  NOTE: /dev/i2c-1 appears after a reboot (I2C was just enabled):  sudo reboot"
fi
