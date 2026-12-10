# LiDAR AGV Safety Monitor (Lab 5)

An RPLIDAR A1M8 proximity and safety monitor for an AGV, made of two C# programs:

- **LidarPi** runs headless on a Raspberry Pi 5 and starts at boot. It reads the LiDAR, finds
  the closest obstacle, drives green / yellow / red LEDs and a motion-enable output, watches
  an E-stop push button, shows the distance and state on a 16×2 I2C LCD, and offers a
  password-protected REST API.
- **LidarPC** is a Windows (WinForms) GUI. It shows a live scan plot, the detected objects
  and the room map, and has a button for every REST command.

| Document | Contents |
|---|---|
| [WIRING.md](WIRING.md) | Pin map, LED, E-stop, LCD and level-shifter wiring, `--gpio-check` wiring test |
| [REQUIREMENTS_MAP.md](REQUIREMENTS_MAP.md) | Every course requirement → the file, class or endpoint that meets it |

## Folders

| Folder / file | Contents |
|---|---|
| `LidarAgv.sln` | Visual Studio solution with both projects |
| `LidarPi/` | The Pi program (C#, ASP.NET Core). Also runs on Windows/Linux with `--simulate`. |
| `LidarPi/deploy/` | `lidar-agv.service` (systemd), `lidar-agv.sudoers`, `99-rplidar.rules` (udev), `install.sh` |
| `LidarPC/` | The PC GUI (C#, WinForms; runs on Windows) |
| `deploy.ps1` / `deploy.sh` | Build the Pi program and copy it to the Pi (Windows / Linux) |
| `make-zip.ps1` / `make-zip.sh` | Build the submission zip (Windows / Linux) |

## How it behaves

| Zone (closest object) | LEDs | LCD line 2 | Motion enable (GPIO21) |
|---|---|---|---|
| more than 0.50 m | green | `CLEAR` | HIGH |
| 0.35 – 0.50 m | yellow | `CAUTION - CLOSE` | HIGH |
| under 0.35 m | red | `STOP-TOO CLOSE` | LOW |
| E-stop pressed | red flashing | `!! E-STOP !!` | LOW |
| LiDAR missing / no scan for 0.6 s | red | `LIDAR FAULT` | LOW |

LCD line 1 always shows the closest object, for example `Near: 0.42m 035°`. The A1 cannot
measure closer than 0.15 m, so an object that close shows as `<0.15m`. The distances can be
changed from the GUI and are saved on the Pi. 0.80 m is the shipped caution distance; this Pi
uses 0.50 m for a small room. A 0.05 m hysteresis stops the LEDs flickering at a boundary.

**E-stop:** one press of the button stops (motion LOW, red flashing), the next press at least
1 s later restarts. *Reset E-Stop* in the GUI also restarts. After every boot the program
starts **stopped**, so a power cut can never start the machine by itself: press the button
once to start.

**Fail-safe:** anything unknown means STOP: no scan yet, a scan older than 0.6 s, a blocked
sensor, an unreadable E-stop pin, an exception in the safety loop. This software stop is
**not** a substitute for a hardwired E-stop that cuts motor power (see WIRING.md).

---

## Part 1 – Try everything on the PC first (no hardware)

### Windows with Visual Studio

1. Install **Visual Studio 2022** with the *.NET desktop development* and *ASP.NET and web
   development* workloads (they include the .NET 8 SDK).
2. Open `LidarAgv.sln`. NuGet packages restore automatically.
3. Run both programs with one F5: right-click the solution → **Configure Startup Projects…**
   → **Multiple startup projects** → set **LidarPi** and **LidarPC** to *Start* → OK. In the
   toolbar's profile dropdown for LidarPi choose **Simulate (local)**.
4. Press **F5**. The Pi program starts with a simulated LiDAR (GPIO and LCD actions are only
   logged), and the GUI opens.
5. In the GUI connect to `localhost`, user `admin`, password `changeme`. Press **Reset E-Stop**
   (it always starts stopped) and watch the simulated person walk toward the robot. The
   **E-Stop (input)** tab has simulator-only switches to press the E-stop or unplug the LiDAR.

Without Visual Studio: `dotnet run --project LidarPi -- --simulate` in one terminal and
`dotnet run --project LidarPC` in another.

### Make a stand-alone LidarPC.exe (Windows)

To run the GUI without Visual Studio (for example on the lab PC for the demo), publish it as one
`.exe` that already contains .NET:

- **Visual Studio:** right-click **LidarPC** → **Publish…** → profile **Windows-x64** → **Publish**.
- **Command line:** `dotnet publish LidarPC -p:PublishProfile=Windows-x64`

The result is `LidarPC\bin\publish\win-x64\LidarPC.exe` (about 70 MB). Copy it anywhere (desktop,
USB stick) and double-click it; nothing has to be installed on that PC. Windows SmartScreen may
warn about an unknown publisher the first time: **More info → Run anyway**.

### Linux laptop

C# does not need Visual Studio: the .NET 8 SDK's `dotnet` command builds, runs and publishes
everything. Only the WinForms GUI needs Windows to *run*; on Linux the Python viewer in
`tools/linux-viewer/` (a development aid, not part of the submission) shows the same data.

```bash
sudo apt update && sudo apt install -y dotnet-sdk-8.0 python3-tk rsync git   # Debian/Ubuntu
dotnet build LidarAgv.sln                                  # must finish with 0 warnings
dotnet run --project LidarPi -- --simulate                 # terminal 1
python3 tools/linux-viewer/lidar_viewer.py --host localhost  # terminal 2, password changeme
```

If your distribution has no `dotnet-sdk-8.0` package:
`curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0` and add
`~/.dotnet` to `PATH`.

---

## Part 2 – Bring up the Raspberry Pi

The Pi used here: Raspberry Pi 5 `tikka`, user `cdj5x`, IP `192.168.1.100`, Raspberry Pi OS
64-bit. Replace these with your own. Power the Pi from a **5 V / 5 A** supply, or USB current
is limited and the LiDAR motor stalls. Wire everything as in [WIRING.md](WIRING.md) first.

Windows: connect with **PuTTY** (SSH) and copy files with **WinSCP**, or use `deploy.ps1`.
Linux: `ssh` and `deploy.sh`.

### Step 1 – Copy the program to the Pi

**Option A, script (recommended).** On Windows in PowerShell, or on Linux in a terminal, from
the `LidarAgv` folder:

```powershell
.\deploy.ps1
```

```bash
./deploy.sh
```

Both publish LidarPi for `linux-arm64` and copy it to `~/lidar-agv` on the Pi. Set up an SSH
key once so they do not ask for the password every time (see the notes at the top of each
script).

**Option B, Visual Studio + WinSCP.**
1. Right-click **LidarPi** → **Publish…** → profile **Pi5-linux-arm64** → **Publish**.
   (Command line: `dotnet publish LidarPi -p:PublishProfile=Pi5-linux-arm64`.)
2. With WinSCP, copy the **contents** of `LidarPi\bin\publish\linux-arm64\` to
   `/home/cdj5x/lidar-agv/` on the Pi (delete the old contents first).
3. In PuTTY: `chmod +x ~/lidar-agv/LidarPi`

The publish is **self-contained**: the .NET runtime is included, nothing needs to be
installed on the Pi.

### Step 2 – Install the service, groups, I2C, udev and sudoers rules (once)

In PuTTY on the Pi:

```bash
cd ~/lidar-agv && sudo bash deploy/install.sh
```

(From the laptop the same thing is `.\deploy.ps1 -Install` or `./deploy.sh --install`.)

The script:

1. adds your user to the `gpio`, `i2c` and `dialout` groups,
2. enables the I2C bus for the LCD (`raspi-config`),
3. installs the udev rule so the LiDAR always appears as `/dev/rplidar`,
4. installs the sudoers rule that allows **only** `/sbin/shutdown -h now` without a password
   (needed by the REST shutdown command; syntax-checked with `visudo` first),
5. installs, enables and starts the systemd service `lidar-agv`.

Then **reboot once** so the I2C bus and the group membership take effect:

```bash
sudo reboot
```

<details>
<summary>The same steps by hand</summary>

```bash
sudo usermod -aG gpio,i2c,dialout $USER
sudo raspi-config nonint do_i2c 0          # or: sudo raspi-config → Interface Options → I2C
sudo cp ~/lidar-agv/deploy/99-rplidar.rules /etc/udev/rules.d/
sudo udevadm control --reload-rules && sudo udevadm trigger
sudo visudo -cf ~/lidar-agv/deploy/lidar-agv.sudoers
sudo install -m 0440 ~/lidar-agv/deploy/lidar-agv.sudoers /etc/sudoers.d/lidar-agv
sudo cp ~/lidar-agv/deploy/lidar-agv.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now lidar-agv
sudo reboot
```

The service and sudoers files contain the user `cdj5x` and the folder `/home/cdj5x/lidar-agv`;
edit them first if yours differ (`install.sh` does that automatically).
</details>

### Step 3 – Check the hardware

After the reboot, in PuTTY:

```bash
ls -l /dev/rplidar           # -> ttyUSB0      (LiDAR plugged in)
ls /dev/i2c-1                # exists          (I2C enabled)
groups                       # includes gpio i2c dialout
```

The tests below need the LiDAR and the GPIO pins to themselves, so stop the service first:

```bash
sudo systemctl stop lidar-agv
cd ~/lidar-agv
./LidarPi --check            # LiDAR: model, firmware, health, scan rate, front/left/back/right distances
./LidarPi --gpio-check       # LEDs one by one, then press the E-stop button twice (stop, restart)
./LidarPi --lcd-test         # LCD: I2C address scan, test pattern, every status message
sudo systemctl start lidar-agv
```

`--check` orientation test: put an object about 0.5 m to the **left** of the LiDAR; it must
appear in the *left* column. If it shows under *right*, the scan direction is mirrored:
flip `"Clockwise"` in `appsettings.json`. If it shows under *front* or *back*, the LiDAR is
mounted rotated: set the angle offset (±90°) on the GUI's Configuration tab. From the laptop: `./deploy.sh --check` / `--gpio-check` / `--lcd-test` (or `.\deploy.ps1
-Check` / `-GpioCheck` / `-LcdTest`), then `--restart` / `-Restart`.

### Step 4 – Confirm it starts at boot

```bash
sudo reboot
```

After about 30 s, without logging in, the red LED flashes and the LCD shows
`!! E-STOP !!` (it always starts stopped). Press the E-stop button once: the LCD shows the
distance and the LEDs follow the zone. Check the service in PuTTY:

```bash
systemctl status lidar-agv           # "active (running)"
journalctl -u lidar-agv -b           # log since boot
journalctl -u lidar-agv -f           # live log (Ctrl+C to stop watching)
```

### Step 5 – Connect the GUI

Start **LidarPC** on the PC, enter `192.168.1.100` (or `tikka.local`), user `admin`,
password `changeme`, and press **Connect**. **Change the password** on the Configuration tab
(it is stored on the Pi as a salted hash, in `/var/lib/lidar-agv/config.json`).

Quick check from any computer: `curl -u admin:changeme http://192.168.1.100:5000/api/status`

### Updating the program later

```bash
./deploy.sh --restart          # Linux
```

```powershell
.\deploy.ps1 -Restart          # Windows
```

With WinSCP instead: publish, copy the folder, then `sudo systemctl restart lidar-agv`.

### Optional – Debug the running service from Visual Studio

1. Once, on the Pi: `curl -sSL https://aka.ms/getvsdbgsh | bash /dev/stdin -v latest -l ~/vsdbg`
2. Publish and copy as usual (the `.pdb` symbols are included in the publish folder).
3. In Visual Studio: **Debug → Attach to Process…** → *Connection type* **SSH** → *Connection
   target* `cdj5x@192.168.1.100` → select the **LidarPi** process → *Attach to*:
   **Managed (.NET Core for Unix)** → **Attach**.
4. Breakpoints in LidarPi now hit on the Pi. The service runs as `cdj5x`, so no root is needed.

---

## REST API

All routes need HTTP Basic authentication. Default login `admin` / `changeme`.

| Method | Route | What it does |
|---|---|---|
| GET | `/api/status` | Zone, closest distance, E-stop, faults, LED and LCD state |
| GET | `/api/scan` | Status + scan points + detected objects (polled by the GUI at ~10 Hz) |
| GET / POST | `/api/leds` | Read LEDs / set test mode `{ "mode": "test", "green": true, "timeoutSeconds": 30 }` or `{ "mode": "auto" }` |
| GET | `/api/estop` | E-stop input: pressed, raw level, latched, last trip |
| POST | `/api/estop/reset` | Restart after an E-stop (refused while the button is held) |
| GET / POST | `/api/lcd` | Read the LCD / show `{ "line1": "...", "line2": "...", "seconds": 10 }` |
| GET / PUT | `/api/config` | Read / save distances, hysteresis, sector, angle offset, clustering, LCD address |
| PUT | `/api/config/password` | Change the login |
| GET | `/api/system` | OS version, RAM, uptime, IP addresses, LiDAR info, LCD and GPIO state |
| POST | `/api/shutdown` | `{ "confirm": true }`: safe shutdown of the Pi |
| GET / POST | `/api/room`, `/api/room/reset` | Learned room map (display only) / re-learn it |
| POST | `/api/sim` | Simulation only: press the E-stop / unplug the LiDAR |

## Settings

- **Changed from the GUI, saved on the Pi** (`/var/lib/lidar-agv/config.json`, survives power
  cycles): distances, hysteresis, sector, angle offset, clustering, LCD I2C address, login.
  Delete the file to reset everything to the defaults (login `admin` / `changeme`).
- **Wiring and timing** (`~/lidar-agv/appsettings.json` on the Pi, restart the service after a
  change): GPIO pins, E-stop button type, LiDAR port and filters, safety timeouts, HTTP port.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| LiDAR not spinning | Use a micro-USB **data** cable and the 5 V / 5 A supply. The A1's motor is switched by the adapter's DTR line, so it only spins while the program runs (and is not E-stopped if `EStopStopsLidarMotor` is on). Check `journalctl -u lidar-agv`. |
| `/dev/rplidar` missing | udev rule not installed, or another USB-serial chip: `ls /dev/ttyUSB*`, `udevadm info -a -n /dev/ttyUSB0 \| grep -E "idVendor\|idProduct"` must show `10c4` / `ea60`. |
| `Permission denied` on the serial port, GPIO or I2C | User not in `dialout` / `gpio` / `i2c`: run `install.sh` (or `usermod`), then log out and in (or reboot). |
| `Device or resource busy` (GPIO) or the serial port is in use | The service is already running: `sudo systemctl stop lidar-agv` before a manual run or test. |
| LCD: "not found", `/dev/i2c-1` missing | I2C not enabled: `sudo raspi-config nonint do_i2c 0`, reboot. |
| LCD at a different address | `./LidarPi --lcd-test` scans the bus and reports it (usually `0x27` or `0x3F`); set it on the GUI's Configuration tab. |
| LCD backlight on but no text, or a row of blocks | Contrast: turn the blue potentiometer on the backpack slowly. |
| LCD shows nothing at all | Check 5 V and GND to the backpack, the backlight jumper, and the level shifter (LV = 3.3 V, HV = 5 V, common GND). |
| GUI cannot connect | Wrong IP (`hostname -I` on the Pi), service not running (`systemctl status lidar-agv`), wrong password, or PC on another network. Test with `curl -u admin:changeme http://<ip>:5000/api/status`. Raspberry Pi OS has no firewall by default; if you added one, open TCP 5000. |
| Laptop cannot reach the Pi on a direct Ethernet cable | Both need an address in the same range: give the laptop's wired connection a static `192.168.1.x` address (e.g. `192.168.1.10/24`). |
| Shutdown from the GUI fails | The sudoers rule is missing: `sudo -n -l /sbin/shutdown -h now` must print the command. Re-run `install.sh`. |
| Service keeps restarting | `journalctl -u lidar-agv -b` shows the exception. A wrong path in the unit file shows up as `status=203/EXEC`. |
| GPIO errors about `libgpiod.so` | `sudo apt install libgpiod2` (Bookworm) or `libgpiod3` (Trixie). More GPIO tips in WIRING.md. |
| Pi clock is wrong (log times) | No internet on a direct cable, so no time sync. Harmless: the safety timing does not use the clock date. |

## Submission

```powershell
.\make-zip.ps1        # Windows
```

```bash
./make-zip.sh         # Linux
```

Both check that the solution builds without warnings and create `LidarAgv.zip` containing
`LidarAgv/LidarPi/`, `LidarAgv/LidarPC/`, the solution, this README, `WIRING.md` and
`REQUIREMENTS_MAP.md`, without build output (`bin/`, `obj/`). The development-only parts
(`tools/linux-viewer`, `CLAUDE.md`, `docs/`) are not included.
