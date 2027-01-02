using System.Diagnostics;
using Ghostclip.Core;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Ghostclip.Host;

/// <summary>The tray app: icon and menu, hotkeys, saving, screenshots, sessions, and the worker's lifecycle.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly GhostclipPaths _paths;
    private readonly LoggingLevelSwitch _level;
    private readonly ILogger _log = Log.ForContext<TrayApp>();
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _saveItem;
    private readonly ToolStripMenuItem _shortClipItem;
    private readonly ToolStripMenuItem _screenshotItem;
    private readonly ToolStripMenuItem _regionItem;
    private readonly Indicators _indicators = new();
    private static readonly int[] ReplayLengths = [60, 180, 300, 600];
    private readonly ToolStripMenuItem _lengthItem = new();
    private readonly ToolStripMenuItem _badgeItem = new();
    private readonly ToolStripMenuItem _borderItem = new();
    private readonly ToolStripMenuItem _sessionItem;
    private readonly ToolStripMenuItem _micItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly ToolStripMenuItem _updateItem = new() { Visible = false };
    private readonly ToolStripMenuItem _copyLastItem;
    private readonly ToolStripMenuItem _libraryItem;
    private readonly ToolStripMenuItem _clipsFolderItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _logsItem;
    private readonly ToolStripMenuItem _exitItem;
    // Each registered hotkey as the menu names it (missing when none is), and the update waiting to be applied.
    private readonly Dictionary<HotkeyAction, string> _hotkeyLabels = [];
    private AppUpdate? _update;
    private bool _updating;
    private readonly CancellationTokenSource _stopUpdates = new();
    private readonly ScreenshotTaker _screenshots;
    private readonly SessionRecorder _session;
    private readonly AutoSession _autoSession = new();
    private readonly StorageKeeper _storage;
    private readonly UpdateClient _updates = new(Environment.GetEnvironmentVariable("CLIPRECORDER_FEED"));
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 2 * 60 * 1000 };
    private readonly HotkeyWindow _hotkey = new();
    private readonly WorkerSupervisor _worker;
    private readonly ClipSaver _saver;
    private readonly System.Windows.Forms.Timer _foregroundTimer = new() { Interval = 2000 };
    private readonly System.Windows.Forms.Timer _diskTimer = new() { Interval = 60_000 };
    // Клавиши, занятые другой программой (оверлей NVIDIA): пробуем забрать, пока не освободятся.
    private readonly System.Windows.Forms.Timer _hotkeyRetry = new() { Interval = 5000 };
    private readonly LowDiskWatch _lowDisk = new();
    private string _foreground = ClipNaming.FallbackGame;
    private string _game = ClipNaming.FallbackGame;
    private uint _gamePid;
    private readonly ConfirmationSound _sound = new();
    private readonly ConfirmationSound _mutedSound = new(784.0, 523.25);
    private readonly ConfirmationSound _unmutedSound = new(523.25, 784.0);
    // Muted by the hotkey. Never saved: Ghostclip always starts with the microphone on.
    private bool _micMuted;
    private bool _paused;
    private string? _pausedFor;
    private bool Paused => _paused || _pausedFor is not null;
    private bool _welcomePending;
    private readonly List<(EventWaitHandle Request, RegisteredWaitHandle Wait)> _commands = [];
    private readonly EventWaitHandle _exitRequest = new(false, EventResetMode.AutoReset, Program.ExitEventName);
    private readonly RegisteredWaitHandle _exitRequestWait;
    private readonly EventWaitHandle _updateRequest = new(false, EventResetMode.AutoReset, Program.UpdateEventName);
    private readonly EventWaitHandle _hotkeyCapture = new(false, EventResetMode.AutoReset, Program.HotkeyCaptureEventName);
    private readonly RegisteredWaitHandle _hotkeyCaptureWait;
    private readonly System.Windows.Forms.Timer _hotkeyResume = new() { Interval = 1000 };
    private readonly RegisteredWaitHandle _updateRequestWait;
    private bool _shuttingDown;
    private GhostclipConfig _config;
    private WorkerStatus _status = new() { State = WorkerState.Starting };
    // The settings page (in the library) writes config.json; this applies it, and hand edits too.
    private readonly FileSystemWatcher _configWatcher;
    private readonly System.Windows.Forms.Timer _configReload = new() { Interval = 300 };
    private int _configRetries;
    private string? _configError;
    private RecorderStatus? _published;
    private string? _lastClip;
    // The saves still being made into MP4s: "Copy last clip" right after a save means that one, not the one before.
    private Task _finishing = Task.CompletedTask;
    private DateTime _lastWarningUtc;
    // Why the recorder stopped, for the library: the balloon that said so is gone after a few seconds.
    private string? _problem;

    public TrayApp(GhostclipPaths paths, GhostclipConfig config, string? configProblem, LoggingLevelSwitch level, bool firstRun)
    {
        _welcomePending = firstRun;
        _paths = paths;
        _config = config;
        _level = level;
        _ui = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(_ui);

        // Texts come from ApplyTexts, in the chosen language.
        _saveItem = new ToolStripMenuItem("", null, (_, _) => SaveClip()) { Font = new Font(SystemFonts.MenuFont!, FontStyle.Bold) };
        _shortClipItem = new ToolStripMenuItem("", null, (_, _) => SaveClip(_config.ShortClipSeconds));
        _screenshotItem = new ToolStripMenuItem("", null, (_, _) => TakeScreenshot());
        _regionItem = new ToolStripMenuItem("", null, (_, _) => TakeRegionScreenshot());
        _sessionItem = new ToolStripMenuItem("", null, (_, _) => ToggleSession());
        _micItem = new ToolStripMenuItem("", null, (_, _) => ToggleMicrophone());
        _pauseItem = new ToolStripMenuItem("", null, (_, _) => TogglePause());
        _copyLastItem = new ToolStripMenuItem("", null, (_, _) => CopyLastClip());
        _libraryItem = new ToolStripMenuItem("", null, (_, _) => OpenLibrary());
        _clipsFolderItem = new ToolStripMenuItem("", null, (_, _) => OpenFolder(_config.ResolvedClipsFolder));
        _settingsItem = new ToolStripMenuItem("", null, (_, _) => OpenLibrary(settings: true));
        _logsItem = new ToolStripMenuItem("", null, (_, _) => OpenFolder(_paths.LogsDir));
        _exitItem = new ToolStripMenuItem("", null, (_, _) => Exit());
        var menu = new ContextMenuStrip();
        TrayMenuStyle.Apply(menu);
        _updateItem.Name = TrayMenuStyle.UpdateItemName;
        menu.Items.Add(_statusItem);
        menu.Items.Add(_updateItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_saveItem);
        menu.Items.Add(_shortClipItem);
        menu.Items.Add(_screenshotItem);
        menu.Items.Add(_regionItem);
        menu.Items.Add(_sessionItem);
        menu.Items.Add(_micItem);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_copyLastItem);
        menu.Items.Add(_libraryItem);
        menu.Items.Add(_clipsFolderItem);
        menu.Items.Add(new ToolStripSeparator());
        // Самое нужное меняется прямо в меню; всё остальное - в окне настроек.
        foreach (var seconds in ReplayLengths)
        {
            _lengthItem.DropDownItems.Add(new ToolStripMenuItem("", null, (_, _) => ChangeConfig(c => c with { ClipSeconds = seconds })) { Tag = seconds });
        }
        _badgeItem.Click += (_, _) => ChangeConfig(c => c with { ShowIndicator = !c.ShowIndicator });
        _borderItem.Click += (_, _) => ChangeConfig(c => c with { ShowRecordingBorder = !c.ShowRecordingBorder });
        menu.Items.Add(_lengthItem);
        menu.Items.Add(_badgeItem);
        menu.Items.Add(_borderItem);
        menu.Items.Add(_settingsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_logsItem);
        menu.Items.Add(_exitItem);

        _icon = new NotifyIcon { Icon = TrayIcons.Waiting, ContextMenuStrip = menu, Visible = true };
        _icon.DoubleClick += (_, _) => OpenLibrary();
        _icon.BalloonTipClicked += (_, _) => OpenLibrary(_lastClip);

        _saver = new ClipSaver(paths, () => _config, Log.ForContext<ClipSaver>());
        _screenshots = new ScreenshotTaker(() => _config, Log.ForContext<ScreenshotTaker>());
        _session = new SessionRecorder(paths, () => _config, _saver, Log.ForContext<SessionRecorder>());
        _storage = new StorageKeeper(paths, () => _config, () => _gamePid != 0, Log.ForContext<StorageKeeper>());
        // The menu shows how long the session has been running.
        _session.Ticked += ApplyTexts;
        // Two GetForegroundWindow calls a second, nothing more: the version info is cached per process.
        _foregroundTimer.Tick += (_, _) => CheckForeground();
        _foregroundTimer.Interval = ForegroundInterval(_config);
        _foregroundTimer.Start();
        // Windows shutting down or signing out: a clean exit, so the buffer goes and a session is kept, as with Exit.
        Microsoft.Win32.SystemEvents.SessionEnded += OnSessionEnded;
        _diskTimer.Tick += (_, _) => CheckDiskSpace();
        _diskTimer.Start();
        _hotkeyRetry.Tick += (_, _) => RetryHotkeys();
        _hotkeyRetry.Start();

        // Первая проверка через две минуты, затем каждые шесть часов.
        _updateItem.Click += (_, _) => InstallUpdate();
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = 6 * 60 * 60 * 1000;
            await CheckForUpdateAsync();
        };
        _updateTimer.Start();
        // Монитор включили, отключили или сменили разрешение: переставить рамку и значок.
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        ApplyAutostart();
        _worker = new WorkerSupervisor(Log.ForContext<WorkerSupervisor>());
        _worker.StatusChanged += s => _ui.Post(_ => OnStatus(s), null);
        _worker.ErrorReported += (message, fatal) => _ui.Post(_ => OnWorkerError(message, fatal), null);
        _hotkey.Pressed += action =>
        {
            switch (action)
            {
                case HotkeyAction.SaveClip: SaveClip(); break;
                case HotkeyAction.Screenshot: TakeScreenshot(); break;
                case HotkeyAction.Session: ToggleSession(); break;
                case HotkeyAction.MicMute: ToggleMicrophone(); break;
                case HotkeyAction.ShortClip: SaveClip(_config.ShortClipSeconds); break;
                case HotkeyAction.Pause: TogglePause(); break;
                case HotkeyAction.Bookmark: MarkSession(); break;
                case HotkeyAction.RegionScreenshot: TakeRegionScreenshot(); break;
                case HotkeyAction.Library: OpenLibrary(); break;
            }
        };
        // An exit request set before this instance existed (by the installer's hook,
        // while some other process kept the event alive) is not meant for it.
        _exitRequest.Reset();
        foreach (var command in Enum.GetValues<TrayCommand>())
        {
            var request = new EventWaitHandle(false, EventResetMode.AutoReset, TrayCommands.EventName(command));
            _commands.Add((request, ThreadPool.RegisterWaitForSingleObject(
                request, (_, _) => _ui.Post(_ => RunCommand(command), null), null, Timeout.Infinite, executeOnlyOnce: false)));
        }
        _exitRequestWait = ThreadPool.RegisterWaitForSingleObject(
            _exitRequest, (_, _) => _ui.Post(_ => Exit(), null), null, Timeout.Infinite, executeOnlyOnce: true);
        // Одна команда для галереи и меню в трее.
        _updateRequest.Reset();
        _updateRequestWait = ThreadPool.RegisterWaitForSingleObject(
            _updateRequest, (_, _) => _ui.Post(_ => InstallUpdate(), null),
            null, Timeout.Infinite, executeOnlyOnce: false);
        _hotkeyCaptureWait = ThreadPool.RegisterWaitForSingleObject(
            _hotkeyCapture, (_, _) => _ui.Post(_ => OnHotkeyCaptureChanged(), null), null, Timeout.Infinite, executeOnlyOnce: false);
        _hotkeyResume.Tick += (_, _) => ResumeHotkeys();

        RememberBufferFolder();
        ClearOldBuffers();
        RegisterHotkeys();
        if (configProblem is not null) Notify(L("Settings reset", "Configurações redefinidas", "Configuración restablecida", "Настройки сброшены"), configProblem, ToolTipIcon.Warning);
        // A listed program already in front: the worker hears it before anything it could record.
        CheckPrivateAppNow();
        _worker.Start(_config);
        PublishStatus(_status);
        _ = RecoverPendingAsync();

        // A save is a write to config.json.tmp and a rename, so it arrives as a burst of events.
        _configReload.Tick += (_, _) => ReloadConfig();
        _configWatcher = new FileSystemWatcher(_paths.DataDir, Path.GetFileName(_paths.ConfigFile))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        _configWatcher.Changed += (_, _) => _ui.Post(_ => QueueReload(), null);
        _configWatcher.Created += (_, _) => _ui.Post(_ => QueueReload(), null);
        _configWatcher.Renamed += (_, _) => _ui.Post(_ => QueueReload(), null);
        // Started on the defaults: the file may only have been busy. What's wrong with it was said above, once.
        if (configProblem is not null)
        {
            ConfigStore.TryRead(_paths.ConfigFile, out _, out _configError);
            QueueReload();
        }
    }

    private void QueueReload()
    {
        if (_shuttingDown) return;
        _configRetries = 0;
        _configReload.Stop();
        _configReload.Start();
    }

    private void ReloadConfig()
    {
        _configReload.Stop();
        if (_shuttingDown) return;
        if (!ConfigStore.TryRead(_paths.ConfigFile, out var config, out var error))
        {
            // Caught mid-write (the file is replaced atomically, but can be busy for a moment): try again shortly.
            if (++_configRetries <= 3)
            {
                _configReload.Start();
                return;
            }
            if (error != _configError)
            {
                _configError = error;
                _log.Warning("config.json can't be read; keeping the current settings: {Error}", error);
                Notify(L("Settings not applied", "Configurações não aplicadas", "Configuración no aplicada", "Настройки не применены"),
                    L($"config.json can't be read ({error}). Ghostclip keeps the current settings.",
                        $"Não foi possível ler o config.json ({error}). O Ghostclip mantém as configurações atuais.", $"No se puede leer config.json ({error}). Ghostclip mantiene la configuración actual.", "Не удалось прочитать config.json. Ghostclip сохраняет текущие настройки."), ToolTipIcon.Warning);
            }
            return;
        }
        _configError = null;
        var fresh = config!;
        if (fresh == _config) return;
        ApplyConfig(fresh);
    }

    // Only when the badge would change: a recording session writes a handful of times, not every second.
    private void PublishStatus(WorkerStatus status)
    {
        var published = RecorderStatus.From(Environment.ProcessId, status, _config.Fps, _problem, _update?.Version, _updating);
        if (published == _published) return;
        try
        {
            StatusFile.Write(_paths.StatusFile, published);
            _published = published;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Debug("Could not write the status file: {Error}", ex.Message);
        }
    }

    // A new hotkey another program already holds must not leave you without one: the old one stays.
    // All are let go first, so two actions can swap keys.
    private void RegisterHotkeys(GhostclipConfig? previous = null)
    {
        _hotkey.UnregisterAll();
        _hotkeyLabels.Clear();
        // A save lands in the second before the keys come back: they register now, so one already taken keeps its old key.
        if (!Library.LibraryProgram.IsCapturingHotkey()) _hotkey.Resume();
        foreach (var action in Enum.GetValues<HotkeyAction>()) Register(action, previous);
        ApplyTexts();
    }

    // Turning the microphone on or off takes or frees the mute key alone: the others stay, with no new warnings.
    private void RegisterMuteHotkey()
    {
        _hotkey.Unregister(HotkeyAction.MicMute);
        _hotkeyLabels.Remove(HotkeyAction.MicMute);
        Register(HotkeyAction.MicMute, previous: null);
        ApplyTexts();
    }

    // From another launch of Ghostclip.exe: the same as the hotkeys, whether or not they have a key.
    private void RunCommand(TrayCommand command)
    {
        if (_shuttingDown) return;
        switch (command)
        {
            case TrayCommand.SaveClip: SaveClip(); break;
            case TrayCommand.ShortClip: SaveClip(_config.ShortClipSeconds); break;
            case TrayCommand.Screenshot: TakeScreenshot(); break;
            case TrayCommand.Session: ToggleSession(); break;
            case TrayCommand.MicMute: ToggleMicrophone(); break;
            case TrayCommand.Pause: TogglePause(); break;
            case TrayCommand.Bookmark: MarkSession(); break;
            case TrayCommand.CopyLast: CopyLastClip(); break;
            case TrayCommand.RegionScreenshot: TakeRegionScreenshot(); break;
        }
    }

    // While the settings page waits for a new hotkey, a key this app holds would run its action instead of reaching
    // the page. They come back a second after it stops waiting, so a key still down can't run the action it just
    // chose; the same timer notices a library that died while waiting.
    private void OnHotkeyCaptureChanged()
    {
        if (_shuttingDown) return;
        if (Library.LibraryProgram.IsCapturingHotkey()) _hotkey.Pause();
        _hotkeyResume.Stop();
        _hotkeyResume.Start();
    }

    private void ResumeHotkeys()
    {
        if (_shuttingDown || Library.LibraryProgram.IsCapturingHotkey()) return;
        _hotkeyResume.Stop();
        var lost = _hotkey.Resume();
        if (lost.Count == 0) return;
        foreach (var action in lost)
        {
            _hotkeyLabels.Remove(action);
            Register(action, previous: null);
        }
        ApplyTexts();
    }

    // Without a microphone track the mute key stays free for other programs.
    // So do the short clip, pause, bookmark and area screenshot keys, until one is chosen.
    private bool WantsHotkey(HotkeyAction action) => action switch
    {
        HotkeyAction.MicMute => _config.Microphone,
        HotkeyAction.ShortClip => _config.HasShortClipHotkey,
        HotkeyAction.Pause => _config.HasPauseHotkey,
        HotkeyAction.Bookmark => _config.HasBookmarkHotkey,
        HotkeyAction.RegionScreenshot => _config.RegionScreenshotHotkey.Length > 0,
        HotkeyAction.Library => _config.LibraryHotkey.Length > 0,
        _ => true,
    };

    // Клавиша галереи стоит отдельно от списка Hotkeys: в нём пустая клавиша области пропускается и сдвинула бы номер.
    private static string? GestureOf(GhostclipConfig config, HotkeyAction action) =>
        action == HotkeyAction.Library ? config.LibraryHotkey : config.Hotkeys.ElementAtOrDefault((int)action);

    private void RetryHotkeys()
    {
        if (_shuttingDown || Library.LibraryProgram.IsCapturingHotkey()) return;
        var taken = false;
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            if (!WantsHotkey(action) || _hotkeyLabels.ContainsKey(action)) continue;
            var gesture = GestureOf(_config, action)!;
            if (!_hotkey.TryRegister(action, gesture, out _)) continue;
            _hotkeyLabels[action] = KeyLabels.Describe(gesture);
            _log.Information("Hotkey {Gesture} is free now and registered", gesture);
            taken = true;
        }
        if (taken) ApplyTexts();
    }

    private void Register(HotkeyAction action, GhostclipConfig? previous)
    {
        if (!WantsHotkey(action)) return;
        var gesture = GestureOf(_config, action)!;
        var old = previous is null ? null : GestureOf(previous, action);
        if (_hotkey.TryRegister(action, gesture, out var error))
        {
            _hotkeyLabels[action] = KeyLabels.Describe(gesture);
        }
        else if (old is not null && old != gesture && _hotkey.TryRegister(action, old, out _))
        {
            _hotkeyLabels[action] = KeyLabels.Describe(old);
            Notify(L("Hotkey not changed", "Hotkey não alterada", "Tecla no cambiada", "Горячая клавиша не изменена"),
                L($"{error} Still using {_hotkeyLabels[action]}. Pick another one in Settings.",
                    $"{error} Continua valendo {_hotkeyLabels[action]}. Escolha outra em Configurações.", $"{error} Sigue vigente {_hotkeyLabels[action]}. Elige otra en Configuración.", $"{error} Пока действует {_hotkeyLabels[action]}. Выберите другую клавишу в настройках."), ToolTipIcon.Warning);
        }
        else
        {
            Notify(L("Hotkey not available", "Hotkey indisponível", "Tecla no disponible", "Клавиша занята"),
                L($"{error} Pick another one in Settings.", $"{error} Escolha outra em Configurações.", $"{error} Elige otra en Configuración.", $"{error} Когда клавиша освободится, она заработает. Можно выбрать другую в настройках."), ToolTipIcon.Warning);
        }
    }

    // "Save clip (Alt+F10)", or without the key when none is registered.
    private string WithHotkey(HotkeyAction action, string text) =>
        _hotkeyLabels.TryGetValue(action, out var label) ? $"{text} ({label})" : text;

    // Every text the tray shows; again whenever the language changes, and every second of a session.
    private void ApplyTexts()
    {
        _saveItem.Text = WithHotkey(HotkeyAction.SaveClip, L("Save clip", "Salvar clipe", "Guardar clip", $"Сохранить последние {Length()}"));
        _shortClipItem.Text = WithHotkey(HotkeyAction.ShortClip, L($"Save last {_config.ShortClipSeconds} s", $"Salvar últimos {_config.ShortClipSeconds} s", $"Guardar últimos {_config.ShortClipSeconds} s", $"Сохранить последние {_config.ShortClipSeconds} с"));
        _shortClipItem.Visible = _config.HasShortClipHotkey;
        _screenshotItem.Text = WithHotkey(HotkeyAction.Screenshot, L("Take screenshot", "Tirar print", "Hacer captura", "Скриншот всего экрана"));
        _regionItem.Text = WithHotkey(HotkeyAction.RegionScreenshot, L("Screenshot of a window or area", "Print de janela ou área", "Captura de ventana o zona", "Скриншот окна или области"));
        _sessionItem.Text = _session.Running
            ? WithHotkey(HotkeyAction.Session, L($"Stop session recording · {Clock(_session.Elapsed)}", $"Parar gravação da sessão · {Clock(_session.Elapsed)}", $"Detener grabación de la sesión · {Clock(_session.Elapsed)}", $"Остановить запись сеанса · {Clock(_session.Elapsed)}"))
            : WithHotkey(HotkeyAction.Session, L("Record session", "Gravar sessão", "Grabar sesión", "Начать запись сеанса"));
        _micItem.Text = _micMuted
            ? WithHotkey(HotkeyAction.MicMute, L("Unmute microphone", "Desmutar microfone", "Activar micrófono", "Включить микрофон"))
            : WithHotkey(HotkeyAction.MicMute, L("Mute microphone", "Mutar microfone", "Silenciar micrófono", "Выключить микрофон"));
        _micItem.Enabled = _config.Microphone;
        _pauseItem.Text = _paused
            ? WithHotkey(HotkeyAction.Pause, L("Resume recording", "Retomar gravação", "Reanudar grabación", "Продолжить запись"))
            : WithHotkey(HotkeyAction.Pause, L("Pause recording", "Pausar gravação", "Pausar grabación", "Пауза (стереть повтор)"));
        _updateItem.Text = _updating
            ? L("Downloading update…", "Baixando atualização…", "Descargando actualización…", "Загрузка обновления…")
            : L($"Update to {_update?.Version}", $"Atualizar para {_update?.Version}", $"Actualizar a {_update?.Version}", $"Обновить до {_update?.Version}");
        _copyLastItem.Text = L("Copy last clip", "Copiar último clipe", "Copiar último clip", "Скопировать последний клип");
        _libraryItem.Text = WithHotkey(HotkeyAction.Library, L("Open library", "Abrir biblioteca", "Abrir biblioteca", "Открыть галерею"));
        _clipsFolderItem.Text = L("Open clips folder", "Abrir pasta de clipes", "Abrir carpeta de clips", "Открыть папку с клипами");
        _settingsItem.Text = L("Settings...", "Configurações...", "Configuración...", "Настройки...");
        _logsItem.Text = L("Open logs folder", "Abrir pasta de logs", "Abrir carpeta de registros", "Открыть папку логов");
        _exitItem.Text = L("Exit", "Sair", "Salir", "Выход");
        UpdateIconText();
        UpdateStatusItem();
        _lengthItem.Text = L("Replay length", "Duração do replay", "Duración de la repetición", $"Длина повтора: {Length(_config.ClipSeconds)}");
        foreach (ToolStripMenuItem item in _lengthItem.DropDownItems)
        {
            item.Text = Length((int)item.Tag!);
            item.Checked = _config.ClipSeconds == (int)item.Tag!;
        }
        _badgeItem.Text = L("Corner badge", "Ícone no canto", "Icono en la esquina", "Значок в углу экрана");
        _badgeItem.Checked = _config.ShowIndicator;
        _borderItem.Text = L("Recording border", "Borda ao gravar", "Borde al grabar", "Рамка при записи и скриншоте");
        _borderItem.Checked = _config.ShowRecordingBorder;
        UpdateIndicators();
    }

    // Пишем в config.json: программа сама заметит изменение файла и применит его.
    private void ChangeConfig(Func<GhostclipConfig, GhostclipConfig> change)
    {
        try
        {
            ConfigStore.Save(_paths.ConfigFile, change(_config).Normalize());
            ReloadConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning("Could not save the settings: {Error}", ex.Message);
        }
    }

    private static string Length(int seconds) => seconds >= 60 && seconds % 60 == 0 ? L($"{seconds / 60} min", $"{seconds / 60} min", $"{seconds / 60} min", $"{seconds / 60} мин") : L($"{seconds} s", $"{seconds} s", $"{seconds} s", $"{seconds} с");

    private string Length() => Length(_config.ClipSecondsFor(_gamePid != 0 ? _game : null));

    // Рамка и значок: человек их видит, а в видео и на скриншотах их нет.
    private void UpdateIndicators()
    {
        if (_shuttingDown) return;
        var recorder = !Paused && _status.State == WorkerState.Recording;
        var session = recorder && _session.Running;
        string? device = null;
        try
        {
            device = Ghostclip.Native.Displays.Handle(_config.Monitor).Device;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            _log.Debug("Could not look up the monitor: {Error}", ex.Message);
        }
        // Звук пишет именно рекордер: без микрофона в настройках или без самого устройства дорожки нет.
        // Клавиша и профиль игры глушат её сразу, не дожидаясь следующего отчёта рекордера.
        var microphone = (_status.Microphone || _status.MicrophoneMuted)
            && !_config.MicrophoneMutedFor(_gamePid != 0 ? _game : null, _micMuted);
        _indicators.Update(device, _config.ShowIndicator, _config.ShowRecordingBorder, recorder, session, microphone);
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => _ui.Post(_ => UpdateIndicators(), null);

    // Окно или область: сначала выбор на замороженной картинке, потом файл и буфер обмена.
    private void TakeRegionScreenshot()
    {
        CheckPrivateAppNow();
        if (Paused)
        {
            Notify(L("Screenshot not saved", "Print não salvo", "Captura no guardada", "Скриншот не сохранён"), L("Recording is paused.", "A gravação está pausada.", "La grabación está en pausa.", "Запись на паузе."), ToolTipIcon.Warning);
            return;
        }
        var game = CurrentGame();
        RegionShot.Start(picture =>
        {
            if (picture is null || _shuttingDown) return;
            using (picture)
            {
                try
                {
                    var path = _screenshots.SavePicture(game, picture);
                    _lastClip = path;
                    var copied = false;
                    try
                    {
                        Clipboard.SetImage(picture);
                        copied = true;
                    }
                    catch (System.Runtime.InteropServices.ExternalException ex)
                    {
                        _log.Warning("Could not copy the picture: {Error}", ex.Message);
                    }
                    if (_config.ConfirmationSound) _sound.Play();
                    _indicators.Flash();
                    _storage.Enforce();
                    Notify(copied
                        ? L("Screenshot saved", "Print salvo", "Captura guardada", "Скриншот сохранён и скопирован")
                        : L("Screenshot saved", "Print salvo", "Captura guardada", "Скриншот сохранён"), Path.GetFileName(path), ToolTipIcon.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
                {
                    _log.Warning("Screenshot failed: {Error}", ex.Message);
                    Notify(L("Screenshot not saved", "Print não salvo", "Captura no guardada", "Скриншот не сохранён"), ex.Message, ToolTipIcon.Warning);
                }
            }
        });
    }

    // Game-only audio follows the game, not whatever is in front: alt-tabbing to
    // Discord or a browser must not start recording their audio. A program counts
    // as the game when it runs fullscreen or borderless, or has a profile.
    private void ApplyAutostart()
    {
        try
        {
            Autostart.Apply(_config.StartWithWindows, Environment.ProcessPath!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            _log.Warning("Could not update Start with Windows: {Error}", ex.Message);
        }
    }

    private async Task CheckForUpdateAsync(bool announceNew = true)
    {
        try
        {
            var current = typeof(Program).Assembly.GetName().Version!;
            var update = await _updates.CheckAsync(current, _stopUpdates.Token);
            if (_shuttingDown || update is null || _updating) return;
            var announce = _update?.Version != update.Version;
            _update = update;
            _updateItem.Visible = true;
            ApplyTexts();
            PublishStatus(_status);
            if (announce && announceNew)
                Notify(L("Update available", "Atualização disponível", "Actualización disponible", "Доступно обновление"),
                    L($"Install ClipRecorder {update.Version} from the tray menu or gallery.",
                        $"Instale o ClipRecorder {update.Version} pelo menu da bandeja ou pela galeria.",
                        $"Instala ClipRecorder {update.Version} desde la bandeja o la galería.",
                        $"Установить ClipRecorder {update.Version} можно через меню в трее или галерею."), ToolTipIcon.Info);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            _log.Information("Update check failed: {Error}", ex.Message);
        }
    }

    private bool RecordingBlocksUpdate()
    {
        if (!_session.Running) return false;
        Notify(L("Update paused", "Atualização pausada", "Actualización en pausa", "Обновление отложено"),
            L("Stop the session recording first.", "Pare a gravação da sessão primeiro.",
                "Detén primero la grabación de la sesión.", "Сначала остановите запись сеанса."), ToolTipIcon.Warning);
        return true;
    }

    private void SetUpdating(bool busy)
    {
        _updating = busy;
        _updateItem.Enabled = !busy;
        ApplyTexts();
        PublishStatus(_status);
    }

    private async void InstallUpdate()
    {
        if (_shuttingDown || _updating || RecordingBlocksUpdate()) return;
        // Кнопка в настройках могла найти версию раньше трея или новее той, что он знает.
        await CheckForUpdateAsync(announceNew: false);
        if (_shuttingDown || _updating || _update is not { } update) return;
        SetUpdating(true);
        var path = Path.Combine(Path.GetTempPath(), $"ClipRecorder_Setup_{Guid.NewGuid():N}.exe");
        var started = false;
        try
        {
            using var file = await _updates.DownloadAsync(update, path, _stopUpdates.Token);
            // За время загрузки могла начаться запись, в том числе автоматически.
            if (_shuttingDown || RecordingBlocksUpdate()) return;
            var setup = new ProcessStartInfo(file.Name) { UseShellExecute = false };
            setup.ArgumentList.Add("/SILENT");
            setup.ArgumentList.Add("/SUPPRESSMSGBOXES");
            setup.ArgumentList.Add("/NORESTART");
            setup.ArgumentList.Add("/DIR=" + Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            using var process = Process.Start(setup) ?? throw new InvalidOperationException();
            started = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
            or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or UriFormatException)
        {
            _log.Warning("Update failed: {Error}", ex.Message);
            Notify(L("Update failed", "Falha na atualização", "Error de actualización", "Не удалось обновить ClipRecorder"),
                L("Could not download, verify or start setup. Try again later.",
                    "Falha ao baixar, verificar ou executar o instalador. Tente novamente mais tarde.",
                    "No se pudo descargar, verificar o iniciar el instalador. Inténtalo más tarde.",
                    "Не удалось загрузить, проверить или запустить установщик. Повторите попытку позже."), ToolTipIcon.Warning);
        }
        finally
        {
            if (!started)
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Debug(ex, "Update cleanup failed"); }
                if (!_shuttingDown) SetUpdating(false);
            }
        }
        if (started) Exit();
    }

    // Quicker with programs to pause for: what they show should reach the disk for as short a time as possible.
    private static int ForegroundInterval(GhostclipConfig config) => config.PrivateApps.Count > 0 ? 500 : 2000;

    private void CheckForeground()
    {
        var front = ForegroundGame.Detect();
        var privateApp = _config.PausingApp(_pausedFor, front.Process, front.Game);
        if (privateApp != _pausedFor)
        {
            var before = Paused;
            _pausedFor = privateApp;
            PauseChanged(before, fromKey: false);
        }
        if (front.Game != _foreground)
        {
            _foreground = front.Game;
            _log.Debug("Foreground: {Game} (pid {Pid}, fullscreen {Fullscreen})", front.Game, front.ProcessId, front.Fullscreen);
            UpdateStatusItem();
        }

        var isGame = privateApp is null && front.ProcessId != 0 && (front.Fullscreen || _config.ProfileFor(front.Game) is not null);
        if (isGame && front.ProcessId != _gamePid)
        {
            SetGame(front.Game, front.ProcessId);
        }
        else if (_gamePid != 0 && !isGame && !ForegroundGame.IsRunning(_gamePid))
        {
            SetGame(ClipNaming.FallbackGame, 0);
            // What waited for the game to close.
            _storage.Enforce();
        }

        var canStart = !Paused && _status.State == WorkerState.Recording;
        switch (_autoSession.Next(front.ProcessId, front.Game, _config.AutoSessionFor(front.Game), _session.Running, canStart, ForegroundGame.IsRunning))
        {
            case AutoSessionStep.Start:
                _log.Information("Starting the session of {Game}, as its profile asks", front.Game);
                StartSession(front.Game);
                break;
            case AutoSessionStep.Stop:
                _log.Information("The game closed: stopping its session");
                StopSession();
                break;
        }
    }

    private void SetGame(string game, uint pid)
    {
        _game = game;
        _gamePid = pid;
        _log.Information("Current game: {Game} (pid {Pid})", game, pid);
        _worker.SetForeground(game, pid);
        UpdateStatusItem();
    }

    private void UpdateStatusItem()
    {
        var state = _status.State switch
        {
            WorkerState.Recording => L("Recording", "Gravando", "Grabando", "Повтор пишется"),
            WorkerState.Restarting => L("Restarting", "Reiniciando", "Reiniciando", "Перезапускаю запись"),
            WorkerState.Stopped => L("Not recording", "Sem gravar", "Sin grabar", "Не записывается"),
            WorkerState.Probing => L("Detecting encoder", "Detectando o encoder", "Detectando el encoder", "Подбираю кодировщик"),
            WorkerState.WaitingForDesktop => L("Paused (screen locked)", "Pausado (tela bloqueada)", "Pausado (pantalla bloqueada)", "Жду: экран заблокирован"),
            WorkerState.Paused => L("Paused", "Pausado", "Pausado", "Пауза"),
            _ => L("Starting", "Iniciando", "Iniciando", "Запускаюсь"),
        };
        var audio = _status.AudioRoute is { } route ? L($" · audio: {route}", $" · áudio: {PortugueseRoute(route)}", $" · audio: {SpanishRoute(route)}", $" · звук: {RussianRoute(route)}") : "";
        // What the recorder does, not what the tray asked: a mute that didn't reach it shows as the live mic.
        var mic = (_status.MicrophoneMuted ? L(" · mic muted", " · mic mudo", " · mic silenciado", " · микрофон выключен") : _status.Microphone ? L(" · mic", " · mic", " · mic", " · микрофон") : "") + (_status.Discord ? L(" · discord", " · discord", " · discord", " · Discord") : "");
        var game = _gamePid != 0 ? _game : _foreground;
        var session = _session.Running ? L($"● Session {Clock(_session.Elapsed)} · ", $"● Sessão {Clock(_session.Elapsed)} · ", $"● Sesión {Clock(_session.Elapsed)} · ", $"● Запись сеанса {Clock(_session.Elapsed)} · ") : "";
        _statusItem.Text = $"{session}{state} · {DisplayGame(game)}{audio}{mic}";
    }

    private static string Clock(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    // The worker names the audio route in English, for its log as well.
    private static string DisplayGame(string game) =>
        UiText.Code == "ru" && game == ClipNaming.FallbackGame ? "Рабочий стол" : game;

    private static string RussianRoute(string route) => route switch
    {
        "discord" => "Discord",
        "system" => "система",
        "microphone" => "микрофон",
        "silence" => "без звука",
        "system without discord" => "система без Discord",
        "starting" => "запуск",
        _ when route.StartsWith("game ", StringComparison.Ordinal) => "игра " + route["game ".Length..],
        _ => route,
    };

    private static string SpanishRoute(string route) => route switch
    {
        "microphone" => "micrófono",
        "silence" => "silencio",
        "system without discord" => "sistema sin discord",
        "starting" => "iniciando",
        _ when route.StartsWith("game ", StringComparison.Ordinal) => "juego " + route["game ".Length..],
        _ => route == "system" ? "sistema" : route,
    };

    private static string PortugueseRoute(string route) => route switch
    {
        "system" => "sistema",
        "microphone" => "microfone",
        "silence" => "silêncio",
        "system without discord" => "sistema sem discord",
        "starting" => "iniciando",
        _ when route.StartsWith("game ", StringComparison.Ordinal) => "jogo " + route["game ".Length..],
        _ => route,
    };

    private void UpdateIconText()
    {
        var s = _status;
        var text = s.State switch
        {
            WorkerState.Restarting => L("Ghostclip: restarting the recorder", "Ghostclip: reiniciando o gravador", "Ghostclip: reiniciando el grabador", "Ghostclip: перезапускаю запись"),
            WorkerState.Recording => L($"Ghostclip: recording ({s.Encoder}, {s.Fps:0} fps{(s.Audio ? ", audio" : "")})",
                $"Ghostclip: gravando ({s.Encoder}, {s.Fps:0} fps{(s.Audio ? ", áudio" : "")})", $"Ghostclip: grabando ({s.Encoder}, {s.Fps:0} fps{(s.Audio ? ", audio" : "")})", $"Ghostclip: повтор пишется ({s.Fps:0} кадр/с{(s.Audio ? ", звук" : "")})"),
            WorkerState.Stopped => L("Ghostclip: not recording", "Ghostclip: sem gravar", "Ghostclip: sin grabar", "Ghostclip: не записывается"),
            WorkerState.Probing => L("Ghostclip: detecting the encoder", "Ghostclip: detectando o encoder", "Ghostclip: detectando el encoder", "Ghostclip: подбираю кодировщик"),
            WorkerState.WaitingForDesktop => L("Ghostclip: paused while the screen is locked", "Ghostclip: pausado enquanto a tela está bloqueada", "Ghostclip: en pausa mientras la pantalla está bloqueada", "Ghostclip: жду, экран заблокирован"),
            WorkerState.Paused => L("Ghostclip: paused, not recording", "Ghostclip: pausado, sem gravar", "Ghostclip: en pausa, sin grabar", "Ghostclip: пауза"),
            _ => L("Ghostclip: starting", "Ghostclip: iniciando", "Ghostclip: iniciando", "Ghostclip: запускаюсь"),
        };
        // NotifyIcon.Text is capped at 127 characters.
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    // Named after the game being played, even if the hotkey came from another window.
    private string CurrentGame()
    {
        var front = ForegroundGame.Detect();
        return _gamePid != 0 && !front.Fullscreen && _config.ProfileFor(front.Game) is null ? _game : front.Game;
    }

    // Without a length, the one set for the game.
    private async void SaveClip(int? seconds = null)
    {
        CheckPrivateAppNow();
        if (Paused)
        {
            Notify(L("Clip not saved", "Clipe não salvo", "Clip no guardado", "Клип не сохранён"), L("Recording is paused.", "A gravação está pausada.", "La grabación está en pausa.", "Запись на паузе."), ToolTipIcon.Warning);
            return;
        }
        var game = CurrentGame();
        // During a session the moment is also marked in it; the clip is saved as well.
        if (_session.Running) _session.AddBookmark();
        ClipSnapshot snapshot;
        try
        {
            // Milliseconds with hard links. A drive without them copies, which mustn't hold up the tray and its other keys.
            var recording = _status.State == WorkerState.Recording;
            snapshot = await Task.Run(() => _saver.TakeSnapshot(game, recording, seconds)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.Warning("Save failed: {Error}", ex.Message);
            Notify(L("Clip not saved", "Clipe não salvo", "Clip no guardado", "Клип не сохранён"), ex.Message, ToolTipIcon.Warning);
            return;
        }
        // The clip is safe from here on: confirm right away, the MP4 follows.
        if (_config.ConfirmationSound) _sound.Play();
        // Длинный повтор склеивается десятки секунд: сразу видно, что клавиша принята.
        if (_config.ShowIndicator) _indicators.Notice(L("Saving the clip...", "Salvando o clipe...", "Guardando el clip...", "Сохраняю клип…"));
        _finishing = Task.WhenAll(_finishing, FinishAsync(snapshot, copy: true));
    }

    // Nothing on screen reaches the disk until it is pressed again, for a bank's page or a password. The buffer goes,
    // so there is nothing to save from before it either. Not kept across restarts: Ghostclip always starts recording.
    private void TogglePause()
    {
        var before = Paused;
        _paused = !_paused;
        PauseChanged(before, fromKey: true);
    }

    // A key pressed the moment a listed program comes to the front must not save what it shows.
    private void CheckPrivateAppNow()
    {
        if (_config.PrivateApps.Count > 0) CheckForeground();
    }

    // The key or menu, or a program from Settings > Clips in front: paused while either says so.
    private void PauseChanged(bool before, bool fromKey)
    {
        ApplyTexts();
        if (Paused == before)
        {
            if (fromKey && _pausedFor is { } holding)
            {
                Notify(_paused ? L("Recording stays paused", "A gravação continua pausada", "La grabación sigue en pausa", "Запись остаётся на паузе") : L("Recording still paused", "Gravação continua pausada", "La grabación sigue en pausa", "Запись всё ещё на паузе"),
                    _paused
                        ? L($"Also after {holding} leaves the front, until you press it again.", $"Também depois que {holding} sair da frente, até você apertar de novo.", $"También después de que {holding} deje el primer plano, hasta que la pulses de nuevo.", $"Даже после переключения с {holding} запись возобновится только по повторному нажатию.")
                        : L($"{holding} is in front.", $"{holding} está na frente.", $"{holding} está en primer plano.", $"Сейчас активно окно {holding}."), ToolTipIcon.None);
            }
            return;
        }
        // A session is the buffer kept, and the buffer is about to go: saved as it is. For a listed program it goes on
        // in a new part afterwards, since a moment in a password manager shouldn't end it (see OnStatus).
        if (Paused && _pausedFor is null && _session.Running) StopSession();
        _worker.SetPaused(Paused);
        _log.Information(Paused ? "Recording paused ({App})" : "Recording resumed", _pausedFor ?? "from the tray");
        // A balloon doesn't show over a fullscreen game: the tone says it there, even with the other sounds off.
        (Paused ? _mutedSound : _unmutedSound).Play();
        if (Paused)
        {
            Notify(L("Recording paused", "Gravação pausada", "Grabación en pausa", "Запись на паузе"),
                (_pausedFor is { } app ? L($"{app} is in front. ", $"{app} está na frente. ", $"{app} está en primer plano. ", $"Сейчас активно окно {app}. ") : "") +
                L("The replay buffer is deleted, and nothing is recorded until you resume.", "O buffer de replay é apagado, e nada é gravado até você retomar.", "El búfer de repetición se borra y no se graba nada hasta que reanudes.", "Буфер повтора очищен. Запись продолжится, когда вы снимете паузу."), ToolTipIcon.None);
        }
        else
        {
            Notify(L("Recording resumed", "Gravação retomada", "Grabación reanudada", "Запись возобновлена"), L("Clips start from now.", "Os clipes começam a partir de agora.", "Los clips empiezan desde ahora.", "В клипы попадёт только то, что произойдёт с этого момента."), ToolTipIcon.None);
        }
    }

    // The microphone track records silence until the key is pressed again. Recording goes on: nothing restarts.
    private void ToggleMicrophone()
    {
        if (!_config.Microphone) return;
        _micMuted = !_micMuted;
        _worker.SetMicrophoneMuted(_micMuted);
        _log.Information(_micMuted ? "Microphone muted by the hotkey" : "Microphone unmuted by the hotkey");
        // A balloon doesn't show over a fullscreen game: the tone says it there, even with the other sounds off,
        // since nothing else would tell you whether the microphone records.
        (_micMuted ? _mutedSound : _unmutedSound).Play();
        if (_micMuted)
        {
            Notify(L("Microphone muted", "Microfone mudo", "Micrófono silenciado", "Микрофон выключен"),
                L("Clips record silence on the microphone track until you press it again.", "Os clipes gravam silêncio na faixa do microfone até você apertar de novo.", "Los clips graban silencio en la pista del micrófono hasta que lo pulses de nuevo.", "До повторного нажатия на дорожке микрофона будет тишина."), ToolTipIcon.None);
        }
        else
        {
            var game = CurrentGame();
            if (_config.MicrophoneMutedFor(game, byHotkey: false))
            {
                Notify(L("Microphone still muted", "Microfone continua mudo", "El micrófono sigue silenciado", "Микрофон всё ещё выключен"),
                    L($"{game}'s profile mutes it.", $"O perfil de {game} deixa o microfone mudo.", $"El perfil de {game} lo silencia.", $"Микрофон отключён в профиле игры {game}."), ToolTipIcon.None);
            }
            else
            {
                Notify(L("Microphone unmuted", "Microfone desmutado", "Micrófono activado", "Микрофон включён"),
                    L("The microphone track records again.", "A faixa do microfone volta a gravar.", "La pista del micrófono vuelve a grabar.", "Запись с микрофона возобновлена."), ToolTipIcon.None);
            }
        }
        ApplyTexts();
    }

    private async void TakeScreenshot()
    {
        CheckPrivateAppNow();
        if (Paused)
        {
            Notify(L("Screenshot not saved", "Print não salvo", "Captura no guardada", "Скриншот не сохранён"), L("Recording is paused.", "A gravação está pausada.", "La grabación está en pausa.", "Запись на паузе."), ToolTipIcon.Warning);
            return;
        }
        var game = CurrentGame();
        _indicators.Flash();
        try
        {
            var path = await _screenshots.TakeAsync(game).ConfigureAwait(true);
            if (_config.ConfirmationSound) _sound.Play();
            _lastClip = path;
            _storage.Enforce();
            var copied = CopyIfAsked(path);
            Notify(L("Screenshot saved", "Print salvo", "Captura guardada", "Скриншот сохранён"), copied
                ? L($"{game}. Copied: paste it in Discord.", $"{game}. Copiado: cole no Discord.", $"{game}. Copiada: pégala en Discord.", $"{DisplayGame(game)}. Скопировано. Можно вставить в Discord.")
                : L($"{game}. Click to open it.", $"{game}. Clique para abrir.", $"{game}. Haz clic para abrirla.", $"{DisplayGame(game)}. Нажмите, чтобы открыть."), ToolTipIcon.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.Warning("Screenshot failed: {Error}", ex.Message);
            Notify(L("Screenshot not saved", "Print não salvo", "Captura no guardada", "Скриншот не сохранён"), ex.Message, ToolTipIcon.Warning);
        }
    }

    // The clip key marks the moment and saves a clip too. This only marks it, for cutting clips from the session later.
    private void MarkSession()
    {
        CheckPrivateAppNow();
        if (Paused || !_session.Running)
        {
            Notify(L("Nothing marked", "Nada marcado", "Nada marcado", "Закладка не добавлена"),
                L("Bookmarks go in a session, and none is recording.", "Marcadores vão numa sessão, e nenhuma está gravando.", "Los marcadores van en una sesión, y no hay ninguna grabando.", "Закладки можно ставить только во время записи сеанса."), ToolTipIcon.Warning);
            return;
        }
        _session.AddBookmark();
        if (_config.ConfirmationSound) _sound.Play();
    }

    private void ToggleSession()
    {
        if (_session.Running)
        {
            StopSession();
            return;
        }
        // A session is the buffer kept: there must be a buffer being written.
        if (Paused || _status.State != WorkerState.Recording)
        {
            Notify(L("Session not started", "Sessão não iniciada", "Sesión no iniciada", "Запись не началась"),
                L("Ghostclip isn't recording right now.", "O Ghostclip não está gravando agora.", "Ghostclip no está grabando ahora.", "Сейчас экран не записывается, попробуйте через несколько секунд."), ToolTipIcon.Warning);
            return;
        }
        StartSession(CurrentGame());
    }

    private void StartSession(string game)
    {
        try
        {
            _session.Start(game);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning("Could not start the session: {Error}", ex.Message);
            Notify(L("Session not started", "Sessão não iniciada", "Sesión no iniciada", "Запись не началась"), ex.Message, ToolTipIcon.Warning);
            return;
        }
        if (_config.ConfirmationSound) _sound.Play();
        var stop = _hotkeyLabels.TryGetValue(HotkeyAction.Session, out var s) ? s : L("the tray menu", "o menu da bandeja", "el menú de la bandeja", "меню значка у часов");
        var mark = _hotkeyLabels.TryGetValue(HotkeyAction.SaveClip, out var c) ? c : L("the clip hotkey", "a hotkey de clipe", "la tecla de clip", "горячая клавиша клипа");
        Notify(L("Recording the session", "Gravando a sessão", "Grabando la sesión", "Запись началась"),
            L($"{_session.Game}. {mark} saves a clip and adds a bookmark; {stop} stops.",
                $"{_session.Game}. {mark} salva um clipe e marca o momento; {stop} para.", $"{_session.Game}. {mark} guarda un clip y añade un marcador; {stop} detiene.", $"{DisplayGame(_session.Game)}. Сохранить клип и добавить закладку: {mark}. Остановить запись: {stop}."), ToolTipIcon.None);
        ApplyTexts();
    }

    private void StopSession()
    {
        var earlierParts = _session.SavedParts;
        var snapshot = _session.Stop();
        ApplyTexts();
        if (snapshot is null)
        {
            // Stopped while the recorder was down: the parts before it are saved already.
            if (earlierParts == 0)
            {
                Notify(L("Session not saved", "Sessão não salva", "Sesión no guardada", "Запись не сохранена"), L("Nothing was recorded.", "Nada foi gravado.", "No se grabó nada.", "Ничего не записалось."), ToolTipIcon.Warning);
            }
            return;
        }
        if (_config.ConfirmationSound) _sound.Play();
        _finishing = Task.WhenAll(_finishing, FinishAsync(snapshot, session: true));
    }

    // copy: a clip just saved, which "Copy new clips" puts on the clipboard. One recovered at start isn't.
    private async Task FinishAsync(ClipSnapshot snapshot, bool session = false, bool copy = false)
    {
        try
        {
            var path = await Task.Run(() => _saver.RemuxAsync(snapshot)).ConfigureAwait(true);
            _lastClip = path;
            // The oldest make room for it; the newest is always kept.
            _storage.Enforce();
            if (session)
            {
                Notify(L("Session saved", "Sessão salva", "Sesión guardada", "Запись сохранена"),
                    L($"{snapshot.Game}: {Clock(TimeSpan.FromSeconds(snapshot.Seconds))}, {snapshot.Bookmarks?.Count ?? 0} bookmarks. Click to open it.",
                        $"{snapshot.Game}: {Clock(TimeSpan.FromSeconds(snapshot.Seconds))}, {snapshot.Bookmarks?.Count ?? 0} marcadores. Clique para abrir.", $"{snapshot.Game}: {Clock(TimeSpan.FromSeconds(snapshot.Seconds))}, {snapshot.Bookmarks?.Count ?? 0} marcadores. Haz clic para abrirla.", $"{DisplayGame(snapshot.Game)}: {Clock(TimeSpan.FromSeconds(snapshot.Seconds))}. Закладок: {snapshot.Bookmarks?.Count ?? 0}. Нажмите, чтобы открыть."), ToolTipIcon.None);
                return;
            }
            var copied = copy && CopyIfAsked(path);
            Notify(L("Clip saved", "Clipe salvo", "Clip guardado", "Клип сохранён"), copied
                ? L($"{snapshot.Game}: {snapshot.Seconds:0} s. Copied: paste it in Discord.", $"{snapshot.Game}: {snapshot.Seconds:0} s. Copiado: cole no Discord.", $"{snapshot.Game}: {snapshot.Seconds:0} s. Copiado: pégalo en Discord.", $"{DisplayGame(snapshot.Game)}: {snapshot.Seconds:0} с. Скопировано. Можно вставить в Discord.")
                : L($"{snapshot.Game}: {snapshot.Seconds:0} s. Click to open it.", $"{snapshot.Game}: {snapshot.Seconds:0} s. Clique para abrir.", $"{snapshot.Game}: {snapshot.Seconds:0} s. Haz clic para abrirlo.", $"{DisplayGame(snapshot.Game)}: {snapshot.Seconds:0} с. Нажмите, чтобы открыть."), ToolTipIcon.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.Error("Remux failed: {Error}", ex.Message);
            Notify(L("Clip not saved", "Clipe não salvo", "Clip no guardado", "Клип не сохранён"), ex.Message, ToolTipIcon.Error);
        }
    }

    // Snapshots a previous run took but never turned into MP4s (crash, shutdown).
    private async Task RecoverPendingAsync()
    {
        foreach (var snapshot in _saver.PendingFromEarlierRuns())
        {
            _log.Information("Finishing a clip from an earlier run: {Dir}", snapshot.Dir);
            await FinishAsync(snapshot, session: snapshot.Dir.EndsWith("-session", StringComparison.Ordinal)).ConfigureAwait(true);
        }
        _storage.Enforce();
    }

    private void OnStatus(WorkerStatus status)
    {
        // A status posted just before shutdown arrives after the icon is gone.
        if (_shuttingDown) return;
        var previous = _status;
        _status = status;
        // A session can't join segments across a recorder restart: the part so far is saved, and the
        // session goes on in a new file once recording is back. A restart too quick for a status in
        // between still shows as a new run.
        var wasRecording = previous.State == WorkerState.Recording;
        var recording = status.State == WorkerState.Recording;
        var newRun = wasRecording && recording && previous.RunId is { } before && status.RunId is { } now && before != now;
        if (_session.Running && (newRun || (wasRecording && !recording))
            && _session.RecorderStopped(newRun ? status.RunStart : null) is { } part)
        {
            _ = FinishAsync(part, session: true);
        }
        if (recording && _welcomePending) Welcome();
        if (_session.Running && recording && (newRun || !wasRecording))
        {
            _session.RecorderResumed(status.RunId is null ? null : status.RunStart);
        }
        // Probing again (a settings change) or recording: whatever stopped it is over.
        if (status.State != WorkerState.Stopped) _problem = null;
        var icon = status.State switch
        {
            WorkerState.Recording => TrayIcons.Recording,
            WorkerState.Stopped => TrayIcons.Stopped,
            _ => TrayIcons.Waiting,
        };
        if (_icon.Icon != icon) _icon.Icon = icon;
        UpdateIconText();
        UpdateStatusItem();
        PublishStatus(status);
        UpdateIndicators();
    }

    // After a new install all there is to see is an icon in the tray. Said once recording has really started: if it
    // can't, the message about that is the one to read.
    private void Welcome()
    {
        _welcomePending = false;
        var key = _hotkeyLabels.TryGetValue(HotkeyAction.SaveClip, out var label) ? label : L("the tray menu", "o menu da bandeja", "el menú de la bandeja", "меню значка у часов");
        Notify(L("Ghostclip is recording", "O Ghostclip está gravando", "Ghostclip está grabando", "Повтор работает"),
            L($"Press {key} to save the last {_config.ClipSeconds} s. Double-click this icon for your clips and settings.",
                $"Aperte {key} para salvar os últimos {_config.ClipSeconds} s. Dê dois cliques neste ícone para ver os clipes e as configurações.", $"Pulsa {key} para guardar los últimos {_config.ClipSeconds} s. Haz doble clic en este ícono para ver tus clips y la configuración.",
                $"{key} сохранит последние {Length()}. Дважды щёлкните по значку у часов, чтобы открыть галерею и настройки."), ToolTipIcon.None);
    }

    // Saving says so when a clip doesn't fit, but by then the moment has happened: this says it before.
    private void CheckDiskSpace()
    {
        var threshold = LowDiskWatch.Threshold(_config);
        foreach (var folder in new[] { _paths.BufferDirFor(_config), _config.ResolvedClipsFolder })
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(folder));
                if (string.IsNullOrEmpty(root)) continue;
                var drive = new DriveInfo(root);
                if (drive.IsReady && _session.Running && drive.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                {
                    _log.Warning("Drive {Drive} is out of space: stopping the recording", root);
                    StopSession();
                    Notify(L("Recording stopped", "Gravação parada", "Grabación detenida", "Запись остановлена"),
                        L($"Drive {root} has less than 2 GB free.", $"O disco {root} tem menos de 2 GB livres.", $"El disco {root} tiene menos de 2 GB libres.", $"На диске {root} осталось меньше 2 ГБ."), ToolTipIcon.Warning);
                }
                if (!drive.IsReady || !_lowDisk.ShouldWarn(root, drive.AvailableFreeSpace, threshold)) continue;
                var gb = drive.AvailableFreeSpace / 1024.0 / 1024 / 1024;
                _log.Warning("Drive {Drive} has {Gb:0.0} GB free", root, gb);
                // Nobody asked for this session just now, and a game left open overnight shouldn't fill the drive.
                if (_autoSession.Started && _session.Running) StopSession();
                Notify(L($"Drive {root} is almost full", $"O disco {root} está quase cheio", $"El disco {root} está casi lleno", $"Диск {root} почти заполнен"),
                    L($"{gb:0.0} GB free. When it fills up, Ghostclip can't record or save clips. A space limit in Settings can make room by itself.",
                        $"{gb:0.0} GB livres. Quando encher, o Ghostclip não consegue gravar nem salvar clipes. Um limite de espaço em Configurações pode abrir espaço sozinho.", $"{gb:0.0} GB libres. Cuando se llene, Ghostclip no podrá grabar ni guardar clips. Un límite de espacio en Configuración puede liberar espacio solo.", $"Свободно {gb:0.0} ГБ. Когда место закончится, Ghostclip не сможет записывать и сохранять клипы. Задайте лимит в настройках для автоматической очистки."), ToolTipIcon.Warning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // A network folder has no drive to ask, and one unplugged says so elsewhere.
                _log.Debug("Could not check the free space for {Folder}: {Error}", folder, ex.Message);
            }
        }
    }

    // После смены языка ещё может прийти сообщение от старого процесса записи.
    private static string Explain(string message)
    {
        if (message.Contains("No hardware encoder", StringComparison.Ordinal))
        {
            return L(message, message, message, "Кодировщик видеокарты недоступен. Если повторные попытки не помогут, обновите драйвер видеокарты.");
        }
        if (message.Contains("FFmpeg was not found", StringComparison.Ordinal))
        {
            return L(message, message, message, "Не найден FFmpeg (движок записи). Пробую снова. Запустите install.bat ещё раз.");
        }
        return message;
    }

    private void OnWorkerError(string message, bool fatal)
    {
        if (fatal)
        {
            _problem = message;
            PublishStatus(_status);
            Notify(L("Ghostclip is not recording", "O Ghostclip não está gravando", "Ghostclip no está grabando", "Экран не записывается"), Explain(message), ToolTipIcon.Error);
            return;
        }
        // Restarts can come in bursts (monitor unplugged): one balloon a minute.
        if (DateTime.UtcNow - _lastWarningUtc < TimeSpan.FromMinutes(1)) return;
        _lastWarningUtc = DateTime.UtcNow;
        Notify(L("Recording interrupted", "Gravação interrompida", "Grabación interrumpida", "Запись сбоит"),
            L("Ghostclip is restarting the recorder. The buffer is kept.", "O Ghostclip está reiniciando o gravador. O buffer foi mantido.", "Ghostclip está reiniciando el grabador. El búfer se conservó.", "Перезапускаю и пробую другой способ. Уже записанное сохранено."), ToolTipIcon.Warning);
    }

    // The worker restarts recording only when the capture settings changed (GhostclipConfig.SameCaptureAs).
    private void ApplyConfig(GhostclipConfig config)
    {
        var previous = _config;
        // The recorder is about to start over in another format, and a session's segments must all join: save it as it is.
        if (_session.Running && !config.SameCaptureAs(previous))
        {
            _log.Information("Capture settings changed; ending the session");
            StopSession();
        }
        _config = config;
        _foregroundTimer.Interval = ForegroundInterval(config);
        RememberBufferFolder();
        _level.MinimumLevel = Program.ToSerilog(config.LogLevel);
        UiText.Use(config.Language);
        // Turning the microphone off lets the mute key go, and on again starts unmuted.
        if (!config.Microphone && _micMuted)
        {
            _micMuted = false;
            _worker.SetMicrophoneMuted(false);
        }
        // Each redoes the menu's texts, in the language just set.
        if (!config.Hotkeys.SequenceEqual(previous.Hotkeys)) RegisterHotkeys(previous);
        else if (config.Microphone != previous.Microphone) RegisterMuteHotkey();
        else ApplyTexts();
        ApplyAutostart();
        _worker.UpdateConfig(config);
        // A new or lower limit, or a different clips folder: applied now, not at the next save.
        if (config.StorageLimitGB != previous.StorageLimitGB || config.MaxClipAgeDays != previous.MaxClipAgeDays || config.ResolvedClipsFolder != previous.ResolvedClipsFolder) _storage.Enforce();
        _log.Information("Settings applied");
    }

    private void RememberBufferFolder()
    {
        try
        {
            _paths.RememberBufferFolder(_config.BufferFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning("Could not note the buffer folder: {Error}", ex.Message);
        }
    }

    // The worker clears a folder it moves away from, but not one it wasn't running for, or whose drive was gone.
    // Before the worker starts, so nothing is writing. A folder with clips still to save stays until they are.
    private void ClearOldBuffers()
    {
        var current = _paths.BufferDirFor(_config);
        foreach (var dir in _paths.KnownBufferFolders().Select(GhostclipPaths.BufferDirIn).Append(_paths.BufferDir))
        {
            if (string.Equals(dir, current, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                foreach (var segment in SegmentRing.Scan(dir)) File.Delete(segment.Path);
                foreach (var session in AudioSync.Scan(dir)) AudioSync.Delete(dir, session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Debug("Could not clear the old buffer in {Dir}: {Error}", dir, ex.Message);
            }
        }
    }

    // "Copy new clips": the file on the clipboard, when people turned it on. Another program holding the clipboard
    // leaves the save as it is, and the notification says so by not saying it was copied.
    private bool CopyIfAsked(string path)
    {
        if (!_config.CopyNewClips) return false;
        try
        {
            Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            _log.Warning("Could not copy {Path}: {Error}", path, ex.Message);
            return false;
        }
    }

    // The newest save on the clipboard, to paste in Discord or a chat without opening the library. One still
    // being made is waited for; a copy made from a clip later, or a screenshot, isn't a save.
    private async void CopyLastClip()
    {
        try
        {
            await _finishing.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Said already, by the save that failed: the newest clip on disk is still worth copying.
            _log.Debug("A save before the copy failed: {Error}", ex.Message);
        }
        var root = _config.ResolvedClipsFolder;
        ClipEntry? last;
        try
        {
            last = await Task.Run(() => ClipLibrary.LastClip(ClipLibrary.Scan(root))).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning("Could not look for the last clip in {Root}: {Error}", root, ex.Message);
            last = null;
        }
        if (_shuttingDown) return;
        if (last is null)
        {
            Notify(L("No clip to copy", "Nenhum clipe para copiar", "Ningún clip para copiar", "Нет клипа для копирования"),
                L("Save one first.", "Salve um primeiro.", "Guarda uno primero.", "Сначала сохраните клип."), ToolTipIcon.Warning);
            return;
        }
        try
        {
            Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { last.Path });
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            // Another program holding the clipboard.
            _log.Warning("Could not copy {Path}: {Error}", last.Path, ex.Message);
            Notify(L("Clip not copied", "Clipe não copiado", "Clip no copiado", "Клип не скопирован"), ex.Message, ToolTipIcon.Warning);
            return;
        }
        _lastClip = last.Path;
        Notify(L("Clip copied", "Clipe copiado", "Clip copiado", "Клип скопирован"),
            L($"{last.Game}, {last.SavedLocal:HH:mm}. Paste it in Discord.", $"{last.Game}, {last.SavedLocal:HH:mm}. Cole no Discord.", $"{last.Game}, {last.SavedLocal:HH:mm}. Pégalo en Discord.", $"{DisplayGame(last.Game)}, {last.SavedLocal:HH:mm}. Можно вставить в Discord."), ToolTipIcon.None);
    }

    private void Notify(string title, string text, ToolTipIcon icon)
    {
        if (_shuttingDown) return;
        if (icon == ToolTipIcon.None && _config.ShowIndicator) _indicators.Notice(title);
        else _icon.ShowBalloonTip(4000, title, text, icon);
    }

    // The library is its own process: nothing of it stays in the tray once its window closes.
    private void OpenLibrary(string? clip = null, bool settings = false)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        info.ArgumentList.Add("--library");
        if (settings) info.ArgumentList.Add(Library.LibraryProgram.SettingsArgument);
        else if (clip is not null) info.ArgumentList.Add(clip);
        try
        {
            using var _ = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _log.Warning("Could not open the library: {Error}", ex.Message);
        }
    }

    private static void OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void Exit()
    {
        try
        {
            Shutdown();
        }
        finally
        {
            ExitThread();
        }
    }

    private void OnSessionEnded(object? sender, Microsoft.Win32.SessionEndedEventArgs e) => Exit();

    private void Shutdown()
    {
        _shuttingDown = true;
        Microsoft.Win32.SystemEvents.SessionEnded -= OnSessionEnded;
        _icon.Visible = false;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _indicators.Dispose();
        // A session left in Pending is finished into an MP4 on the next start, like any interrupted save.
        _session.Stop();
        _session.Dispose();
        _hotkey.Dispose();
        _foregroundTimer.Dispose();
        _diskTimer.Dispose();
        _hotkeyRetry.Dispose();
        _updateTimer.Dispose();
        _stopUpdates.Cancel();
        _updates.Dispose();
        _stopUpdates.Dispose();
        foreach (var (request, wait) in _commands)
        {
            wait.Unregister(null);
            request.Dispose();
        }
        _exitRequestWait.Unregister(null);
        _exitRequest.Dispose();
        _updateRequestWait.Unregister(null);
        _updateRequest.Dispose();
        _hotkeyCaptureWait.Unregister(null);
        _hotkeyCapture.Dispose();
        _hotkeyResume.Dispose();
        _configWatcher.Dispose();
        _configReload.Dispose();
        StatusFile.Delete(_paths.StatusFile);
        // Give the worker a moment to close its last segment cleanly.
        Task.Run(async () => await _worker.DisposeAsync().ConfigureAwait(false)).Wait(TimeSpan.FromSeconds(8));
        _sound.Dispose();
        _mutedSound.Dispose();
        _unmutedSound.Dispose();
        _icon.Dispose();
    }
}
