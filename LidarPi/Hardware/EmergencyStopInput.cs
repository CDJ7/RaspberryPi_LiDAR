// System.Device.Gpio (NuGet "System.Device.Gpio"): GpioController, PinMode and PinValue for the
// Pi's GPIO lines through the libgpiod driver (see GpioChipLocator).
using System.Device.Gpio;
using LidarPi.Config;
using LidarPi.Services;

namespace LidarPi.Hardware;

/// <summary>
/// The E-stop button input: a button between the GPIO and GND, with the Pi's internal
/// pull-up enabled. Two button types are supported (<see cref="EStopButtonType"/>).
/// </summary>
/// <remarks>
/// <para><b>Push button</b> (normally open, the fitted button): released = contact open =
/// pull-up wins = HIGH; pressed = contact closed = LOW. Limitation: a broken wire looks
/// exactly like "not pressed", so this button cannot detect its own wiring fault. That is
/// why a real AGV uses a latching NC E-stop that also cuts motor power (see WIRING.md).</para>
/// <para><b>Latching NC E-stop</b>: released = contact closed = LOW; pressed OR a broken
/// wire = HIGH = STOP, so a wiring fault stops the machine.</para>
/// <para>In both modes a failed GPIO read is reported as "pressed", so an unreadable pin
/// always stops motion. Debouncing and latching are done by
/// <see cref="Safety.EmergencyStopLatch"/>; this class only reports the raw state.</para>
/// </remarks>
public sealed class EmergencyStopInput : GpioDevice
{
    private readonly SimulationControl _simulation;

    /// <summary>Creates the input; opened with the internal pull-up on first read.</summary>
    /// <param name="chip">Shared GPIO controller provider.</param>
    /// <param name="pin">BCM pin number.</param>
    /// <param name="buttonType">Which button is wired, so the right level counts as "pressed".</param>
    /// <param name="simulation">Source of the simulated button state.</param>
    /// <param name="logger">Logger for faults.</param>
    public EmergencyStopInput(GpioChipLocator chip, int pin, EStopButtonType buttonType, SimulationControl simulation, ILogger logger)
        : base(chip, pin, "E-stop input", logger)
    {
        _simulation = simulation;
        ButtonType = buttonType;
    }

    /// <summary>The configured button type.</summary>
    public EStopButtonType ButtonType { get; }

    /// <summary>
    /// True if a HIGH level means "pressed" (latching NC), false if LOW means "pressed"
    /// (push button). Used to print the real pin level in the API and the GPIO check.
    /// </summary>
    public bool PressedIsHigh => ButtonType == EStopButtonType.LatchingNc;

    /// <inheritdoc/>
    protected override PinMode Mode => PinMode.InputPullUp;

    /// <summary>
    /// Reads the button. True = pressed (or, for the NC E-stop, wire broken) or GPIO
    /// unreadable: all mean STOP. In simulation the value comes from
    /// <see cref="SimulationControl.EStopPressed"/>.
    /// </summary>
    public bool ReadPressed()
    {
        if (IsSimulated) return _simulation.EStopPressed;
        bool? high = TryRead();
        if (high is null) return true;   // unknown = pressed (fail-safe)
        return high.Value == PressedIsHigh;
    }
}
