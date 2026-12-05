# LiDAR AGV Safety Monitor (Lab 5)

RPLIDAR A1M8 proximity and safety monitor: a C# program on a Raspberry Pi 5 (LiDAR, LEDs,
E-stop, LCD, REST API) and a C# WinForms GUI on a Windows PC.

> The full step-by-step bring-up guide (I2C, systemd service, troubleshooting) is
> written in stage 6. The pin map, E-stop wiring and the `--gpio-check` wiring test are in
> [WIRING.md](WIRING.md). This page covers working on the project from a **Linux laptop**.

## Folders

| Folder | Contents |
|---|---|
| `LidarPi/` | The Pi program (C#, ASP.NET Core). Also runs on Linux/Windows with `--simulate`. |
| `LidarPC/` | The PC GUI (C#, WinForms; runs on Windows). |
| `tools/linux-viewer/` | Python viewer for the Linux laptop (dev tool, not part of the submission). |
| `WIRING.md` | Pin map and wiring for the LEDs, E-stop, motion enable, LCD and LiDAR. |
| `CLAUDE.md` | Instructions for Claude Code. |

## Working from a Linux laptop

C# does not need Visual Studio: the free .NET 8 SDK provides the `dotnet` command that builds,
runs and publishes everything. Only the WinForms GUI needs Windows to *run*.

### 1. Install the tools (once)

Debian / Ubuntu / Linux Mint / Pop!_OS:

```bash
sudo apt update && sudo apt install -y dotnet-sdk-8.0 python3-tk rsync git
```

Fedora:

```bash
sudo dnf install -y dotnet-sdk-8.0 python3-tkinter rsync git
```

If your distribution has no `dotnet-sdk-8.0` package, use Microsoft's installer:

```bash
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 8.0 && echo 'export PATH="$HOME/.dotnet:$PATH"' >> ~/.bashrc
```

Check: `dotnet --version` prints `8.0.x`. VS Code with the **C# Dev Kit** extension is optional.

### 2. Build and try everything without hardware

```bash
dotnet build LidarAgv.sln
```

```bash
dotnet run --project LidarPi -- --simulate
```

In a second terminal:

```bash
python3 tools/linux-viewer/lidar_viewer.py --host localhost
```

Log in with `admin` / `changeme`, press **Reset E-Stop** (the E-stop is latched at every start
on purpose), and watch the simulated person walk toward the robot.

The right-hand **room map** (both GUIs) shows the room the LiDAR is in. The Pi treats
anything that returns the same distance for 8 s as wall, so keep the LiDAR still for the
first few seconds. Anything in front of the walls is an object, and the closest one is
highlighted with its distance and its gap to the wall behind it. The map is display-only:
the safety loop never uses it. Press **Clear room map** after moving the robot
(`POST /api/room/reset`; the map itself is `GET /api/room`). Tuning lives in
`appsettings.json` → `LidarAgv:RoomMap`.

### 3. Deploy to the Pi

Once, so ssh stops asking for the password:

```bash
ssh-copy-id cdj5x@192.168.1.100
```

Then, every time you change the Pi program:

```bash
./deploy.sh --check
```

`deploy.sh` publishes `LidarPi` for `linux-arm64`, copies only the changed files to
`~/lidar-agv` on the Pi (deleting old ones, so a stale version can never run) and runs the
LiDAR check. Use `--run` to start the program in the foreground instead, then watch it with:

```bash
python3 tools/linux-viewer/lidar_viewer.py
```

### 4. Wire and test the LEDs and E-stop

Wire everything as in [`WIRING.md`](WIRING.md) (Pi powered off), make sure the GPIO library is
installed on the Pi (`sudo apt install -y libgpiod2`), then from the laptop:

```bash
./deploy.sh --gpio-check
```

Each LED lights in turn, then every press of the E-stop button is printed with the stop /
restart it causes (add `--motion` on the Pi to pulse the motion-enable pin).

### 5. Test the LCD

Enable I2C on the Pi once (`sudo raspi-config` → Interface Options → I2C → reboot), wire the LCD as in
`WIRING.md` section 5, then:

```bash
./deploy.sh --lcd-test
```

It finds the backpack's I2C address and shows test patterns and every status message on the LCD.

### 6. The Windows GUI

`LidarPC` builds on Linux (`dotnet build` checks it compiles) but its window only opens on
Windows. For the demo and the final, run it on a Windows PC (`dotnet run --project LidarPC`,
or Visual Studio) and connect to `192.168.1.100`.
