using System.Globalization;
using Ghostclip.Core;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Ghostclip.Host;

internal static class Program
{
    /// <summary>Set by the installer before uninstalling or updating: the running instance shuts down cleanly.</summary>
    public const string ExitEventName = @"Local\Ghostclip.Exit";

    /// <summary>Галерея передаёт в трей запрос на установку обновления.</summary>
    public const string UpdateEventName = @"Local\Ghostclip.Update";

    /// <summary>Set by the library when the settings page starts or stops waiting for a new hotkey.</summary>
    public const string HotkeyCaptureEventName = @"Local\Ghostclip.HotkeyCapture.Changed";

    /// <summary>Held by the tray for as long as it runs: one per user session.</summary>
    private const string HostMutexName = @"Local\Ghostclip.Host";

    /// <summary>
    /// Ghostclip.exe                         tray app
    /// Ghostclip.exe --save and others       the running instance does it (see <see cref="TrayCommands"/>)
    /// Ghostclip.exe --trim clip start end   trimmed copy by stream copy, then exits
    /// Ghostclip.exe --compress clip         copy that fits the Discord limit, then exits
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var command = args.Length > 0 ? args[0].ToLowerInvariant() : null;
        if (command is "--trim" or "--compress")
        {
            return RunTool(command, args);
        }
        if (command == "--library")
        {
            // Its own process, alive only while the window is open: the tray stays as light as it is.
            return Library.LibraryProgram.Run(args.Length > 1 ? args[1] : null);
        }

        // For the running copy, if there is one. With none, starting to record because of it would be a surprise,
        // after --pause above all. Before the mutex: holding it even for a moment could turn a tray starting away.
        if (TrayCommands.Parse(command) is { } forwarded)
        {
            if (EventWaitHandle.TryOpenExisting(TrayCommands.EventName(forwarded), out var request))
            {
                using (request) request.Set();
            }
            return 0;
        }

        // One host per user session.
        using var single = new Mutex(initiallyOwned: true, HostMutexName, out var first);
        if (!first) return 0;

        var (paths, config, problem, level, firstRun) = Start("host");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error(e.Exception, "Unhandled UI exception");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Error(e.Exception, "Unobserved task exception");

        try
        {
            Log.Information("Ghostclip {Version} starting", typeof(Program).Assembly.GetName().Version);
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApp(paths, config, problem, level, firstRun));
            return 0;
        }
        finally
        {
            Log.Information("Ghostclip stopped");
            Log.CloseAndFlush();
        }
    }

    // Command-line tools: no tray, no worker. Result and errors go to the log.
    private static int RunTool(string command, string[] args)
    {
        var (paths, config, _, _, _) = Start("tools");
        try
        {
            var tools = new ClipTools(paths, () => config, Log.ForContext<ClipTools>());
            if (command == "--trim" && args.Length >= 4)
            {
                var start = double.Parse(args[2], CultureInfo.InvariantCulture);
                var end = double.Parse(args[3], CultureInfo.InvariantCulture);
                tools.TrimAsync(args[1], start, end).GetAwaiter().GetResult();
                return 0;
            }
            if (command == "--compress" && args.Length >= 2)
            {
                tools.CompressAsync(args[1]).GetAwaiter().GetResult();
                return 0;
            }
            Log.Error("Usage: --trim <clip> <start> <end> | --compress <clip>");
            return 2;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or FormatException or UnauthorizedAccessException)
        {
            Log.Error("{Command} failed: {Error}", command, ex.Message);
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    internal static (GhostclipPaths Paths, GhostclipConfig Config, string? Problem, LoggingLevelSwitch Level, bool FirstRun) Start(string logName)
    {
        var paths = GhostclipPaths.Default;
        string? migrationError = null;
        try
        {
            paths.MigrateFrom(GhostclipPaths.OldDataDir, deleteOld: true);
            paths.MigrateFrom(GhostclipPaths.InstallRoot, deleteOld: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again on the next start; nothing here is needed to record.
            migrationError = ex.Message;
        }
        paths.EnsureCreated();
        // Loading writes the defaults, and an update keeps the file: only a new install has none here.
        var firstRun = !File.Exists(paths.ConfigFile);
        var config = ConfigStore.Load(paths.ConfigFile, out var problem);
        UiText.Use(config.Language);
        var level = new LoggingLevelSwitch(ToSerilog(config.LogLevel));
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(level)
            .WriteTo.File(
                Path.Combine(paths.LogsDir, logName + "-.log"),
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: 5 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: 10,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        if (problem is not null) Log.Warning("{Problem}", problem);
        // Первый запуск: сразу наши настройки - 10 минут повтора и клавиши как у NVIDIA.
        if (firstRun && logName == "host")
        {
            config = (config with { ClipSeconds = 600, ScreenshotHotkey = "Alt+F1", RegionScreenshotHotkey = "Alt+F2" }).Normalize();
            ConfigStore.Save(paths.ConfigFile, config);
        }
        if (migrationError is not null) Log.Warning("Could not move data from {Old}: {Error}", GhostclipPaths.OldDataDir, migrationError);
        return (paths, config, problem, level, firstRun);
    }

    public static LogEventLevel ToSerilog(GhostclipLogLevel level) => level switch
    {
        GhostclipLogLevel.Debug => LogEventLevel.Debug,
        GhostclipLogLevel.Warning => LogEventLevel.Warning,
        GhostclipLogLevel.Error => LogEventLevel.Error,
        _ => LogEventLevel.Information,
    };
}
