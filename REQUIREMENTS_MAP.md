# Requirements map: Lab 5 final project

Every row of the proposal's requirement table, with the file, class or REST endpoint that meets it.
Paths are relative to the `LidarAgv/` folder.

## Proposal fields

**1. Project name:** LiDAR AGV Safety Monitor

**2. Description:**

> A Raspberry Pi 5 spins an RPLIDAR A1 laser scanner and watches the area around a robot
> (AGV). It finds the closest obstacle and its direction, and shows the safety zone on a
> green / yellow / red LED stack: clear, caution (closer than 0.5 m) or stop (closer than
> 0.35 m). It also drives a "motion enable" output that a motor controller would use. A push
> button acts as an emergency stop: one press stops everything, the next press restarts it.
> The 16×2 LCD shows the distance and bearing of the closest object on line 1 (for example
> `Near: 0.42m 035°`) and the state on line 2 (`CLEAR`, `CAUTION - CLOSE`, `STOP-TOO CLOSE`,
> `!! E-STOP !!` or `LIDAR FAULT`). The person at the PC logs in to the Pi's REST API from a
> Windows GUI. It shows a live 2D map of the scan, a list of detected objects sorted by
> distance, and the room the robot is in. From the GUI the person can test the LEDs, read the
> E-stop input, reset the E-stop, send text to the LCD, change and save the safety distances,
> read the Pi's system information and shut the Pi down safely.

## Requirement table

| Prog. | Requirement | How it is met |
|---|---|---|
| Pi | C# program that starts automatically when the Pi starts (no keyboard, login or manual command) | systemd service `LidarPi/deploy/lidar-agv.service` (`Restart=always`, `After=network-online.target`, runs as the normal user with the `gpio`, `i2c`, `dialout` groups), installed and enabled by `LidarPi/deploy/install.sh`. `Microsoft.Extensions.Hosting.Systemd` (`UseSystemd()` in `LidarPi/Program.cs`) reports readiness and stops cleanly on SIGTERM. |
| Pi | Input peripheral (at least one switch or sensor) | E-stop push button on GPIO26: `LidarPi/Hardware/EmergencyStopInput.cs`, debounced and latched by `LidarPi/Safety/EmergencyStopLatch.cs`. The RPLIDAR A1 sensor on USB: `LidarPi/Lidar/RpLidarA1.cs`. Wiring in `WIRING.md`. |
| Pi | Output peripheral (at least one LED or other output) | Green / yellow / red LEDs on GPIO5/6/13 (`LidarPi/Hardware/LedController.cs`, `IndicatorLed`) and the motion-enable output on GPIO21 (`DigitalOutputPin`), driven by `LidarPi/Safety/SafetyMonitor.cs`. |
| Pi | HD44780 display via I2C with a level shifter | `LidarPi/Hardware/LcdDisplayManager.cs`: `Iot.Device.Bindings` `Lcd1602` over a PCF8574 I2C backpack at 0x27 on `/dev/i2c-1`, through a bidirectional level shifter (3.3 V ↔ 5 V). Wiring in `WIRING.md` → LCD. |
| Pi | REST web server that requires a username and password | ASP.NET Core (Kestrel) on port 5000, `LidarPi/Api/ApiEndpoints.cs`. Every `/api` route requires HTTP Basic auth (`LidarPi/Api/BasicAuthHandler.cs`). The password is stored as a salted PBKDF2 hash (`LidarPi/Config/PasswordHasher.cs`) and can be changed with `PUT /api/config/password`. |
| Pi | REST command that changes an output | `POST /api/leds`: test mode sets green / yellow / red by hand (returns to automatic after a timeout), `auto` hands the LEDs back to the safety loop (`LedController`). |
| Pi | REST command that observes an input and returns its state | `GET /api/estop`: debounced and raw button state, pin level (HIGH / LOW), latch state, reason, last trip time and trip count. |
| Pi | REST command that changes the LCD | `POST /api/lcd` `{ line1, line2, seconds }`: custom text for N seconds, then the live display returns. Safety warnings always take priority (`LcdDisplayManager.ComposeLines`). |
| Pi | REST command for a nonvolatile configuration change (survives a power cycle) | `PUT /api/config` (stop and caution distances, hysteresis, sector, angle offset, clustering, LCD address) and `PUT /api/config/password`. `LidarPi/Config/ConfigStore.cs` writes `/var/lib/lidar-agv/config.json` atomically (temp file, then rename) and loads it at boot. |
| Pi | REST command for system information: OS version, available RAM, uptime, current IP | `GET /api/system` (`LidarPi/Services/SystemInfoService.cs`): `/etc/os-release`, `MemAvailable` from `/proc/meminfo`, `/proc/uptime`, IP addresses from `NetworkInterface`, plus LiDAR model, firmware, health and scan rate. |
| Pi | REST command that safely shuts down the Pi | `POST /api/shutdown` `{ "confirm": true }` (`LidarPi/Services/ShutdownService.cs`): answers first, then motion enable LOW, LEDs off, `Shutting down...` on the LCD, LiDAR motor stopped, then `sudo -n /sbin/shutdown -h now`. That one command is allowed by the narrow sudoers rule `LidarPi/deploy/lidar-agv.sudoers`. |
| PC | C# program with a GUI (WinForms) on the PC | `LidarPC/` (WinForms, .NET 8): `MainForm` with a live LiDAR plot (`Controls/LidarPlotControl.cs`), an object list (`Controls/ObjectListControl.cs`), a room map (`Controls/RoomMapControl.cs`), a status banner and one tab per command. All of it can be edited in the Visual Studio Designer. |
| PC | Sends a command to change an output | **LEDs (output)** tab → *Apply to Pi LEDs* (`btnApplyLeds_Click` → `LidarPiClient.SetLedsTestAsync` / `SetLedsAutoAsync` → `POST /api/leds`). |
| PC | Sends a command to get the state of an input | **E-Stop (input)** tab → *Read E-stop input* (`btnReadEStop_Click` → `GET /api/estop`). The status banner also shows the E-stop state live, and *Reset E-Stop* sends `POST /api/estop/reset`. |
| PC | Sends a command to make a nonvolatile configuration change | **Configuration (saved on Pi)** tab → *Save to Pi* (`btnSaveConfig_Click` → `PUT /api/config`) and *Change login* (`PUT /api/config/password`). |
| PC | Sends a command for system information and displays it | **System info / Shutdown** tab → *Get system info* (`btnRefreshSystem_Click` → `GET /api/system`), shown in the tab. |
| PC | Sends a command to safely shut down the Pi | **System info / Shutdown** tab → *Shut down Pi...* with an "Are you sure?" dialog (`btnShutdown_Click` → `POST /api/shutdown`). |
| Both | At least two classes of your own in each program, one derived from another | **Pi:** `LidarDevice` → `RpLidarA1` and `SimulatedLidar` (`LidarPi/Lidar/`); `GpioDevice` → `DigitalOutputPin` → `IndicatorLed`, and `GpioDevice` → `EmergencyStopInput` (`LidarPi/Hardware/`). **PC:** `RestClientBase` → `LidarPiClient` (`LidarPC/Api/`). |
| Both | Cohesive classes; inheritance is a genuine "is-a" | Each class has one job (Pi: driver, scan processor, object clusterer, zone classifier, E-stop latch, safety loop, LED controller, LCD manager, config store, system info, shutdown, API). Why the inheritance is real: an RPLIDAR A1 *is a* LiDAR device and reuses the base's open/health/scan/close sequence; an LED *is a* digital output *is a* GPIO line and reuses pin opening, fault handling and safe release; `LidarPiClient` *is a* REST client and reuses its authentication, JSON and error handling. The reasons are written in the `<remarks>` of `LidarDevice`, `GpioDevice` and `RestClientBase`. |
| Both | Every class, method and non-obvious variable has a comment explaining why | XML `///` comments throughout. `GenerateDocumentationFile` in `Directory.Build.props` turns any missing public doc comment into warning CS1591, and the solution builds with 0 warnings. Inline comments explain protocol bytes, DTR motor logic, hysteresis and fail-safe choices. |
| Both | Consistent naming / formatting; third-party libraries commented at first use | Standard .NET naming (PascalCase types and members, `_camelCase` fields), nullable reference types on (`Directory.Build.props`). Each NuGet package is commented in `LidarPi/LidarPi.csproj` and at its `using` (`System.Device.Gpio`, `Iot.Device.Bindings`, `System.IO.Ports`; `Microsoft.Extensions.Hosting.Systemd` at `UseSystemd()`). LidarPC uses no third-party packages. |
| Both | One zip, one folder for the PC application and one for the Pi application | `make-zip.ps1` (Windows) or `make-zip.sh` (Linux) builds `LidarAgv.zip` with `LidarAgv/LidarPi/` and `LidarAgv/LidarPC/`, plus the solution, the README, `WIRING.md` and this file. Build output is left out. |
| Both | All dependencies included so the projects build and run | NuGet packages are `PackageReference` entries in the `.csproj` files, so `dotnet build LidarAgv.sln` (or opening the solution in Visual Studio) restores them automatically. The Pi build is self-contained (`Pi5-linux-arm64` publish profile): the .NET runtime is included, so nothing has to be installed on the Pi. |
