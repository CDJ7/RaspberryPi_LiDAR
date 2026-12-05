namespace LidarPi.Safety;

/// <summary>What one E-stop sample changed, so the safety loop can log it exactly once.</summary>
public enum EStopEvent
{
    /// <summary>Nothing changed.</summary>
    None,

    /// <summary>A new press latched the E-stop.</summary>
    Tripped,

    /// <summary>A press on the latched push button cleared the latch (push-button mode only).</summary>
    ResetByButton,

    /// <summary>A press came too soon after the trip and was ignored (push-button mode only).</summary>
    ResetIgnoredTooSoon,
}

/// <summary>
/// Debounces the raw E-stop input and latches a trip until it is reset.
/// </summary>
/// <remarks>
/// <para><b>Asymmetric debounce:</b> a press needs only <c>tripSamples</c> consecutive
/// "pressed" samples (20 ms by default) so the reaction is fast, while "released" must be
/// stable for <c>releaseStableMs</c> before the button counts as released again, so contact
/// bounce can never look like a second press.</para>
/// <para><b>Push-button mode</b> (<c>toggleWithButton</c>): the first press latches the stop,
/// the next separate press clears it. Only presses count, never releases, so holding the
/// button down keeps the machine stopped. A press within <c>minLatchMs</c> of the trip is
/// ignored, so a double-tap cannot undo the stop. At start-up the button must first be seen
/// released: a button that is stuck, shorted or unreadable at power-up can never produce
/// the "press" that would restart the machine.</para>
/// <para><b>Latching NC mode:</b> releasing the button never restarts anything by itself.
/// The latch clears only when the button is released AND <see cref="TryReset"/> is called.</para>
/// <para>In both modes <see cref="TryReset"/> (POST /api/estop/reset from the GUI) also clears
/// the latch, but is refused while the button reads pressed.</para>
/// <para>Thread safety: <see cref="Sample"/> runs on the safety thread and
/// <see cref="TryReset"/> on an API thread, so both take the same lock.</para>
/// </remarks>
public sealed class EmergencyStopLatch
{
    private readonly object _lock = new();
    private readonly int _tripSamples;
    private readonly TimeSpan _releaseStable;
    private readonly bool _toggleWithButton;
    private readonly TimeSpan _minLatch;
    private int _pressedCount;                 // consecutive raw "pressed" samples
    private DateTime? _releasedSinceUtc;       // when the raw input last changed to "released"
    private DateTime _latchedSinceUtc = DateTime.MinValue;   // start-up latch: no wait before the first press

    /// <summary>Creates the latch.</summary>
    /// <param name="tripSamples">Consecutive pressed samples needed to count a press.</param>
    /// <param name="releaseStableMs">Released time needed before the button counts as released.</param>
    /// <param name="latchedAtStartup">True = start latched (restart prevention after a power cycle).</param>
    /// <param name="toggleWithButton">True = push button: a second press clears the latch.</param>
    /// <param name="minLatchMs">Push-button mode: presses sooner than this after a trip are ignored.</param>
    public EmergencyStopLatch(int tripSamples, int releaseStableMs, bool latchedAtStartup, bool toggleWithButton = false, int minLatchMs = 0)
    {
        _tripSamples = Math.Max(1, tripSamples);
        _releaseStable = TimeSpan.FromMilliseconds(Math.Max(0, releaseStableMs));
        _toggleWithButton = toggleWithButton;
        _minLatch = TimeSpan.FromMilliseconds(Math.Max(0, minLatchMs));
        Latched = latchedAtStartup;
        // Push button: treat it as held until it is seen released, so only a real press edge counts.
        Pressed = toggleWithButton;
        LatchReason = !latchedAtStartup ? null
            : toggleWithButton ? "Power-up: press the button (or Reset E-Stop) to start"
            : "Power-up: press Reset E-Stop to enable motion";
    }

    /// <summary>True while the E-stop is latched (motion must be disabled).</summary>
    public bool Latched { get; private set; }

    /// <summary>Debounced button state: true = pressed (or NC wire broken).</summary>
    public bool Pressed { get; private set; }

    /// <summary>Raw (not debounced) state of the last sample.</summary>
    public bool RawPressed { get; private set; }

    /// <summary>Why the latch is set (shown in the GUI), or null.</summary>
    public string? LatchReason { get; private set; }

    /// <summary>Time of the most recent trip by the button.</summary>
    public DateTime? LastTripUtc { get; private set; }

    /// <summary>Number of trips since the service started.</summary>
    public int TripCount { get; private set; }

    /// <summary>Feeds one raw sample (called every safety-loop tick).</summary>
    /// <returns>What this sample changed (so the caller logs each event once).</returns>
    public EStopEvent Sample(bool rawPressed, DateTime nowUtc)
    {
        lock (_lock)
        {
            RawPressed = rawPressed;
            if (rawPressed)
            {
                _releasedSinceUtc = null;
                if (++_pressedCount < _tripSamples) return EStopEvent.None;
                bool wasPressed = Pressed;
                Pressed = true;
                if (wasPressed) return EStopEvent.None;   // same press as before: already handled

                // Debounced released -> pressed edge: a new press.
                if (Latched && _toggleWithButton)
                {
                    if (nowUtc - _latchedSinceUtc < _minLatch) return EStopEvent.ResetIgnoredTooSoon;
                    Latched = false;
                    LatchReason = null;
                    return EStopEvent.ResetByButton;
                }
                Latched = true;
                _latchedSinceUtc = nowUtc;
                LatchReason = _toggleWithButton ? "E-stop button pressed - press again to restart" : "E-stop button pressed (or wire broken)";
                LastTripUtc = nowUtc;
                TripCount++;
                return EStopEvent.Tripped;
            }

            _pressedCount = 0;
            _releasedSinceUtc ??= nowUtc;
            if (nowUtc - _releasedSinceUtc.Value >= _releaseStable) Pressed = false;
            return EStopEvent.None;
        }
    }

    /// <summary>Tries to clear the latch (the explicit reset from the GUI).</summary>
    /// <returns>Whether the latch is now clear, and a message for the operator.</returns>
    public (bool Success, string Message) TryReset()
    {
        lock (_lock)
        {
            if (Pressed || RawPressed)
                return (false, _toggleWithButton
                    ? "Reset refused: the E-stop button is still held down (or its pin is unreadable). Let go of it first."
                    : "Reset refused: the E-stop button is still pressed (or its wire is broken). Release it first.");
            if (!Latched)
                return (true, "E-stop was not latched.");
            Latched = false;
            LatchReason = null;
            return (true, "E-stop reset. Motion is enabled again once the zone is not STOP and the LiDAR is healthy.");
        }
    }
}
