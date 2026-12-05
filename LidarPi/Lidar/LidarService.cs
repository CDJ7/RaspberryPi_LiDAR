using System.Diagnostics;
using LidarPi.Config;
using LidarPi.Core;
using Microsoft.Extensions.Options;

namespace LidarPi.Lidar;

/// <summary>Snapshot of the LiDAR reader's state for the API and the safety loop.</summary>
/// <param name="Connected">True while revolutions are being received.</param>
/// <param name="Device">Device description ("/dev/rplidar" or "simulator").</param>
/// <param name="Info">Last GET_INFO result (kept after a disconnect).</param>
/// <param name="Health">Last GET_HEALTH result.</param>
/// <param name="ScanRateHz">Smoothed revolutions per second.</param>
/// <param name="ErrorCount">Number of failures since start (each one caused a reconnect).</param>
/// <param name="LastError">Message of the most recent failure.</param>
public sealed record LidarStatus(
    bool Connected, string Device, LidarDeviceInfo? Info, LidarHealth? Health,
    double ScanRateHz, int ErrorCount, string? LastError);

/// <summary>
/// Runs the LiDAR driver on its own thread, processes every revolution and publishes it
/// through <see cref="Scans"/>. Reconnects automatically after any error
/// (port of <c>agv_pi/lidar/lidar_service.py</c>).
/// </summary>
/// <remarks>
/// WHY a dedicated thread (not async): the serial reads block for up to the read timeout,
/// and keeping them off the thread pool means a stalled LiDAR can never delay Kestrel or
/// the safety loop. The safety loop does not depend on this thread being alive: it only
/// looks at the age of the newest scan, so a hung reader still ends in a "stale" fault.
/// </remarks>
public sealed class LidarService : BackgroundService
{
    private readonly LidarDevice _device;
    private readonly ConfigStore _config;
    private readonly LidarOptions _options;
    private readonly ILogger<LidarService> _logger;
    private readonly CancellationTokenSource _stopMotor = new();   // set by shutdown: stop and do not reconnect
    private readonly object _holdLock = new();
    private CancellationTokenSource _hold = new();   // cancelled while the E-stop holds the motor off
    private volatile bool _held;
    private Thread? _thread;
    private volatile LidarStatus _status;

    /// <summary>Shown as the LiDAR error while the motor is held off, so the fault text explains the missing scans.</summary>
    private const string HeldMessage = "motor stopped by E-stop";

    /// <summary>Newest processed revolution. The safety loop and GET /api/scan read from here.</summary>
    public LatestValue<ProcessedScan> Scans { get; } = new();

    /// <summary>Current reader state (cheap, lock-free read).</summary>
    public LidarStatus Status => _status;

    /// <summary>Creates the service around whichever <see cref="LidarDevice"/> Program.cs registered.</summary>
    public LidarService(LidarDevice device, ConfigStore config, IOptions<AppOptions> options, ILogger<LidarService> logger)
    {
        _device = device;
        _config = config;
        _options = options.Value.Lidar;
        _logger = logger;
        _status = new LidarStatus(false, device.Description, null, null, 0, 0, null);
    }

    /// <summary>
    /// Stops the motor and keeps it stopped (used by the shutdown command). Returns once
    /// the reader thread has closed the device, or after a 3 s timeout.
    /// </summary>
    public void StopPermanently()
    {
        _stopMotor.Cancel();
        if (_thread is not null && !_thread.Join(TimeSpan.FromSeconds(3)))
            _device.Close();   // reader is stuck in a read: close from here as a last resort
    }

    /// <summary>True while <see cref="SetMotorHeld"/> keeps the scan motor off.</summary>
    public bool MotorHeld => _held;

    /// <summary>
    /// Holds the scan motor off (true) or lets it run again (false). Called every safety-loop
    /// tick with the E-stop latch state, so it returns at once when nothing changes.
    /// </summary>
    /// <remarks>
    /// WHY a cancellation token and not just a flag: the reader can be blocked in the 2 s motor
    /// spin-up wait or a serial read; cancelling ends those at once, and the reader's normal
    /// <c>finally</c> then closes the device, which stops scanning and the motor.
    /// </remarks>
    public void SetMotorHeld(bool held)
    {
        if (held == _held) return;
        lock (_holdLock)
        {
            if (held == _held) return;
            _held = held;
            if (held)
            {
                _hold.Cancel();
                _logger.LogInformation("LiDAR motor held off by the E-stop");
            }
            else
            {
                // Not disposed: the reader may still hold a token linked to it. It owns no timer
                // or handle that was ever requested, so leaving it to the GC leaks nothing.
                _hold = new CancellationTokenSource();
                _logger.LogInformation("LiDAR motor released by the E-stop reset: spinning up");
            }
        }
    }

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _stopMotor.Token);
        _thread = new Thread(() => RunReader(linked.Token)) { Name = "lidar-reader", IsBackground = true };
        _thread.Start();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        StopPermanently();   // SIGTERM / service stop: always leave the motor stopped
        _logger.LogInformation("LiDAR reader stopped");
    }

    /// <summary>Reader thread body: connect, read revolutions, and on any error wait and reconnect.</summary>
    private void RunReader(CancellationToken token)
    {
        int errors = 0;
        while (!token.IsCancellationRequested)
        {
            if (_held)
            {
                // E-stop latched: stay disconnected (motor off) and check again shortly.
                _status = _status with { Connected = false, ScanRateHz = 0, LastError = HeldMessage };
                token.WaitHandle.WaitOne(100);
                continue;
            }

            CancellationToken holdToken;
            lock (_holdLock) holdToken = _hold.Token;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token, holdToken);
            if (_status.LastError == HeldMessage)
                _status = _status with { LastError = "motor spinning up after E-stop reset" };
            try
            {
                _device.Open();
                _status = _status with { Connected = true, Info = _device.Info, Health = _device.Health };
                _logger.LogInformation("LiDAR connected ({Device}), scanning", _device.Description);
                double rate = 0;
                long last = Stopwatch.GetTimestamp();
                foreach (IReadOnlyList<RawMeasurement> raw in _device.ScanRevolutions(session.Token))
                {
                    if (session.IsCancellationRequested) break;
                    long now = Stopwatch.GetTimestamp();
                    double dt = Math.Max(Stopwatch.GetElapsedTime(last, now).TotalSeconds, 1e-3);
                    last = now;
                    // Exponential moving average: smooth enough to read, quick to react.
                    rate = rate == 0 ? 1.0 / dt : 0.8 * rate + 0.2 / dt;
                    // Read the config once per revolution so a change cannot be half-applied.
                    Scans.Publish(ScanProcessor.Process(raw, _config.Current, _options));
                    _status = _status with { ScanRateHz = Math.Round(rate, 2) };
                }
            }
            catch (Exception) when (holdToken.IsCancellationRequested && !token.IsCancellationRequested)
            {
                // Stopped on purpose by the E-stop in the middle of a read: not a LiDAR failure.
            }
            catch (Exception ex)   // ANY failure (unplugged, timeout, bad data, bug) -> reconnect, never kill the thread
            {
                errors++;
                _status = _status with { Connected = false, ErrorCount = errors, LastError = ex.Message, ScanRateHz = 0 };
                _logger.LogError("LiDAR failure #{Count}: {Message}. Reconnecting in {Delay} s", errors, ex.Message, _options.ReconnectSeconds);
            }
            finally
            {
                _device.Close();
                _status = _status with { Connected = false, ScanRateHz = 0 };
            }
            if (_held) continue;   // E-stop: go straight to the hold state, no reconnect delay
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(_options.ReconnectSeconds));
        }
        // Replace any old error so the fault text explains why data stopped.
        _status = _status with { Connected = false, ScanRateHz = 0, LastError = "LiDAR stopped (service stopping / shutdown)" };
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        _stopMotor.Dispose();
        _device.Dispose();
        base.Dispose();
    }
}
