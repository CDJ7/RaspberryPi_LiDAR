using System.Text.Json.Serialization;
using LidarPi.Api;
using LidarPi.Config;
using LidarPi.Hardware;
using LidarPi.Lidar;
using LidarPi.Safety;
using LidarPi.Services;
using LidarPi.Tools;
using Microsoft.AspNetCore.Authentication;

namespace LidarPi;

/// <summary>
/// Entry point of the Pi program. Builds the ASP.NET Core host that runs, side by side:
/// the LiDAR reader thread, the 10 ms safety loop, the LCD thread and the Kestrel REST API.
/// </summary>
/// <remarks>
/// Command-line flags (handled here, then removed before the host sees the arguments):
/// <list type="bullet">
/// <item><c>--simulate</c>: fake moving LiDAR scene; GPIO and LCD actions are only logged.
/// Use it to run the whole system on the Windows PC.</item>
/// <item><c>--check [--scans N]</c>: LiDAR smoke test (info, health, scan rate,
/// front/left/back/right distances), then exit. Can be combined with <c>--simulate</c>.</item>
/// <item><c>--gpio-check [--seconds N] [--motion]</c>: wiring test of the LEDs and the E-stop
/// input (and, with <c>--motion</c>, the motion-enable output), then exit. No LiDAR needed.</item>
/// <item><c>--lcd-test [--address 0x3F]</c>: I2C bus scan for the LCD backpack, then test
/// patterns and every status message on the real LCD, then exit.</item>
/// </list>
/// </remarks>
public static class Program
{
    /// <summary>Parses our flags, then runs either the service or the <c>--check</c> tool.</summary>
    /// <returns>Process exit code (0 = OK).</returns>
    public static int Main(string[] args)
    {
        bool simulate = HasFlag(args, "--simulate");
        bool check = HasFlag(args, "--check");
        bool gpioCheck = HasFlag(args, "--gpio-check");
        bool testMotion = HasFlag(args, "--motion");
        bool lcdTest = HasFlag(args, "--lcd-test");
        int scansIndex = IndexOf(args, "--scans");
        int secondsIndex = IndexOf(args, "--seconds");
        int addressIndex = IndexOf(args, "--address");
        int scans = IntAfter(args, scansIndex, 20, 1, 1000);
        int seconds = IntAfter(args, secondsIndex, 15, 1, 600);
        int? address = addressIndex >= 0 && addressIndex + 1 < args.Length ? ParseI2cAddress(args[addressIndex + 1]) : null;

        // The generic host's command-line parser expects "--key value" pairs and would choke on
        // our bare switches, so strip them (and their numbers) before handing the rest (e.g. --urls) to the host.
        string[] hostArgs = args
            .Where((a, i) => !IsOurFlag(a) && !(scansIndex >= 0 && i == scansIndex + 1) && !(secondsIndex >= 0 && i == secondsIndex + 1)
                && !(addressIndex >= 0 && i == addressIndex + 1))
            .ToArray();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = hostArgs,
            // The systemd service starts us with WorkingDirectory set, but be safe: always read
            // appsettings.json from the folder that contains the executable.
            ContentRootPath = AppContext.BaseDirectory,
        });

        ConfigureServices(builder, simulate, check, gpioCheck, lcdTest);
        WebApplication app = builder.Build();

        if (lcdTest)
        {
            // --lcd-test: no web server, no LiDAR, no GPIO - only the I2C LCD, then exit.
            return app.Services.GetRequiredService<LcdCheck>().Run(address);
        }

        if (gpioCheck)
        {
            // --gpio-check: no web server, no LiDAR, no LCD - only the GPIO pins, then exit.
            return app.Services.GetRequiredService<GpioCheck>().Run(seconds, testMotion);
        }

        if (check)
        {
            // --check: no web server, no GPIO, no LCD - only the LiDAR, then exit.
            return app.Services.GetRequiredService<LidarCheck>().Run(scans);
        }

        AppOptions options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AppOptions>>().Value;
        app.Logger.LogInformation("LidarAgv starting ({Mode}), REST API on http://{Addr}:{Port}",
            simulate ? "SIMULATION" : "hardware", options.ListenAddress, options.HttpPort);

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapLidarApi();
        app.Run();
        return 0;
    }

    /// <summary>True if the command line contains <paramref name="flag"/> (case-insensitive).</summary>
    private static bool HasFlag(string[] args, string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

    /// <summary>Position of <paramref name="flag"/> in the arguments, or -1 if it is not there.</summary>
    private static int IndexOf(string[] args, string flag) =>
        Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The number after the flag at <paramref name="index"/>, clamped to min..max, or
    /// <paramref name="fallback"/> if the flag or a valid number is missing.
    /// </summary>
    private static int IntAfter(string[] args, int index, int fallback, int min, int max) =>
        index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int n) ? Math.Clamp(n, min, max) : fallback;

    /// <summary>Our own switches, which are removed before the host parses the command line.</summary>
    private static bool IsOurFlag(string arg) =>
        arg.Equals("--simulate", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--check", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--scans", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--gpio-check", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--seconds", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--motion", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--lcd-test", StringComparison.OrdinalIgnoreCase)
        || arg.Equals("--address", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses "0x3F", "3F" or "63" as an I2C address; null if it is not a valid 7-bit address.</summary>
    /// <remarks>Plain digits are read as hex too, because i2cdetect prints addresses in hex.</remarks>
    private static int? ParseI2cAddress(string text)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        bool ok = int.TryParse(t, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int a);
        return ok && a is >= 0x03 and <= 0x77 ? a : null;
    }

    /// <summary>
    /// Limits the log to warnings and errors for the check modes, so their printed table stays
    /// readable. WHY category filters instead of SetMinimumLevel: appsettings.json sets
    /// "Default": "Information", and a configured rule overrides the minimum level; a rule for a
    /// named category is more specific, so it wins.
    /// </summary>
    private static void QuietLogging(WebApplicationBuilder builder)
    {
        builder.Logging.AddFilter("LidarPi", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
    }

    /// <summary>Registers options, hardware wrappers, background services and the API.</summary>
    private static void ConfigureServices(WebApplicationBuilder builder, bool simulate, bool check, bool gpioCheck, bool lcdTest)
    {
        // Integrates with systemd: "Type=notify" readiness, journal log format, SIGTERM -> clean stop.
        // It is a no-op when not started by systemd (e.g. F5 in Visual Studio).
        builder.Host.UseSystemd();
        builder.Logging.AddSimpleConsole(o =>
        {
            o.SingleLine = true;
            o.TimestampFormat = "HH:mm:ss.fff ";
        });

        builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.SectionName));
        builder.Services.PostConfigure<AppOptions>(o => o.Simulate = simulate);

        AppOptions bootOptions = builder.Configuration.GetSection(AppOptions.SectionName).Get<AppOptions>() ?? new AppOptions();
        builder.WebHost.UseUrls($"http://{bootOptions.ListenAddress}:{bootOptions.HttpPort}");
        builder.Host.ConfigureHostOptions(o => o.ShutdownTimeout = TimeSpan.FromSeconds(8));

        // Shared singletons (one instance for the whole program).
        builder.Services.AddSingleton<ConfigStore>();
        builder.Services.AddSingleton<SimulationControl>();
        builder.Services.AddSingleton<GpioChipLocator>();
        builder.Services.AddSingleton<LedController>();
        builder.Services.AddSingleton<SystemInfoService>();

        // The one place where simulation and hardware differ for the LiDAR: everything else
        // only sees the abstract LidarDevice.
        if (simulate) builder.Services.AddSingleton<LidarDevice, SimulatedLidar>();
        else builder.Services.AddSingleton<LidarDevice, RpLidarA1>();

        if (lcdTest)
        {
            // --lcd-test prints its own results; I2C errors still show.
            QuietLogging(builder);
            builder.Services.AddSingleton<LcdCheck>();
            return;
        }

        if (gpioCheck)
        {
            // --gpio-check prints its own results; warnings and GPIO errors still show.
            QuietLogging(builder);
            builder.Services.AddSingleton<GpioCheck>();
            return;
        }

        if (check)
        {
            // --check prints its own results; keep the log to warnings so the table stays readable.
            QuietLogging(builder);
            builder.Services.AddSingleton<LidarCheck>();
            return;
        }

        // Background services. Each is registered once as a singleton AND as a hosted service,
        // so the API can talk to the same instance that the host starts and stops.
        // Stop order is the reverse of this list: LCD, then safety (motion LOW, LEDs off), then LiDAR (motor off).
        builder.Services.AddSingleton<LidarService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LidarService>());
        builder.Services.AddSingleton<SafetyMonitor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SafetyMonitor>());
        builder.Services.AddSingleton<LcdDisplayManager>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<LcdDisplayManager>());
        // Room map for the GUIs: only reads the scans, so it can never affect the safety loop.
        builder.Services.AddSingleton<RoomMapper>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RoomMapper>());

        // These depend on the safety loop, so they only exist in service mode (the check modes
        // above return before SafetyMonitor is registered, and DI validation would fail).
        builder.Services.AddSingleton<ShutdownService>();
        builder.Services.AddTransient<ApiDeps>();

        // REST API: Basic auth on every endpoint.
        builder.Services.AddAuthentication(BasicAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, BasicAuthHandler>(BasicAuthHandler.SchemeName, null);
        builder.Services.AddAuthorization();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    }
}
