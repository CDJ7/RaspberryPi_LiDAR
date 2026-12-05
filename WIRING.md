# Wiring — LiDAR AGV Safety Monitor (Raspberry Pi 5)

> **Pi GPIO is 3.3 V only.** Never connect 5 V (or anything from the motor supply) to a GPIO pin.
> A single 5 V signal on a GPIO can destroy the RP1 I/O chip.

All pin numbers in the software are **BCM** (GPIOxx). The physical header pin is given next to
each one. The BCM numbers can be changed in `appsettings.json` → `LidarAgv:Gpio` without
recompiling.

## Pin map

| Function | BCM | Physical pin | Direction | Nearest GND pin |
|---|---|---|---|---|
| Green LED (CLEAR) | GPIO5 | 29 | output | 30 |
| Yellow LED (CAUTION) | GPIO6 | 31 | output | 30 / 34 |
| Red LED (STOP / fault / E-stop flashing) | GPIO13 | 33 | output | 34 |
| E-stop push button (to GND) | GPIO26 | 37 | input, internal pull-up | 39 |
| Motion enable (HIGH = motion allowed) | GPIO21 | 40 | output | 39 |
| LCD I2C SDA (stage 5) | GPIO2 | 3 | I2C bus 1 | 6 |
| LCD I2C SCL (stage 5) | GPIO3 | 5 | I2C bus 1 | 6 |
| 3.3 V supply (level shifter LV side) | – | 1 or 17 | power | – |
| 5 V supply (LCD backpack, level shifter HV side) | – | 2 or 4 | power | – |

GND pins on the header: 6, 9, 14, 20, 25, 30, 34, 39.

Why these pins: none of them is used by I2C bus 1 (GPIO2/3), the UART (GPIO14/15) or SPI0
(GPIO7–11). GPIO21 and GPIO26 have a **pull-down at power-on**, so motion enable reads LOW
while the Pi boots, before the program has started.

```
                 Pi 5 header (pin 1 top-left, seen from above, USB ports at the bottom)
                 3V3  (1) (2)  5V
     LCD SDA  GPIO2   (3) (4)  5V
     LCD SCL  GPIO3   (5) (6)  GND
                       ...
   green LED  GPIO5  (29) (30) GND
  yellow LED  GPIO6  (31) (32)
     red LED  GPIO13 (33) (34) GND
                      (35) (36)
      E-stop  GPIO26 (37) (38)
                 GND (39) (40) GPIO21  motion enable
```

## LEDs

Each LED: **GPIO → 330 Ω → LED anode (long leg) → LED cathode (flat side) → GND.** HIGH = lit.

Resistor value for 3.3 V logic: I = (3.3 V − V<sub>f</sub>) / R. With a red LED
(V<sub>f</sub> ≈ 2.0 V) and 330 Ω that is ≈ 4 mA; green/yellow (V<sub>f</sub> ≈ 2.1–2.2 V)
give ≈ 3.5 mA. That is bright enough for an indicator and well inside the Pi's per-pin limit.
220 Ω (≈ 6 mA) is also fine; do not go below 150 Ω.

GPIO5 and GPIO6 have a weak **pull-up at power-on**, so the green and yellow LEDs may glow very
faintly while the Pi boots. That is normal; it stops as soon as the program opens the pins.

## E-stop button

The fitted button is a **momentary normally-open (NO) push button** between GPIO26 and GND
(`"EStopButton": "PushButton"` in `appsettings.json`). The program turns on the Pi's internal
pull-up.

```
  GPIO26 (pin 37) ──────┐
                        │  push button (closed only while held down)
  GND    (pin 39) ──────┘
```

| Button / wire | Contact | GPIO26 reads | Software sees |
|---|---|---|---|
| Not pressed | open | HIGH (pull-up) | released |
| Pressed | closed | LOW (pulled to GND) | **press** |
| Pin cannot be read (GPIO error) | – | – | **STOP** (treated as held down) |

**Press to stop, press again to restart:**

- A press latches the stop: motion enable LOW, red LED flashing, LCD shows the live distance
  on line 1 and `!! E-STOP !!` on line 2. The LiDAR keeps scanning so the distance stays
  live. Letting go of the button changes nothing.
- The next separate press clears it: motion enable goes HIGH again if the path is clear.
- Optional: `"EStopStopsLidarMotor": true` also switches the LiDAR motor off during the stop
  (it spins up again on restart, about 3 s, and the LCD shows `--.--m` meanwhile).
- A second press within 1 s of the stop is ignored (`EStopMinLatchMs`), so a double-tap
  cannot undo the stop. Holding the button down keeps it stopped.
- *Reset E-Stop* in the GUI (`POST /api/estop/reset`) also restarts; it is refused while the
  button is held down.
- After every boot the program starts **stopped**: press the button once to start. A button
  that is stuck down or unreadable at power-up can never start the machine, because only a
  real press after a release counts.

> **Limitation of a push button:** a broken wire looks exactly like "not pressed", so the
> software cannot tell that the button has stopped working. A real AGV uses a latching
> mushroom E-stop with a **normally-closed** contact, where a broken wire reads as a press.
> The program supports that too: wire the NC contact between GPIO26 and GND and set
> `"EStopButton": "LatchingNc"`. In that mode released = LOW, pressed or wire broken = HIGH,
> and the stop clears only when the button is twisted out **and** *Reset E-Stop* is pressed.

Debounce: 2 consecutive "pressed" samples (20 ms) count as a press; "released" must be stable for
50 ms before the next press can count, so contact bounce is never a second press (`LidarAgv:Safety` in `appsettings.json`).

For long wires in an electrically noisy robot, add an external **10 kΩ pull-up from GPIO26 to
3.3 V** (pin 1) next to the Pi. The internal pull-up (~50 kΩ) is weak, and a stronger one
makes the line less sensitive to interference. It does not change the logic.

## Motion enable output

GPIO21 is HIGH **only** when the zone is not STOP, the E-stop is not latched, the LiDAR data
is fresh and the E-stop input is readable. Anything unknown drives it LOW.

- It is a **3.3 V logic signal that can supply only a few mA**. It must not drive a relay coil
  or a motor directly. Use a logic-level input (motor controller enable pin) or a relay
  **module** with a transistor/optocoupler input that accepts 3.3 V.
- Add an external **10 kΩ pull-down from GPIO21 to GND**. While the Pi boots, while the
  program is not running, or if the pin is released, the line then reads LOW (= stop)
  instead of floating.
- For bench testing, an LED + 330 Ω on GPIO21 shows the state.

> ### ⚠ A software stop is not an emergency stop
> Motion enable is a *software* signal. Software can hang, a GPIO can fail HIGH, and a motor
> controller can ignore its enable input. On a real AGV the E-stop's **second NC contact** must
> be wired in series with the coil of a safety relay / contactor that **cuts motor power
> directly**, with no software in that path. This project only provides the monitoring side.

```
  Motor supply + ──[ E-stop NC contact #2 ]──[ safety relay / contactor coil ]── Motor supply −
                                                       │
                                     relay contact in the motor power line
```

## LiDAR and power

- RPLIDAR A1M8 → its CP2102 USB adapter → any Pi USB port, with a micro-USB **data** cable
  (charge-only cables have no data wires: the LiDAR would spin but never show up as
  `/dev/ttyUSB0`). The udev rule `LidarPi/deploy/99-rplidar.rules` creates `/dev/rplidar`.
- Power the Pi 5 from a **5 V / 5 A** supply (the official 27 W USB-C PSU). On a 3 A
  supply the Pi limits USB current to 600 mA in total, and the LiDAR motor can stall or
  the adapter can reset.

## LCD (stage 5)

HD44780 16×2 with a PCF8574 I2C backpack at 5 V, through a bidirectional level shifter
(e.g. BSS138 module) because the backpack's pull-ups would put 5 V on SDA/SCL:

| Level shifter LV side | Pi | | Level shifter HV side | LCD backpack |
|---|---|---|---|---|
| LV | 3.3 V (pin 1) | | HV | 5 V (pin 2) → also backpack VCC |
| GND | GND (pin 6) | | GND | backpack GND |
| LV1 | SDA GPIO2 (pin 3) | | HV1 | SDA |
| LV2 | SCL GPIO3 (pin 5) | | HV2 | SCL |

Enable I2C once (`sudo raspi-config nonint do_i2c 0`, then reboot). The backpack is usually at
`0x27` (or `0x3F`); the address is set on the GUI's Configuration tab.

### Testing the LCD: `--lcd-test`

```bash
sudo systemctl stop lidar-agv 2>/dev/null; cd ~/lidar-agv && ./LidarPi --lcd-test
```

1. **Bus scan** lists every backpack address that answers (0x20-0x27, 0x38-0x3F). Nothing found = wiring,
   level shifter (HV/LV swapped, no 5 V) or I2C not enabled. Found at another address = run again with
   `--address 0x3F` (for example) and set that address in the GUI.
2. **Display test**: `LCD test 16x2 OK` / `0123456789ABCDEF`, a backlight blink, then every status message
   the service uses. Backlight on but no readable text = turn the contrast potentiometer.

From the laptop: `./deploy.sh --lcd-test`.

## Testing the wiring: `--gpio-check`

Stop the service first if it is installed (`sudo systemctl stop lidar-agv`), then on the Pi:

```bash
cd ~/lidar-agv
./LidarPi --gpio-check                   # LED walk, then watch the E-stop for 15 s
./LidarPi --gpio-check --seconds 30      # watch the E-stop longer
./LidarPi --gpio-check --motion          # also pulse motion enable HIGH for 2 s (E-stop must be released)
```

or from the laptop: `./deploy.sh --gpio-check`.

What should happen:

1. Green, yellow and red light **one at a time** in that order, then all three together. If
   the order is wrong, two wires are swapped.
2. Motion enable stays LOW (or, with `--motion`, measures ≈ 3.3 V between pin 40 and GND for
   2 s).
3. The E-stop line prints `released (pin HIGH)`. Press the button: `pressed (pin LOW)` and
   `-> STOP latched (motion off)`, and the red LED turns on. Wait 2 s and press again: `-> RESTART` and the
   red LED turns off. (With `LatchingNc`: `released (pin LOW)` at rest, `PRESSED / wire open
   (pin HIGH)` when pressed or with the GPIO26 wire pulled off.)

Exit code 0 means every pin opened without error. Whether the LEDs and button behaved as
printed is up to your eyes.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `Unable to load shared library 'libgpiod.so.2'` (and v2 also fails) | `sudo apt install libgpiod2 gpiod` (Bookworm). On Trixie: `sudo apt install libgpiod3 gpiod`. |
| `Permission denied` on `/dev/gpiochip*` | User not in the `gpio` group: `sudo usermod -aG gpio $USER`, then log out and in. Check with `groups`. |
| `Device or resource busy` | Another program holds the line (the lidar-agv service, or a leftover `gpioset`). Stop it: `sudo systemctl stop lidar-agv`. |
| Wrong pins react / nothing reacts | Check the chip: `gpiodetect` must list `pinctrl-rp1`, which is detected automatically. To force it, set `LidarAgv:Gpio:Chip` to its number (`0` on new kernels, `4` on older ones). `gpioinfo` shows which lines are in use. |
| Push button: E-stop never changes | Button not between GPIO26 (pin 37) and GND, or a loose jumper. Measure the button with a meter: closed only while held. |
| Push button: reads pressed when not touched | Button wired to 3.3 V instead of GND, or the NC pair of a 4-leg switch is used. |
| LatchingNc: E-stop always reads PRESSED | Contact is NO instead of NC, a wire is open, or the switch is still latched in (twist to release). Measure the contact with a meter: closed when released. |
| LatchingNc: E-stop always reads released, even when pressed | The contact is not in series between GPIO26 and GND (for example both wires on GND), or the NO contact is used. |
| An LED never lights | LED reversed (long leg to the resistor/GPIO side), or wrong header pin. Count pins from pin 1 (the square pad). |
