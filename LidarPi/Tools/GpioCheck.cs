using System.Diagnostics;
using LidarPi.Config;
using LidarPi.Hardware;
using LidarPi.Safety;
using LidarPi.Services;
using Microsoft.Extensions.Options;

namespace LidarPi.Tools;

/// <summary>
/// The <c>--gpio-check</c> mode: a wiring test for the LEDs, the E-stop input and (only when
/// asked for) the motion-enable output, run before the service is installed.
/// </summary>
/// <remarks>
/// <para><b>WHY it uses the service's own classes</b> (<see cref="IndicatorLed"/>,
/// <see cref="EmergencyStopInput"/>, <see cref="DigitalOutputPin"/>) instead of raw
/// <c>GpioController</c> calls: a passing check then also proves the chip detection, pin
/// modes, pull-up and fault handling that the safety loop relies on, not just the wires.</para>
/// <para><b>Motion enable stays LOW</b> unless <c>--motion</c> is given, because something
/// may already be connected to it. With <c>--motion</c> it pulses HIGH for 2 s while the
/// E-stop is released, so it can be checked with a meter or LED.</para>
/// <para>Stop the lidar-agv service first: two processes cannot request the same GPIO line.</para>
/// </remarks>
public sealed class GpioCheck
{
    private readonly GpioChipLocator _chip;
    private readonly SimulationControl _simulation;
    private readonly GpioOptions _pins;
    private readonly SafetyOptions _safety;
    private readonly ILogger<GpioCheck> _logger;

    /// <summary>Creates the check with the same chip locator and pin map as the service.</summary>
    public GpioCheck(GpioChipLocator chip, SimulationControl simulation, IOptions<AppOptions> options, ILogger<GpioCheck> logger)
    {
        _chip = chip;
        _simulation = simulation;
        _pins = options.Value.Gpio;
        _safety = options.Value.Safety;
        _logger = logger;
    }

    /// <summary>Runs the LED walk, the optional motion pulse and the E-stop watch.</summary>
    /// <param name="watchSeconds">How long to watch the E-stop input for presses.</param>
    /// <param name="testMotion">True = also pulse the motion-enable output.</param>
    /// <returns>Process exit code: 0 = every pin worked, 1 = at least one GPIO fault.</returns>
    public int Run(int watchSeconds, bool testMotion)
    {
        // No controller at all (libgpiod missing, no permission, not a Pi): one clear message
        // instead of the same error repeated for every pin and step.
        if (!_chip.IsSimulated && _chip.TryGetController(out string? chipError) is null)
        {
            Console.Error.WriteLine($"GPIO check FAILED: {chipError}");
            Console.Error.WriteLine("See WIRING.md -> Troubleshooting (gpio group, libgpiod, wrong chip).");
            return 1;
        }

        // Ctrl+C ends the E-stop watch early but still runs the cleanup below (LEDs off, motion LOW).
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += onCancel;

        // Motion enable is created FIRST and driven LOW at once, so the line is in its safe
        // state before anything else happens.
        using var motion = new DigitalOutputPin(_chip, _pins.MotionEnablePin, "motion enable", _logger);
        using var estop = new EmergencyStopInput(_chip, _pins.EStopPin, _pins.EStopButton, _simulation, _logger);
        using var green = new IndicatorLed(_chip, _pins.GreenLedPin, "green", _logger);
        using var yellow = new IndicatorLed(_chip, _pins.YellowLedPin, "yellow", _logger);
        using var red = new IndicatorLed(_chip, _pins.RedLedPin, "red", _logger);
        IndicatorLed[] leds = [green, yellow, red];
        var faults = new List<string>();

        try
        {
            motion.Set(false);
            Console.WriteLine($"GPIO check ({(_chip.IsSimulated ? "SIMULATION - nothing is driven" : _chip.Description)}). Stop the lidar-agv service first if it is running.");
            Console.WriteLine($"Pins (BCM): green {_pins.GreenLedPin}, yellow {_pins.YellowLedPin}, red {_pins.RedLedPin}, E-stop {_pins.EStopPin} ({_pins.EStopButton}), motion enable {_pins.MotionEnablePin}");
            Console.WriteLine();

            // 1) LED walk: each LED alone, then all together, so a swapped or dead LED is obvious.
            Console.WriteLine("1) LEDs - watch them:");
            foreach (IndicatorLed led in leds)
            {
                if (cts.IsCancellationRequested) break;
                ShowOnly(leds, led);
                Console.WriteLine($"   {led.Color,-6} (GPIO{led.Pin}) ON  {Result(led)}");
                cts.Token.WaitHandle.WaitOne(1500);
            }
            if (!cts.IsCancellationRequested)
            {
                foreach (IndicatorLed led in leds) led.Set(true, logChange: false);
                Console.WriteLine("   all three ON");
                cts.Token.WaitHandle.WaitOne(1500);
            }
            ShowOnly(leds, null);
            Console.WriteLine();

            // 2) Motion enable: LOW unless explicitly asked, and never while the E-stop reads pressed.
            Console.WriteLine("2) Motion enable:");
            if (!testMotion)
            {
                Console.WriteLine($"   held LOW {Result(motion)} (add --motion to pulse it HIGH for 2 s)");
            }
            else if (estop.ReadPressed())
            {
                Console.WriteLine("   NOT pulsed: the E-stop reads PRESSED (or its pin is unreadable). Release it and run again.");
            }
            else
            {
                motion.Set(true);
                Console.WriteLine($"   HIGH for 2 s - measure ~3.3 V between physical pin 40 and GND  {Result(motion)}");
                cts.Token.WaitHandle.WaitOne(2000);
                motion.Set(false);
                Console.WriteLine("   LOW again");
            }
            Console.WriteLine();

            // 3) E-stop: print every change of the RAW input (no debounce) so bounce is visible too,
            // and feed the same latch the service uses so the stop/restart decision is visible.
            bool push = estop.ButtonType == EStopButtonType.PushButton;
            string pressedText = push ? "pressed  (pin LOW)" : "PRESSED / wire open (pin HIGH)";
            string releasedText = push ? "released (pin HIGH)" : "released (pin LOW)";
            var latch = new EmergencyStopLatch(_safety.EStopTripSamples, _safety.EStopReleaseStableMs, latchedAtStartup: false,
                toggleWithButton: push, minLatchMs: _safety.EStopMinLatchMs);
            Console.WriteLine(push
                ? $"3) E-stop push button - press it (STOP), wait 2 s, press again (restart) within {watchSeconds} s (Ctrl+C to end early)."
                : $"3) E-stop input - press, release, and pull a wire within {watchSeconds} s (Ctrl+C to end early).");
            Console.WriteLine(push ? "   The red LED is ON while the stop is latched." : "   The red LED mirrors the input while watching.");
            bool? last = null;
            int changes = 0;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed.TotalSeconds < watchSeconds && !cts.IsCancellationRequested)
            {
                bool pressed = estop.ReadPressed();
                EStopEvent ev = latch.Sample(pressed, DateTime.UtcNow);
                red.Set(push ? latch.Latched : pressed, logChange: false);
                if (pressed != last)
                {
                    if (last is not null) changes++;
                    string text = estop.FaultMessage is not null
                        ? $"UNREADABLE -> treated as PRESSED ({estop.FaultMessage})"
                        : pressed ? pressedText : releasedText;
                    Console.WriteLine($"   {watch.Elapsed.TotalSeconds,5:0.00} s  {text}");
                    last = pressed;
                }
                string? evText = ev switch
                {
                    EStopEvent.Tripped => _safety.EStopStopsLidarMotor ? "  -> STOP latched (motion off, LiDAR motor off)" : "  -> STOP latched (motion off)",
                    EStopEvent.ResetByButton => "  -> RESTART (stop cleared by the second press)",
                    EStopEvent.ResetIgnoredTooSoon => $"  -> press ignored: within {_safety.EStopMinLatchMs} ms of the stop",
                    _ => null,
                };
                if (evText is not null) Console.WriteLine($"   {watch.Elapsed.TotalSeconds,5:0.00} s {evText}");
                cts.Token.WaitHandle.WaitOne(10);   // same 10 ms rate as the safety loop
            }
            red.Set(false, logChange: false);
            Console.WriteLine($"   {changes} change(s) seen{(changes == 0 ? "  <-- the input never changed: check the wiring" : "")}");
            Console.WriteLine();
        }
        finally
        {
            // Safe state whatever happened above: motion LOW first, then the LEDs off.
            motion.Set(false);
            ShowOnly(leds, null);
            Console.CancelKeyPress -= onCancel;
        }

        foreach (GpioDevice d in new GpioDevice[] { green, yellow, red, estop, motion })
            if (d.FaultMessage is not null) faults.Add($"{d.Name} (GPIO{d.Pin}): {d.FaultMessage}");

        if (faults.Count == 0)
        {
            Console.WriteLine("GPIO check finished: every pin opened without error. Confirm the LEDs and E-stop behaved as printed.");
            return 0;
        }
        Console.Error.WriteLine("GPIO check FAILED:");
        foreach (string f in faults) Console.Error.WriteLine($"   {f}");
        Console.Error.WriteLine("See WIRING.md -> Troubleshooting (gpio group, libgpiod, wrong chip).");
        return 1;
    }

    /// <summary>Turns <paramref name="on"/> on and every other LED off (null = all off).</summary>
    private static void ShowOnly(IndicatorLed[] leds, IndicatorLed? on)
    {
        foreach (IndicatorLed led in leds) led.Set(led == on, logChange: false);
    }

    /// <summary>"ok" or the pin's fault, printed after each step.</summary>
    private static string Result(GpioDevice device) => device.FaultMessage is null ? "ok" : $"FAULT: {device.FaultMessage}";
}
