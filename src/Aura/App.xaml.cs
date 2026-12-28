using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using H.NotifyIcon;
using Vortice.MediaFoundation;
using Aura.Core.Engine;
using Aura.PluginSdk;
using Aura.Core.Hardware;
using Aura.Core.Hotkeys;
using Aura.Core.Interop;
using Aura.Core.Logging;
using Aura.Core.Notifications;
using Aura.Core.Settings;
using Aura.Core.Storage;
using Aura.Core.SystemIntegration;

namespace Aura;

/// <summary>Сервисы приложения одним статическим контейнером.</summary>
public static class Services
{
    internal static Core.Plugins.PluginHost Plugins { get; } = new();
    public static SettingsManager Settings { get; } = new();
    public static StorageManager Storage { get; private set; } = null!;
    public static ReplayEngine Engine { get; private set; } = null!;
    public static HotkeyService Hotkeys { get; private set; } = null!;
    public static NotificationService Notifications { get; private set; } = null!;
    public static UpdateService Updates { get; } = new();
    public static NvidiaDriverService Nvidia { get; } = new();
    public static DriverWatch DriverWatch { get; private set; } = null!;

    /// <summary>Блокировка сеанса, погасший экран и сон: на это время повтор молчит.</summary>
    public static SystemActivityWatcher Activity { get; private set; } = null!;
    public static UiDispatcher Ui { get; private set; } = null!;

    public static void Init()
    {
        Ui = new UiDispatcher(Application.Current.Dispatcher);
        Storage = new StorageManager(Settings);
        Engine = new ReplayEngine(Settings, Storage);
        Hotkeys = new HotkeyService(Settings);
        Notifications = new NotificationService(Settings, Ui);
        DriverWatch = new DriverWatch(Settings, Nvidia);
        Activity = new SystemActivityWatcher(
            Engine.SuspendForSystem,
            Engine.ResumeAfterSystem,
            Engine.RebuildAfterDisplayChange);
        Activity.SessionUnlocked += Engine.NotifySessionUnlocked;
    }
}

public partial class App : Application
{
    private const string InstanceMutexName = @"Global\Aura.SingleInstance";
    private const string ShowWindowEventName = @"Global\Aura.ShowWindow";
    private const string QuitEventName = @"Global\Aura.Quit";

    private static Mutex? _singleInstance;
    private static EventWaitHandle? _showWindowSignal;
    private static bool _devInstance;
    private static readonly CancellationTokenSource _autostartCts = new();
    private static readonly DesktopWakeSignal _autostartWake = new();
    private MainWindow? _main;
    private TaskbarIcon? _tray;
    private MenuItem? _trayToggle, _traySave;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Даже ошибочный запуск файлового теста должен завершиться до единственного
        // экземпляра, настроек, автозапуска экрана/микрофона и проверки обновлений.
        if (e.Args.Contains(Core.Diagnostics.EncodeFileInput.Switch))
        {
            Environment.Exit(Core.Diagnostics.EncodeFileSelfTest.RunCommand(e.Args));
            return;
        }

        // --dump PID ФАЙЛ: помощник, пишет дамп зависшей Aura и выходит (см. StallDump)
        int dumpArg = Array.IndexOf(e.Args, "--dump");
        if (dumpArg >= 0 && dumpArg + 2 < e.Args.Length && int.TryParse(e.Args[dumpArg + 1], out int dumpPid))
        {
            Environment.Exit(Core.Diagnostics.StallDump.Write(dumpPid, e.Args[dumpArg + 2]));
            return;
        }

        // --capture-host SESSION: дочерний процесс изолированного захвата экрана.
        // Ветка стоит до mutex, Services, трея и настроек: это не вторая Aura, а
        // рабочий процесс одного источника кадров (см. RemoteDesktopDuplicationSource).
        int captureHostArg = Array.IndexOf(e.Args, "--capture-host");
        if (captureHostArg >= 0 && captureHostArg + 1 < e.Args.Length)
        {
            Environment.Exit(Core.Capture.Host.CaptureHostServer.Run(e.Args[captureHostArg + 1]));
            return;
        }

        // Одна копия: вторая не умирает молча, а просит первую показать окно.
        // --dev поднимает отдельную копию рядом с рабочей (проверка вёрстки).
        bool dev = _devInstance = e.Args.Contains("--dev");
        // --quit: попросить работающую копию выйти штатно (закрыть NVENC и запись).
        // Убийство процесса с живой сессией NVENC роняло видеокарту вместе с игрой.
        bool quit = e.Args.Contains("--quit");
        bool isNew;
        _singleInstance = dev ? new Mutex(true, InstanceMutexName + ".dev", out isNew) :
            AppSignals.CreateMutex(InstanceMutexName, out isNew);
        if (!isNew || quit)
        {
            try
            {
                string name = quit ? (dev ? QuitEventName + ".dev" : QuitEventName) : ShowWindowEventName;
                if ((quit || !dev) && !isNew && EventWaitHandle.TryOpenExisting(name, out var signal))
                    using (signal) signal.Set();
            }
            catch { }
            Environment.Exit(0);
            return;
        }

        // --dev --capture wgc|dda: источник захвата для проверки. Переменная окружения
        // INSTANTREPLAY_CAPTURE до копии с правами администратора не доходит.
        int captureArg = Array.IndexOf(e.Args, "--capture");
        if (dev && captureArg >= 0 && captureArg + 1 < e.Args.Length)
            Environment.SetEnvironmentVariable("INSTANTREPLAY_CAPTURE", e.Args[captureArg + 1]);

        // --dev --force-mft: кодировать через MFT (проверка запасного пути)
        if (dev && e.Args.Contains("--force-mft")) Core.Encoding.VideoEncoder.DirectNvencDisabled = true;
        // --dev --nvenc-host: NVENC в отдельном процессе-хосте (старый путь, для проверок)
        if (dev && e.Args.Contains("--nvenc-host")) Environment.SetEnvironmentVariable("AURA_NVENC_HOST", "1");

        // Копия --dev пишет в свой файл: она работает рядом с обычной, а лог открыт
        // на общий доступ — в один файл две копии писали бы вперемешку.
        Log.Init(fileSuffix: dev ? "-dev" : "");

        // Ловим падения ВСЕХ потоков, а не только интерфейсного. Конвейер записи
        // живёт в своих потоках (события MFT, питатель, пейсер, писатель файла), и
        // необработанное исключение в любом из них убивает процесс мгновенно — без
        // единой строки в логе, потому что обычные записи уходят через фоновую
        // очередь и не успевают дойти до диска. Отсюда были «молчаливые» падения.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Fatal("App", $"Исключение в потоке интерфейса: {args.Exception}");
            args.Handled = true; // интерфейс переживёт, движок продолжит писать
            // ...но человек должен об этом узнать. Гасить всё молча означало «кнопка
            // нажимается и ничего не делает»: пользователь считает, что приложение
            // сломалось, и не догадывается заглянуть в лог. Показываем не чаще раза
            // в полминуты, иначе повторяющаяся ошибка завалит экран уведомлениями.
            ReportUiFailure(args.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal("App", $"Необработанное исключение{(args.IsTerminating ? " (процесс завершается)" : "")}: " +
                             $"{args.ExceptionObject}");

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Fatal("App", $"Исключение в фоновой задаче: {args.Exception}");
            args.SetObserved();
        };
        // timeBeginPeriod(1) на весь процесс больше не нужен: потоки, которым важна
        // точность (пейсер энкодера, захват DDA, микшер звука), ждут на собственном
        // высокоточном таймере (Core/Interop/PreciseTimer.cs). Глобальный 1-мс тик
        // держал систему в режиме повышенного энергопотребления даже тогда, когда
        // повтор выключен и приложение просто лежит в трее.
        RaiseGpuPriority();

        Services.Settings.Load();
        // Отладочная копия со своей папкой данных пишет только туда же. Если её
        // settings.json пропал, настройки по умолчанию указали бы на настоящую
        // папку записей человека, и тестовые ролики смешались бы с его клипами.
        if (e.Args.Contains("--dev") && e.Args.Contains("--data-dir"))
        {
            string sandbox = Path.Combine(SettingsManager.Dir, "out");
            var current = Services.Settings.Current;
            if (!current.SaveRootPath.StartsWith(SettingsManager.Dir, StringComparison.OrdinalIgnoreCase) ||
                !current.ScreenshotFolder.StartsWith(SettingsManager.Dir, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(sandbox);
                current.SaveRootPath = sandbox;
                current.ScreenshotFolder = sandbox;
                current.AutoStartReplayBuffer = false;
                Log.Info("App", $"Отладочная копия: записи только в {sandbox}");
            }
        }
        Loc.Lang = Services.Settings.Current.Language;
        // --theme dark|deep|light|system — примерить тему, не трогая настройки.
        // Рядом с --page и --dev: примерка оформления не должна переписывать
        // settings.json пользователя.
        var theme = ThemeArg(e.Args) ?? Services.Settings.Current.Theme;
        ApplyTheme(theme);

        MediaFactory.MFStartup(); // Media Foundation — один раз на процесс
        // Файл буфера на диске удаляет сама система при закрытии, но после отказа
        // питания он может остаться — убираем хвосты прошлых запусков.
        Core.Buffering.ReplayVideoBuffer.DiskDirectory = Path.Combine(SettingsManager.Dir, "ReplayBuffer");
        _ = Task.Run(() => Core.Buffering.FileArenaStorage.CleanupStale(Core.Buffering.ReplayVideoBuffer.DiskDirectory));

        Services.Init();
        Views.ClipCommands.Register();
        WireEvents();
        Views.ReplayFilmstrip.Start();
        GuardCodec();

        // Отладочная копия автозапуск не трогает: раньше каждый запуск с --dev
        // переписывал задачу Планировщика на свой путь, и после перезагрузки
        // стартовала копия из папки сборки вместо установленной Aura.
        if (!dev && StartupManager.Reconcile(Services.Settings.Current.AutoStartWithWindows) &&
            !Services.Settings.Current.StartMinimizedToTray)
            Services.Settings.Update(s => s.StartMinimizedToTray = true, "app");
        // Снимок вёрстки и самопроверка идут рядом с настоящей Aura: перехватывать
        // её сочетания клавиш им нельзя.
        bool headless = e.Args.Contains("--snapshot") || e.Args.Contains("--selftest-record") ||
                        e.Args.Contains("--selftest-replay") || e.Args.Contains("--whatsnew-test") || e.Args.Contains("--selftest-saves") ||
                        e.Args.Contains("--editor-seek-test");
        if (!(dev && headless)) Services.Hotkeys.Start();
        else Services.Notifications.Muted = true;

        // Приложение живёт в трее, но выходить обязано только по своей команде.
        // Иначе, если значок не создался, а окно спрятано, WPF гасит процесс сам
        // по правилу «закрылось последнее окно» — именно так оно и исчезало.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Значок в трее — удобство, а не условие работы: хоткеи и запись живут
        // без него. Упасть здесь означало оборвать весь остаток запуска.
        try { InitTray(); }
        catch (Exception ex) { Log.Error("App", $"Значок в трее не создан: {ex.Message}"); }
        StartShowWindowListener();

        // В режиме --dev окно показываем всегда: иначе с включённым «стартовать
        // свёрнутым в трей» отладочная копия молча уходит в трей.
        // Переключатель «Стартовать свёрнутым в трей» относится к запуску вместе с
        // Windows (--autostart от задачи Планировщика). Запуск руками окно показывает
        // всегда. --minimized оставлен для задач прежних версий.
        bool minimized = !dev &&
            (e.Args.Contains("--minimized") ||
             (e.Args.Contains("--autostart") && Services.Settings.Current.StartMinimizedToTray));
        _main = new MainWindow();
        int pageArg = Array.IndexOf(e.Args, "--page");
        if (pageArg >= 0 && pageArg + 1 < e.Args.Length) _main.StartPage = e.Args[pageArg + 1];
        MainWindow = _main;
        Services.Plugins.Initialize(e.Args.Contains("--no-plugins") || (dev && headless && !e.Args.Contains("--data-dir")));

        // Значки под тему — здесь, а не в ApplyTheme выше: там окна ещё не было,
        // а кнопку на панели задач рисует именно иконка окна.
        ApplyThemeIcons(theme);

        // --selftest-freeze N: через N секунд остановить все потоки процесса на 7 с,
        // как при зависании системы (сторож энкодера не должен принять это за NVENC)
        int freezeArg = Array.IndexOf(e.Args, "--selftest-freeze");
        if (dev && freezeArg >= 0 && freezeArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[freezeArg + 1], out int freezeAfter))
            new Thread(() => Core.Diagnostics.ProcessFreeze.Run(freezeAfter * 1000, 7000)) { IsBackground = true }.Start();

        // --selftest-encoder-stall N: через N секунд NVENC молчит 8 с (сторож энкодера)
        int stallArg = Array.IndexOf(e.Args, "--selftest-encoder-stall");
        if (dev && stallArg >= 0 && stallArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[stallArg + 1], out int stallAfter))
            _ = Task.Run(async () =>
            {
                await Task.Delay(stallAfter * 1000);
                Log.Info("SelfTest", "NVENC замолкает на 8 с");
                Core.Encoding.VideoEncoder.TestStallMs = 8000;
            });

        // --selftest-kill-encoder N: через N секунд убить хост NVENC снаружи, как при
        // падении драйвера: повтор обязан продолжиться с новым хостом
        int killArg = Array.IndexOf(e.Args, "--selftest-kill-encoder");
        if (dev && killArg >= 0 && killArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[killArg + 1], out int killAfter))
            _ = Task.Run(async () =>
            {
                // --selftest-kill-repeat K: убить K раз с тем же шагом
                int repeatArg = Array.IndexOf(e.Args, "--selftest-kill-repeat");
                int repeats = repeatArg >= 0 && repeatArg + 1 < e.Args.Length && int.TryParse(e.Args[repeatArg + 1], out int r) ? r : 1;
                for (int k = 0; k < repeats; k++)
                {
                await Task.Delay(killAfter * 1000);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                using (var self = System.Diagnostics.Process.GetCurrentProcess())
                    Log.Info("SelfTest", $"перед убийством {k + 1}: частная память Aura {self.PrivateMemorySize64 >> 20} МБ, " +
                                         $"куча {GC.GetTotalMemory(false) >> 20} МБ");
                Core.Diagnostics.MemoryMap.Log($"перед убийством {k + 1}");
                foreach (var host in System.Diagnostics.Process.GetProcessesByName("Aura.EncoderHost"))
                    try
                    {
                        // Только свой хост: у рабочей Aura рядом может быть свой
                        if (host.MainModule?.FileName is { } file &&
                            file.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            Log.Info("SelfTest", $"убиваю хост NVENC PID {host.Id}");
                            host.Kill();
                        }
                    }
                    catch { }
                }
            });

        // --selftest-record N: записать N секунд в файл без повтора и выйти. Только
        // для проверки конвейера записи без рук (--dev и своя папка данных).
        int selfTestArg = Array.IndexOf(e.Args, "--selftest-record");
        if (dev && selfTestArg >= 0 && selfTestArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[selfTestArg + 1], out int selfTestSeconds))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);
                // Из потока интерфейса, как при нажатии кнопки: из пула потоков
                // (MTA) проверка не ловила ошибки, которые бывают только в STA.
                Current.Dispatcher.Invoke(SafeStartRecording);
                Log.Info("SelfTest", $"запись идёт: {Services.Engine.IsRecordingToFile}, повтор: {Services.Engine.ReplayActive}, " +
                                     $"конвейер: {Services.Engine.State}");
                if (e.Args.Contains("--selftest-replay-during"))
                {
                    await Task.Delay(selfTestSeconds * 500);
                    Current.Dispatcher.Invoke(SafeStartEngine);
                    Log.Info("SelfTest", $"включил повтор посреди записи: повтор {Services.Engine.ReplayActive}");
                    await Task.Delay(selfTestSeconds * 500);
                }
                else if (e.Args.Contains("--selftest-replay-toggle"))
                {
                    // Повтор включили и выключили посреди записи: запись обязана идти дальше
                    await Task.Delay(selfTestSeconds * 333);
                    Current.Dispatcher.Invoke(ToggleEngine);
                    Log.Info("SelfTest", $"повтор включён: {Services.Engine.ReplayActive}");
                    await Task.Delay(selfTestSeconds * 333);
                    Current.Dispatcher.Invoke(ToggleEngine);
                    Current.Dispatcher.Invoke(() => Services.Engine.SaveReplay());
                    Log.Info("SelfTest", $"повтор выключен: повтор {Services.Engine.ReplayActive}, " +
                                         $"запись идёт {Services.Engine.IsRecordingToFile}");
                    await Task.Delay(selfTestSeconds * 333);
                }
                else if (e.Args.Contains("--selftest-reconfig"))
                {
                    // Контроллер нагрузки NVENC: посреди записи снять второй проход, потом AQ
                    await Task.Delay(selfTestSeconds * 333);
                    Services.Engine.ReconfigureNvencForTest(0, true);
                    await Task.Delay(selfTestSeconds * 333);
                    Services.Engine.ReconfigureNvencForTest(0, false);
                    await Task.Delay(selfTestSeconds * 334);
                }
                else if (e.Args.Contains("--selftest-discard"))
                {
                    // Выход ради обновления: запись выбрасывается, файла быть не должно
                    await Task.Delay(selfTestSeconds * 1000);
                    Current.Dispatcher.Invoke(() => Services.Engine.DiscardRecordingForExit());
                    Log.Info("SelfTest", $"запись выброшена: запись идёт {Services.Engine.IsRecordingToFile}");
                    Current.Dispatcher.Invoke(ExitApp);
                    return;
                }
                else if (e.Args.Contains("--selftest-format-change"))
                {
                    // Смена разрешения посреди записи: запись продолжается новым файлом
                    await Task.Delay(selfTestSeconds * 500);
                    Services.Settings.Update(s => s.VerticalResolution = s.VerticalResolution == 720 ? 1080 : 720, "video");
                    Log.Info("SelfTest", $"сменил разрешение: запись идёт {Services.Engine.IsRecordingToFile}, " +
                                         $"конвейер {Services.Engine.State}");
                    await Task.Delay(selfTestSeconds * 500);
                }
                else await Task.Delay(selfTestSeconds * 1000);
                string? file = Current.Dispatcher.Invoke(() => Services.Engine.StopRecordingToFile(wait: true));
                await Task.Delay(1500);
                Log.Info("SelfTest", $"файл: {file}; конвейер после записи: {Services.Engine.State}");
                Current.Dispatcher.Invoke(ExitApp);
            });
        }

        // --selftest-saves N: повтор и N сохранений подряд раз в 4 с; после каждого
        // память процесса и хоста NVENC — проверка, что сохранения выходят на плато
        int savesArg = Array.IndexOf(e.Args, "--selftest-saves");
        if (dev && savesArg >= 0 && savesArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[savesArg + 1], out int saveCount))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);
                Current.Dispatcher.Invoke(SafeStartEngine);
                await Task.Delay(8000);
                int saved = 0;
                Services.Engine.ReplaySaved += (_, _) => Interlocked.Increment(ref saved);
                for (int i = 1; i <= saveCount; i++)
                {
                    Current.Dispatcher.Invoke(() => Services.Engine.SaveReplay());
                    await Task.Delay(4000);
                    GC.Collect();
                    using var self = System.Diagnostics.Process.GetCurrentProcess();
                    long hostBytes = System.Diagnostics.Process.GetProcessesByName("Aura.EncoderHost")
                        .Sum(h => { try { return h.PrivateMemorySize64; } catch { return 0L; } });
                    Log.Info("SelfTest", $"сохранение {i}: сохранено {saved}, частная память Aura {self.PrivateMemorySize64 >> 20} МБ, " +
                                         $"рабочий набор {self.WorkingSet64 >> 20} МБ, хост NVENC {hostBytes >> 20} МБ, " +
                                         $"управляемая куча {GC.GetTotalMemory(false) >> 20} МБ");
                }
                Current.Dispatcher.Invoke(ExitApp);
            });
        }

        // --selftest-replay N: включить повтор, через N секунд сохранить клип и выйти
        int replayTestArg = Array.IndexOf(e.Args, "--selftest-replay");
        if (dev && replayTestArg >= 0 && replayTestArg + 1 < e.Args.Length &&
            int.TryParse(e.Args[replayTestArg + 1], out int replayTestSeconds))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);
                Current.Dispatcher.Invoke(SafeStartEngine);
                await Task.Delay(replayTestSeconds * 1000);
                // Продолжение не в потоке сохранения: иначе выход ждал бы сохранение,
                // которое само ждёт выход
                var saved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                Services.Engine.ReplaySaved += (file, _) => saved.TrySetResult(file);
                Services.Engine.SaveFailed += msg => saved.TrySetResult("ошибка: " + msg);
                Current.Dispatcher.Invoke(() => Services.Engine.SaveReplay());
                string result = await Task.WhenAny(saved.Task, Task.Delay(30_000)) == saved.Task ? saved.Task.Result : "таймаут";
                Log.Info("SelfTest", $"повтор сохранён: {result}");
                Current.Dispatcher.Invoke(ExitApp);
            });
        }

        // --editor-seek-test файл папка: перемотки в редакторе за пределами экрана
        int seekTest = Array.IndexOf(e.Args, "--editor-seek-test");
        if (dev && seekTest >= 0 && seekTest + 2 < e.Args.Length)
        {
            string clip = e.Args[seekTest + 1], outDir = e.Args[seekTest + 2];
            Services.Ui.Enqueue(() =>
            {
                try { Views.ClipEditorWindow.RunSeekSelfTest(clip, outDir); }
                catch (Exception ex) { Log.Error("SelfTest", ex); }
                ExitApp();
            });
            return;
        }

        // --whatsnew-test: проиграть ролик «что нового» за пределами экрана без звука
        if (dev && e.Args.Contains("--whatsnew-test"))
        {
            Services.Ui.Enqueue(() =>
            {
                if (Views.WhatsNewVideo.FileFor(Core.SystemIntegration.UpdateService.CurrentVersion) is { } clip)
                {
                    var started = DateTime.UtcNow;
                    var w = Views.WhatsNewVideo.Create(clip, offscreenTest: true);
                    w.ShowDialog();
                    Log.Info("SelfTest", $"ролик закрыт через {(DateTime.UtcNow - started).TotalSeconds:F1} с");
                }
                else Log.Info("SelfTest", "ролика нет");
                ExitApp();
            });
            return;
        }

        // --snapshot файл.png — снимок вёрстки без экрана: окно открывается за его
        // пределами и без фокуса (не мешает игре или работе), рисуется в картинку,
        // и приложение закрывается. Только вместе с --dev.
        int snapArg = Array.IndexOf(e.Args, "--snapshot");
        if (dev && snapArg >= 0 && snapArg + 1 < e.Args.Length)
        {
            int clipArg = Array.IndexOf(e.Args, "--editor");
            Window target = clipArg >= 0 && clipArg + 1 < e.Args.Length
                ? Views.ClipEditorWindow.CreateForSnapshot(e.Args[clipArg + 1])
                : e.Args.Contains("--toast") ? SnapshotToast()
                : e.Args.Contains("--whatsnew") && Views.WhatsNewVideo.FileFor(Core.SystemIntegration.UpdateService.CurrentVersion) is { } whatsNew
                    ? Views.WhatsNewVideo.Create(whatsNew)
                : e.Args.Contains("--changelog")
                    ? Views.Dialogs.CreateChangelogWindow(Core.SystemIntegration.Changelog.Entries.Take(1).ToList())
                    : _main;
            SnapshotAndExit(target, e.Args[snapArg + 1]);
            return;
        }

        // Самопроверки (--selftest-*) идут без окон: их запускают, пока человек
        // может быть в игре, и ни главное окно, ни список изменений не должны
        // всплывать у него на экране.
        bool windows = !(dev && headless);
        if (windows && !minimized) _main.Show();

        Services.DriverWatch.UpdateFound += version => Services.Notifications.Show(
            NotificationKind.Warning, Loc.T("driver_found", version));
        Services.DriverWatch.Start();
        // Наблюдатель обязан стартовать ДО отложенного автозапуска: при старте в
        // запертом сеансе (ARSO) он фиксирует блокировку и сразу подписывается на
        // SessionUnlock, чтобы вовремя разбудить ожидание.
        Services.Activity.Start();

        if (Services.Settings.Current.AutoStartReplayBuffer) _ = StartEngineWhenDesktopReadyAsync();
        if (Services.Settings.Current.CheckForUpdates) _ = CheckUpdatesAsync();

        CleanLeftovers();

        // Последним: список изменений модальный, и пока его не закроют, код ниже
        // по запуску ждёт. Раньше он стоял выше, и повтор после обновления не
        // включался, пока человек не закроет окно.
        if (windows) ShowChangelogIfUpdated();
    }

    /// <summary>
    /// Разовая уборка при запуске: кэш миниатюр от записей, которых больше нет.
    ///
    /// Его не чистил вообще никто — ни при автоочистке по лимиту папки, ни при
    /// удалении файлов из проводника. За полгода игры это сотни мегабайт кадров
    /// от клипов, удалённых давным-давно. Панорама делает то же самое при каждом
    /// открытии, но открывают её не все, поэтому один заход при старте — в фоне
    /// и с самым низким приоритетом, чтобы не мешать разгону конвейера записи.
    /// </summary>
    private static void CleanLeftovers() => Task.Run(() =>
    {
        try
        {
            var s = Services.Settings.Current;
            var library = Core.Library.ClipLibrary.ScanAll(s.SaveRootPath, s.ScreenshotFolder, out bool complete);
            if (complete) Core.Library.ClipThumbnails.PruneOrphans(library);
            Core.Storage.UserFileAccess.Run(() => PruneUnfinishedFiles(s.SaveRootPath));
        }
        catch (Exception ex) { Log.Warn("App", $"Уборка кэша: {ex.Message}"); }
    });

    // После сбоя у пользователя остаётся выбор: восстановить сейчас или
    // вернуться в библиотеку позже. Не удаляем чужие/нечитаемые .part.
    private static void PruneUnfinishedFiles(string root)
    {
        if (!Directory.Exists(root)) return;

        var pending = Core.Library.ClipRecovery.Find(root);
        if (pending.Count > 0)
            Current.Dispatcher.BeginInvoke(() => Services.Notifications.Show(
                Core.Notifications.NotificationKind.Warning, Loc.Text("Незавершённые записи: ", "Unfinished recordings · ") + pending.Count,
                Loc.Text("Откройте «Клипы» → «Восстановить», чтобы проверить файлы.", "Open Clips → Recover to check the files.")));
    }

    /// <summary>
    /// Кодек, который система не сможет упаковать в MP4, молча превращает запись
    /// в пустоту: буфер пишется, а каждое сохранение падает. Уводим на рабочий
    /// кодек сразу при запуске и говорим об этом вслух.
    /// </summary>
    private static void GuardCodec()
    {
        var settings = Services.Settings.Current;
        if (Core.Encoding.HardwareEncoders.CanSaveToMp4(settings.Codec)) return;

        var fallback = Core.Settings.VideoCodec.H264;
        try
        {
            var (_, codecs) = Core.Encoding.HardwareEncoders.ProbeSupport();
            if (codecs.Contains(Core.Settings.VideoCodec.HEVC)) fallback = Core.Settings.VideoCodec.HEVC;
        }
        catch { }

        Log.Warn("App", $"{settings.Codec} нельзя сохранить в MP4 на этой Windows — переключаю на {fallback}");
        Services.Settings.Update(s => s.Codec = fallback, "video");
        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("AV1 здесь не сохраняется", "AV1 recording is unavailable"),
                                    (Loc.English ? $"Switched to {(fallback == Core.Settings.VideoCodec.HEVC ? "HEVC" : "H.264")}" : $"Переключил на {(fallback == Core.Settings.VideoCodec.HEVC ? "HEVC" : "H.264")}"));
    }

    /// <summary>Включено ли аппаратное планирование GPU (HAGS); null — не узнали.</summary>
    public static bool? HagsEnabled { get; private set; }

    /// <summary>
    /// GPU-приоритет повыше: команды записи не ждут в очереди за игрой.
    ///
    /// Как у OBS: REALTIME, если HAGS выключен. Под Split Fiction (видеокарта 95%)
    /// с HIGH кадры ждали в очереди Aura до двух секунд, хотя сам NVENC был занят
    /// на треть: наши копии кадра стояли на видеокарте за игрой. При включённом HAGS
    /// остаёмся на HIGH: у NVIDIA описаны зависания NVENC при REALTIME вместе с HAGS.
    /// </summary>
    private static void RaiseGpuPriority()
    {
        Core.Capture.ProcessQos.Ensure(atStart: true);
        try
        {
            HagsEnabled = Core.Hardware.GpuScheduling.HagsEnabled();
            bool realtime = HagsEnabled == false;
            int st = Core.Interop.NativeMethods.D3DKMTSetProcessSchedulingPriorityClass(
                Core.Interop.NativeMethods.GetCurrentProcess(),
                realtime ? Core.Interop.NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_REALTIME
                         : Core.Interop.NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH);
            string hags = HagsEnabled switch { true => "HAGS включён", false => "HAGS выключен", _ => "HAGS не определён" };
            Log.Info("App", st == 0 ? $"GPU-приоритет процесса: {(realtime ? "REALTIME" : "HIGH")} ({hags})"
                                    : $"GPU-приоритет не применился (0x{st:X8}, {hags})");
        }
        catch { }
    }

    // ---------------- Тема ----------------

    /// <summary>
    /// Кадр нужного размера из .ico под выбранную тему.
    ///
    /// Размер приходится выбирать руками: BitmapImage для .ico отдаёт ПЕРВЫЙ кадр
    /// в файле, а не подходящий по размеру. У зелёных значков первым лежит 16×16 —
    /// и кнопка на панели задач получала иконку в 16 px, которую Windows рисует
    /// мелко по центру, не растягивая. Отсюда и разный размер у тем.
    /// </summary>
    private static BitmapSource? ThemeIcon(AppTheme theme, int wanted)
    {
        const string file = "tray.ico";
        try
        {
            var uri = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", file));
            var frames = BitmapDecoder.Create(uri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;

            // Ближайший кадр НЕ МЕНЬШЕ нужного (уменьшать можно, увеличивать — мыло),
            // а если таких нет — самый крупный из имеющихся.
            return frames.Where(f => f.PixelWidth >= wanted).OrderBy(f => f.PixelWidth).FirstOrDefault()
                   ?? frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
        }
        catch (Exception ex) { Log.Warn("App", $"Значок {file}: {ex.Message}"); return null; }
    }

    /// <summary>
    /// Значок под выбранную тему в обоих местах, где его видно.
    ///
    /// Их именно два, и берутся они из разных источников. Значок в трее — это
    /// IconSource у TaskbarIcon. А кнопка на панели задач и уголок заголовка берут
    /// ИКОНКУ ОКНА, и пока она не задана, Windows подставляет иконку exe из
    /// ApplicationIcon — та вшита при компиляции и остаётся зелёной при любой теме.
    /// Поэтому окну значок присваиваем явно.
    /// </summary>
    public void ApplyThemeIcons(AppTheme theme)
    {
        // Трею хватает мелкого кадра (16–24 px в области уведомлений), кнопке на
        // панели задач нужен крупный: 32 px при обычном масштабе и 64 при 200%.
        if (_tray is not null && ThemeIcon(theme, 32) is { } trayIcon) _tray.IconSource = trayIcon;
        if (_main is not null && ThemeIcon(theme, 64) is { } windowIcon) _main.Icon = windowIcon;
    }

    /// <summary>Нарисовать окно в PNG за пределами экрана и выйти (проверка вёрстки).</summary>
    private static Window SnapshotToast()
    {
        var toast = new Notifications.ToastWindow();
        toast.PrepareForSnapshot(new Notifications.ToastContent(
            Loc.Text("Повтор сохранён, 3:00", "Replay saved, 3:00"), Loc.Text("Counter-Strike 2, 214 МБ", "Counter-Strike 2, 214 MB"),
            Current.TryFindResource("Ico.Save") as System.Windows.Media.Geometry,
            (System.Windows.Media.Brush)Current.FindResource("AccentBrush"), Hint: "F9"));
        return toast;
    }

    private static void SnapshotAndExit(Window window, string path)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000;
        window.Top = -32000;
        if (window is Aura.MainWindow or Views.ClipEditorWindow)
        {
            window.Width = 1180;
            window.Height = 760;
        }
        // Только --dev --snapshot. У окна за пределами экрана MainWindowHandle
        // часто пуст. Отмечаем завершение первой разметки до таймера снимка.
        window.Loaded += (_, _) =>
        {
            var loaded = DateTime.UtcNow;
            using var self = Process.GetCurrentProcess();
            long ms = (long)(loaded - self.StartTime.ToUniversalTime()).TotalMilliseconds;
            Log.Info("SelfTest", $"Snapshot Loaded PID {self.Id} {ms} ms");
        };
        window.Show();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                var root = (FrameworkElement)window.Content;
                // --scale 2 рисует снимок в двойном разрешении (для роликов и превью)
                var args = Environment.GetCommandLineArgs();
                int scaleArg = Array.IndexOf(args, "--scale");
                double scale = scaleArg >= 0 && scaleArg + 1 < args.Length &&
                               double.TryParse(args[scaleArg + 1], System.Globalization.NumberStyles.Float,
                                               System.Globalization.CultureInfo.InvariantCulture, out var k) ? k : 1;
                var bitmap = new RenderTargetBitmap((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale),
                                                    96 * scale, 96 * scale,
                                                    System.Windows.Media.PixelFormats.Pbgra32);
                var canvas = new System.Windows.Media.DrawingVisual();
                using (var dc = canvas.RenderOpen())
                {
                    dc.DrawRectangle((System.Windows.Media.Brush)window.Background, null,
                                     new Rect(0, 0, window.ActualWidth, window.ActualHeight));
                    dc.DrawRectangle(new System.Windows.Media.VisualBrush(root), null,
                                     new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                }
                bitmap.Render(canvas);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(path);
                encoder.Save(file);
            }
            catch (Exception ex) { Log.Error("App", $"Снимок вёрстки: {ex}"); }
            Environment.Exit(0);
        };
        timer.Start();
    }

    private static AppTheme? ThemeArg(string[] args)
    {
        int i = Array.IndexOf(args, "--theme");
        if (i < 0 || i + 1 >= args.Length) return null;
        return Enum.TryParse<AppTheme>(args[i + 1], ignoreCase: true, out var theme) ? theme : null;
    }

    public static void ApplyTheme(AppTheme theme)
    {
        string file = theme switch
        {
            AppTheme.Dark => "Theme/Palette.Dark.xaml",
            AppTheme.Light => "Theme/Palette.Light.xaml",
            _ => IsSystemDark() ? "Theme/Palette.Dark.xaml" : "Theme/Palette.Light.xaml"
        };
        var uri = new Uri(file, UriKind.Relative);
        var dictionaries = Current.Resources.MergedDictionaries;
        dictionaries[0] = new ResourceDictionary { Source = uri };

        // Значки живут вне словарей ресурсов — меняем их руками
        (Current as App)?.ApplyThemeIcons(theme);
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return (key?.GetValue("AppsUseLightTheme") as int?) == 0;
        }
        catch { return true; }
    }

    // ---------------- События конвейера ----------------

    private void WireEvents()
    {
        var n = Services.Notifications;
        var engine = Services.Engine;

        n.PreviewSource = engine.TryUseLiveFrame;

        var plugins = Services.Plugins;
        engine.StateChanged += state => plugins.Publish(new(EventKind.EngineState, Detail: state.ToString()));
        engine.RecordingChanged += active => plugins.Publish(new(active ? EventKind.RecordingStarted : EventKind.RecordingStopped));
        engine.ReplaySaved += (file, seconds) => plugins.Publish(new(EventKind.ReplaySaved, file, seconds));
        engine.RecordingSaved += (file, seconds) => plugins.Publish(new(EventKind.RecordingSaved, file, seconds));
        engine.RecordingPartSaved += file => plugins.Publish(new(EventKind.RecordingPartSaved, file));
        engine.Warning += text => plugins.Publish(new(EventKind.Warning, Detail: text));
        engine.SaveFailed += text => plugins.Publish(new(EventKind.SaveFailed, Detail: text));
        Services.Hotkeys.HotkeyPressed += key => plugins.Publish(new(EventKind.Hotkey, Detail: key.ToString()));

        engine.StateChanged += _ => Services.Ui.Enqueue(UpdateTray);
        engine.RecordingChanged += _ => Services.Ui.Enqueue(UpdateTray);
        // Уведомляем о самом повторе, а не о конвейере: запись в файл без повтора
        // тоже поднимает конвейер, но «Повтор включён» при этом было бы враньём.
        bool wasActive = false;
        engine.StateChanged += state =>
        {
            // Терминальная блокировка — не «повтор выключен»: человека уже
            // предупреждает Warning с объяснением, что клип можно сохранить.
            if (state == EngineState.CaptureBlocked)
            {
                wasActive = false;
                return;
            }
            bool active = engine.ReplayActive && state == EngineState.Running;
            if (active && !wasActive)
                n.Show(NotificationKind.ReplayOn, Loc.Text("Повтор включён", "Replay on"));
            else if (!engine.ReplayActive && wasActive)
                n.Show(NotificationKind.Stopped, Loc.Text("Повтор выключен", "Replay off"));
            if (active || !engine.ReplayActive) wasActive = active;
        };

        // Сохранение показывается в два этапа: снимок буфера — уже гарантия клипа,
        // диск догоняет в фоне, и карточка дорисовывается по факту записи файла.
        engine.ReplayCaptured += _ => n.ShowSaving(Loc.Text("Момент зафиксирован · сохраняю…", "Moment captured · saving…"));
        engine.ReplaySaved += (file, seconds) =>
        {
            int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
            n.CompleteSaving(Loc.Text("Повтор сохранён", "Replay saved"), $"{Loc.Duration(seconds)} · {Describe(file)}",
                             (Loc.English ? $"To {limit} MB" : $"В {limit} МБ"), () => Views.ClipCommands.CompressPath(file));
            Views.ClipCommands.NotifyClipAdded(file);
        };
        engine.SaveFailed += msg => n.Show(NotificationKind.Warning, Loc.Text("Не удалось сохранить", "Could not save"), msg);
        engine.Warning += msg => n.Show(NotificationKind.Warning, msg);

        engine.RecordingChanged += rec => { if (rec) n.Show(NotificationKind.Recording, Loc.Text("Запись началась", "Recording started")); };
        engine.RecordingPartSaved += file => Services.Ui.Enqueue(() => Views.ClipCommands.NotifyClipAdded(file));
        engine.RecordingSaved += (file, seconds) =>
        {
            int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
            n.Show(NotificationKind.Saved, Loc.Text("Запись сохранена", "Recording saved"), $"{Loc.Duration(seconds)} · {Describe(file)}",
                   (Loc.English ? $"To {limit} MB" : $"В {limit} МБ"), () => Views.ClipCommands.CompressPath(file));
            Views.ClipCommands.NotifyClipAdded(file);
        };

        Services.Hotkeys.PushToTalkChanged += (held, ticks) => engine.SetPushToTalk(held, ticks);
        Services.Hotkeys.HotkeyPressed += action => Services.Ui.Enqueue(() =>
        {
            switch (action)
            {
                case HotkeyAction.SaveReplay: engine.SaveReplay(); break;
                case HotkeyAction.SaveLast30: engine.SaveReplay(30); break;
                case HotkeyAction.StartRecording: SafeStartRecording(); break;
                case HotkeyAction.StopRecording: SafeStopRecording(); break;
                case HotkeyAction.ToggleInstantReplay: ToggleEngine(); break;
                case HotkeyAction.Screenshot: _ = TakeScreenshotAsync(); break;
                case HotkeyAction.ScreenshotRegion: _ = TakeRegionScreenshotAsync(); break;
                case HotkeyAction.OpenFolder: OpenRecordingsFolder(); break;
            }
        });

        // Итог работы оверлея выделения: уведомления показывает приложение, а не окно —
        // оно к моменту показа уже закрыто.
        Views.RegionCaptureWindow.Saved += (file, copied) => Services.Ui.Enqueue(() =>
        {
            n.Show(NotificationKind.Screenshot,
                file is null ? Loc.Text("Скриншот в буфере обмена", "Screenshot copied") : Loc.Text("Скриншот сохранён", "Screenshot saved"),
                file is null ? null : (copied ? Loc.Text("и скопирован", "and copied") : Describe(file)));
            if (file is not null)
            {
                plugins.Publish(new(EventKind.ScreenshotSaved, file));
                Views.ClipCommands.NotifyClipAdded(file);
            }
        });
        Views.RegionCaptureWindow.Failed += ex =>
            n.Show(NotificationKind.Warning, Loc.Text("Не удалось сделать скриншот", "Screenshot failed"), ex.Message);

        bool autostart = Services.Settings.Current.AutoStartWithWindows;
        Services.Settings.Changed += group =>
        {
            bool wanted = Services.Settings.Current.AutoStartWithWindows;
            if ((group is "" or "system") && wanted != autostart)
            {
                autostart = wanted;
                if (!Environment.GetCommandLineArgs().Contains("--dev"))
                    StartupManager.SetEnabled(wanted);
            }
            if (group is "" or "ui" or "language")
            {
                Services.Ui.Enqueue(() =>
                {
                    var previous = Loc.Lang;
                    Loc.Lang = Services.Settings.Current.Language;
                    if (group != "language") ApplyTheme(Services.Settings.Current.Theme);
                    if (previous != Loc.Lang)
                    {
                        _main?.RefreshLanguage();
                        UpdateTray();
                    }
                    plugins.Publish(new(EventKind.SettingsChanged, Detail: group));
                });
            }
            else plugins.Publish(new(EventKind.SettingsChanged, Detail: group));
        };
    }

    /// <summary>
    /// «Что нового» после обновления.
    ///
    /// Показывается один раз на версию и только тем, кто обновился: при первой в
    /// жизни установке в настройках ещё нет прошлой версии, и список изменений там
    /// был бы разговором ни о чём.
    ///
    /// Если приложение стартовало свёрнутым в трей (автозапуск вместе с Windows —
    /// обычно прямо в игру), диалог не всплывает поверх экрана: отметка о показе не
    /// ставится, и список дождётся момента, когда человек сам откроет окно.
    /// </summary>
    private void ShowChangelogIfUpdated()
    {
        var s = Services.Settings.Current;
        var current = Core.SystemIntegration.UpdateService.CurrentVersion;
        var last = Core.SystemIntegration.Changelog.Parse(s.LastSeenVersion);

        if (last is null)
        {
            // Первая установка: ролик «что нового» только для тех, кто обновился
            Views.WhatsNewVideo.DeleteAll();
            Services.Settings.Update(x => x.LastSeenVersion = current.ToString(3), "app");
            return;
        }
        if (last >= current)
        {
            Views.WhatsNewVideo.DeleteAll();   // уже показан или не нужен
            return;
        }

        var entries = Core.SystemIntegration.Changelog.Between(last, current);
        if (entries.Count == 0)
        {
            Services.Settings.Update(x => x.LastSeenVersion = current.ToString(3), "app");
            return;
        }

        // Окна нет — ничего не отмечаем и ждём: проверку повторит ShowMainWindow,
        // когда человек откроет приложение. Подписываться на события этого окна
        // бесполезно: показ спрятанного окна пересоздаёт его заново (см. IsClosed),
        // и обработчик остался бы на выброшенном экземпляре.
        if (_main is null || !_main.IsVisible) return;

        Services.Ui.Enqueue(() => PresentChangelog(entries, current));
    }

    /// <summary>
    /// Список уже на экране. Диалог модальный, но его собственный цикл сообщений
    /// продолжает крутить очередь диспетчера: пока человек читает, вторая копия
    /// приложения успевает попросить показать окно, и поверх открывался второй такой
    /// же список. Отметка о показе ставится только после закрытия, поэтому от неё
    /// защиты нет — нужен свой признак.
    /// </summary>
    private static bool _changelogVisible;

    private static async void PresentChangelog(IReadOnlyList<Core.SystemIntegration.ChangelogEntry> entries, Version current)
    {
        if (_changelogVisible) return;
        _changelogVisible = true;

        // Сначала ролик, если он приложен к этой версии, потом обычный список
        var lastSeen = Core.SystemIntegration.Changelog.Parse(Services.Settings.Current.LastSeenVersion) ?? new Version(0, 0);
        if (Views.WhatsNewVideo.FileBetween(lastSeen, current) is { } video)
        {
            try { await Views.WhatsNewVideo.ShowAsync(video); }
            catch (Exception ex) { Log.Warn("App", $"Ролик «что нового»: {ex.Message}"); }
        }
        Views.WhatsNewVideo.DeleteAll();

        Log.Info("App", $"Показываю список изменений до версии {current}");
        try { Views.Dialogs.ShowChangelog(entries); }
        catch (Exception ex) { Log.Warn("App", $"Список изменений: {ex.Message}"); }
        finally { _changelogVisible = false; }

        // Отметку ставим после показа: если диалог не открылся, человек не должен
        // потерять список из-за нашей ошибки.
        Services.Settings.Update(s => s.LastSeenVersion = current.ToString(3), "app");
    }

    /// <summary>
    /// Вторая строка уведомления. Длинное название игры в карточку не влезает,
    /// поэтому оставляем только вес — размер важнее.
    /// </summary>
    private static string Describe(string file)
    {
        try
        {
            var info = new FileInfo(file);
            string game = info.Directory?.Name ?? "";
            string size = ByteSize.Format(info.Length);
            return game.Length is > 0 and <= 16 ? $"{game} · {size}" : size;
        }
        catch { return ""; }
    }

    // ---------------- Действия ----------------

    /// <summary>
    /// Автозапуск при входе: сразу после ввода пароля (или при фоновом входе ARSO)
    /// Winlogon держит свой защищённый рабочий стол и переключается на
    /// пользовательский только после разблокировки. Захват монитора, начатый до
    /// этого, остаётся чёрным навсегда — обновляется только курсор, а кадры идут,
    /// так что сторож тишины молчит. Поэтому ждём активного интерактивного рабочего
    /// стола без ограничения по времени, окно оболочки — до 20 с после входа, и
    /// короткую паузу стабилизации DWM.
    /// </summary>
    private static async Task StartEngineWhenDesktopReadyAsync()
    {
        Action wake = _autostartWake.Pulse;
        Services.Activity.SessionUnlocked += wake;
        try
        {
            DesktopWaitResult initialWait = await DesktopReadinessWaiter.WaitAsync(
                DesktopSession.Probe,
                requireShell: true,
                shellTimeout: TimeSpan.FromSeconds(20),
                settleDuration: TimeSpan.FromMilliseconds(500),
                pollInterval: TimeSpan.FromMilliseconds(500),
                settleIfInitiallyReady: false,
                onFirstWait: outcome => Log.Info("App", outcome switch
                {
                    DesktopReadinessOutcome.WaitingForInteractiveDesktop =>
                        "Сеанс заперт или открыт защищённый рабочий стол — повтор включится после разблокировки",
                    DesktopReadinessOutcome.WaitingForShell =>
                        "Рабочий стол после входа ещё не готов — повтор включится, когда загрузится оболочка",
                    _ => "Рабочий стол переходит в активное состояние — жду стабилизации"
                }),
                shouldAbort: () => Services.Engine.State != EngineState.Stopped,
                wake: _autostartWake,
                ct: _autostartCts.Token);

            if (initialWait.Aborted || Services.Engine.State != EngineState.Stopped) return;
            if (initialWait.Waited)
            {
                Log.Info("App", initialWait.Outcome == DesktopReadinessOutcome.ReadyWithoutShell
                    ? $"Рабочий стол активен через {initialWait.Elapsed.TotalSeconds:F1} с (окно оболочки не появилось) — запускаю повтор"
                    : $"Рабочий стол готов через {initialWait.Elapsed.TotalSeconds:F1} с");
            }

            // Даже на готовом рабочем столе DuplicateOutput какое-то время отвечает
            // E_ACCESSDENIED: ввод ещё у secure desktop (UAC, экран входа). Microsoft
            // советует повторять после смены рабочего стола, OBS и WebRTC просто
            // пересоздают дупликацию по таймеру. Раньше была одна попытка, и повтор
            // оставался выключенным до ручного включения.
            var retrying = Stopwatch.StartNew();
            for (int attempt = 1; ; attempt++)
            {
                if (_autostartCts.IsCancellationRequested || Services.Engine.State != EngineState.Stopped) return;

                if (attempt > 1 && !DesktopSession.IsInteractiveDesktopActive())
                {
                    DesktopWaitResult rewait = await DesktopReadinessWaiter.WaitAsync(
                        DesktopSession.Probe,
                        requireShell: false,
                        shellTimeout: TimeSpan.Zero,
                        settleDuration: TimeSpan.FromMilliseconds(500),
                        pollInterval: TimeSpan.FromMilliseconds(500),
                        settleIfInitiallyReady: false,
                        shouldAbort: () => Services.Engine.State != EngineState.Stopped,
                        wake: _autostartWake,
                        ct: _autostartCts.Token);
                    if (rewait.Aborted || Services.Engine.State != EngineState.Stopped) return;
                    retrying.Restart();
                }

                try
                {
                    await Task.Run(() => SafeStartEngine(
                        ex => retrying.Elapsed < TimeSpan.FromMinutes(2) &&
                              Core.Capture.DesktopDuplicationSource.IsTemporaryDuplicationFailure(ex),
                        allowPermissionPrompt: false,
                        fromAutostart: true));
                    if (attempt > 1 && Services.Engine.ReplayActive)
                        Log.Info("App", $"Захват экрана стал доступен через {retrying.Elapsed.TotalSeconds:F0} с, попытка {attempt}");
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 1)
                        Log.Warn("App", $"Захват экрана пока недоступен ({ex.Message.Trim()}) — повторяю каждые 2 с до 2 минут");
                }

                try { await Task.Delay(2000, _autostartCts.Token); }
                catch (OperationCanceledException) { return; }

                // Человек мог включить повтор сам, пока ждали
                if (Services.Engine.State != EngineState.Stopped) return;
            }
        }
        finally
        {
            Services.Activity.SessionUnlocked -= wake;
        }
    }

    // Отдельная перегрузка, а не необязательный параметр: Dispatcher.Invoke(SafeStartEngine)
    // иначе связался бы с Invoke(Delegate) и падал при вызове без аргумента.
    public static void SafeStartEngine() => SafeStartEngine(null);

    /// <param name="rethrowIf">Ошибки, которые вызывающий повторит сам: их не показываем.</param>
    public static void SafeStartEngine(
        Func<Exception, bool>? rethrowIf,
        bool allowPermissionPrompt = true,
        bool fromAutostart = false)
    {
        try
        {
            if (fromAutostart)
            {
                if (!Services.Engine.StartFromAutostart()) return;
            }
            else
            {
                _autostartCts.Cancel();
                Services.Engine.Start();
            }
            Services.Ui.Enqueue(() =>
            {
                try { AskBorderlessPermission(allowPermissionPrompt); }
                catch (Exception ex) { Log.Warn("App", $"Разрешение захвата без рамки: {ex.Message}"); }
            });
        }
        catch (Core.Storage.InsufficientDiskSpaceException ex)
        {
            Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Повтор не включён: нет места на диске", "Replay off · disk full"), ex.Message);
        }
        catch (Exception ex) when (rethrowIf?.Invoke(ex) != true)
        {
            ShowEngineCommandFailure(Loc.Text("Не удалось включить повтор", "Could not enable replay"), ex);
        }
    }

    /// <summary>
    /// Ошибка команды движка для человека. Терминальная блокировка DDA — не
    /// обычный сбой: сообщение объясняет, что накопленный повтор можно сохранить,
    /// и что для продолжения нужен перезапуск Aura.
    /// </summary>
    private static void ShowEngineCommandFailure(string title, Exception ex)
    {
        if (ex is Core.Capture.CaptureOutputHeldException held)
            Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Захват не восстановился", "Capture could not resume"), held.Message);
        else
            Services.Notifications.Show(NotificationKind.Warning, title, ex.Message);
    }

    /// <summary>
    /// Права на захват без рамки нет — просим его у пользователя.
    ///
    /// Своего диалога у системы для классических приложений нет: согласие заводится
    /// в состоянии «не решено», а решение принимается на странице параметров. Поэтому
    /// открываем её сами — но ровно один раз за всё время: отказ тоже ответ, и
    /// открывать «Параметры» при каждом включении повтора было бы навязчиво.
    /// </summary>
    private static void AskBorderlessPermission(bool allowPrompt)
    {
        if (Services.Engine.ActiveCaptureBackend != Core.Capture.CaptureBackend.Wgc) return;
        if (Core.Capture.CaptureAccess.BorderlessGranted) return;

        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Windows рисует рамку записи", "Windows is showing a capture border"),
            Loc.Text("Разрешите захват без рамки в параметрах конфиденциальности", "Allow borderless capture in Windows privacy settings"));

        if (!allowPrompt || Services.Settings.Current.BorderlessPermissionAsked) return;
        Services.Settings.Update(s => s.BorderlessPermissionAsked = true, "system");
        Core.Capture.CaptureAccess.OpenPermissionSettings();
    }

    public static void SafeStartRecording()
    {
        _ = RunEngineCommandAsync(() => Services.Engine.StartRecordingToFile());
    }

    public static void SafeStopRecording() =>
        _ = RunEngineCommandAsync(() => Services.Engine.StopRecordingToFile(), waitForPending: true);

    private static readonly SemaphoreSlim _engineCommandGate = new(1, 1);
    internal static bool EngineCommandPending => _engineCommandGate.CurrentCount == 0;

    private static async Task RunEngineCommandAsync(Action command, bool waitForPending = false)
    {
        if (waitForPending) await _engineCommandGate.WaitAsync();
        else if (!await _engineCommandGate.WaitAsync(0)) return;
        try { await Task.Run(command); }
        catch (Core.Storage.InsufficientDiskSpaceException ex)
        {
            Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Нет места на диске", "Not enough disk space"), ex.Message);
        }
        catch (Exception ex) { ShowEngineCommandFailure(Loc.Text("Не удалось выполнить команду записи", "Recording command failed"), ex); }
        finally { _engineCommandGate.Release(); }
    }

    public static void ToggleEngine()
    {
        // Переключатель трогает только повтор: идущая запись в файл продолжается
        // и при включении, и при выключении
        _ = RunEngineCommandAsync(() =>
        {
            if (!Services.Engine.ReplayActive) SafeStartEngine();
            else Services.Engine.StopReplay();
        });
    }

    /// <summary>
    /// Скриншот всего экрана. Складывается в отдельную папку скриншотов, а не к
    /// клипам: библиотека приложения — про видео, и картинки там только мешали
    /// подсчёту занятого места.
    /// </summary>
    public static async Task TakeScreenshotAsync()
    {
        var s = Services.Settings.Current;
        try
        {
            string file = Core.Capture.ScreenshotService.NextFilePath(s.ScreenshotFolder);
            var (monitor, live) = ScreenshotTarget();

            await Task.Run(() => Core.Capture.ScreenshotService.CaptureAsync(
                monitor, file, s.RecordCursor, live));
            Services.Plugins.Publish(new(EventKind.ScreenshotSaved, file));
            Services.Notifications.Show(NotificationKind.Screenshot, Loc.Text("Скриншот сохранён", "Screenshot saved"), Describe(file));
            Services.Ui.Enqueue(() => Views.ClipCommands.NotifyClipAdded(file));
        }
        catch (Exception ex)
        {
            Log.Error("Screenshot", ex);
            Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Не удалось сделать скриншот", "Screenshot failed"));
        }
    }

    /// <summary>Скриншот выделенной области: оверлей с рисованием, копированием и сохранением.</summary>
    public static async Task TakeRegionScreenshotAsync()
    {
        var s = Services.Settings.Current;
        try
        {
            var (monitor, live) = ScreenshotTarget(forRegion: true);
            await Views.RegionCaptureWindow.ShowForAsync(monitor, s.RecordCursor, live, s.ScreenshotFolder);
        }
        catch (Exception ex)
        {
            Log.Error("Screenshot", ex);
            Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Не удалось открыть выделение области", "Could not select a region"));
        }
    }

    /// <summary>
    /// На каком мониторе снимать и можно ли взять готовый кадр у буфера записи.
    ///
    /// Снимаем там, где курсор: настройка записи привязана к игре, а скриншот делают
    /// на любом мониторе. Кадр у работающего буфера при этом годится только когда
    /// это ТОТ ЖЕ монитор — иначе в снимок попал бы соседний экран.
    /// </summary>
    private static (int Monitor, Core.Capture.LiveFrameProvider? Live) ScreenshotTarget(bool forRegion = false)
    {
        var s = Services.Settings.Current;
        int? underCursor = Core.Capture.MonitorLayout.IndexUnderCursor();
        int monitor = underCursor ?? Core.Capture.MonitorLayout.Resolve(s.MonitorIndex, s.MonitorDeviceId);
        bool live = Services.Engine.IsCapturingMonitor(monitor);
        if (!live)
            Log.Info("Screenshot", $"Снимок на мониторе {monitor}, запись идёт с {s.MonitorIndex} — " +
                                   "живой кадр не подходит, открываю свою сессию");
        if (!live) return (monitor, null);
        // Оверлею выделения курсор в картинке не нужен: настоящий курсор ходит поверх
        // замороженного экрана, и вшитый выглядел бы вторым.
        return (monitor, forRegion
            ? Services.Engine.TryUseLiveFrameWithoutCursor
            : Services.Engine.TryUseLiveFrame);
    }

    /// <summary>Папка со скриншотами — открывается из трея и со страницы настроек.</summary>
    public static void OpenScreenshotFolder()
    {
        string path = Services.Settings.Current.ScreenshotFolder;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenRecordingsFolder()
    {
        string path = Services.Settings.Current.SaveRootPath;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private static async Task CheckUpdatesAsync()
    {
        try
        {
            var info = await Services.Updates.CheckAsync();
            if (info is null) return;
            Services.Notifications.Show(NotificationKind.Warning, (Loc.English ? $"Version {info.Version} available" : $"Есть версия {info.Version}"),
                                        Loc.Text("Обновить можно в разделе «Приложение»", "Update from the App section"));
        }
        catch (Exception ex) { Log.Warn("Update", ex.Message); }
    }

    // ---------------- Трей ----------------

    private void InitTray()
    {
        var menu = new ContextMenu { Style = (Style)Resources["TrayMenu"] };

        // Иконка у каждого пункта — как в меню карточки записи: меню в трее
        // открывают на бегу, и по контуру нужный пункт находится быстрее, чем по
        // тексту. Цвет по умолчанию приглушённый, у «Выхода» — красный.
        MenuItem Add(TrExtension header, string icon, Action click, string brush = "Tx2Brush")
        {
            var item = new MenuItem
            {
                Style = (Style)Resources["TrayMenuItem"],
                Icon = new Controls.Icon
                {
                    Data = (System.Windows.Media.Geometry)Resources[icon],
                    Size = 14,
                    Foreground = (System.Windows.Media.Brush)Resources[brush]
                }
            };
            item.Click += (_, _) => click();
            item.SetBinding(MenuItem.HeaderProperty, header.AsBinding());
            menu.Items.Add(item);
            return item;
        }

        Add(new TrExtension("Открыть Aura", "Open Aura"), "Ico.Aura", ShowMainWindow);
        _trayToggle = Add(new TrExtension("Включить повтор", "Enable replay"), "Ico.Rec", ToggleEngine);
        _traySave = Add(new TrExtension("Сохранить повтор", "Save replay"), "Ico.Save", () => Services.Engine.SaveReplay());
        Add(new TrExtension("Скриншот", "Screenshot"), "Ico.Camera", () => _ = TakeScreenshotAsync());
        Add(new TrExtension("Скриншот области", "Capture region"), "Ico.Camera", () => _ = TakeRegionScreenshotAsync());
        Add(new TrExtension("Папка с записями", "Recordings folder"), "Ico.FolderOpen", OpenRecordingsFolder);
        menu.Items.Add(new Separator { Style = (Style)Resources["TrayMenuSeparator"] });
        Add(new TrExtension("Выход", "Exit"), "Ico.X", ExitApp, "RecBrush");

        _tray = new TaskbarIcon
        {
            ToolTipText = "Aura",
            ContextMenu = menu,
            MenuActivation = H.NotifyIcon.Core.PopupActivationMode.RightClick
        };
        _tray.TrayLeftMouseUp += (_, _) => ShowMainWindow();

        // Меню открываем сами: у иконки в трее нет окна-владельца, и без
        // явного показа с курсора правый клик не давал вообще ничего.
        _tray.TrayRightMouseUp += (_, _) =>
        {
            UpdateTray();
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
            // Меню закрывается по клику мимо, только если владелец активен
            menu.Focus();
        };

        TryLoadTrayIconFromFile();
        TryCreateTray(attempt: 1);
    }

    /// <summary>
    /// HICON для трея задаём СИНХРОННО, из .ico напрямую.
    ///
    /// ПОЧЕМУ. H.NotifyIcon принимает IconSource и превращает его в HICON асинхронно
    /// (ToIconAsync). Если к моменту Create превращение не случилось, Shell_NotifyIcon
    /// получает hIcon = 0 и отказывает — и все последующие попытки тоже, пока Icon
    /// остаётся нулём. В логе это ровно «TryCreate failed.» на каждом запуске, хотя
    /// проба чистого Shell_NotifyIcon на этой же машине проходит успешно.
    /// </summary>
    private void TryLoadTrayIconFromFile(int size = 32)
    {
        if (_tray is null) return;
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico");
            nint handle = LoadImage(0, path, ImageIcon, size, size, LoadFromFile);
            if (handle == 0)
            {
                Log.Warn("App", $"Значок tray.ico не загрузился для трея " +
                                $"(ошибка {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
                return;
            }
            nint previous = _trayIconHandle;
            _trayIconHandle = handle;
            _tray.TrayIcon.Icon = handle;
            if (previous != 0 && previous != handle)
                DestroyIcon(previous);
        }
        catch (Exception ex)
        {
            Log.Warn("App", $"Значок для трея не подготовлен: {ex.Message}");
        }
    }

    private nint _trayIconHandle;

    private const uint ImageIcon = 1;
    private const uint LoadFromFile = 0x00000010;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadImage(nint instance, string name, uint type, int cx, int cy, uint load);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    /// <summary>
    /// Сколько раз пробуем создать значок, прежде чем сдаться.
    ///
    /// Было 8 (около полутора минут), и в логе это видно: при старте во время игры
    /// оболочка отказывает все восемь раз — «Область уведомлений ещё не готова
    /// (TryCreate failed.)» — и приложение живёт без значка до перезапуска. Полный
    /// экран, ранний автозапуск и перезагрузка оболочки могут занимать минуты,
    /// поэтому ждём дольше: 20 попыток с потолком паузы в 30 с — это около восьми минут.
    /// </summary>
    private const int TrayAttempts = 20;

    /// <summary>
    /// Создать значок в трее, повторяя попытки с растущей паузой.
    ///
    /// ЗАЧЕМ. При автозапуске по входу в систему приложение стартует раньше
    /// оболочки: области уведомлений ещё нет, и Shell_NotifyIcon отвечает отказом —
    /// H.NotifyIcon превращает его в «TryCreate failed». Раньше это исключение
    /// вылетало из OnStartup и обрывало ВЕСЬ остаток запуска: ни окна, ни движка,
    /// процесс просто завершался. Explorer поднимается за секунды, поэтому
    /// достаточно подождать и попробовать снова.
    /// </summary>
    private void TryCreateTray(int attempt)
    {
        try
        {
            _tray!.ForceCreate();
            UpdateTray();
            Log.Info("App", $"Значок в трее создан с попытки {attempt}; окно 0x{_tray.TrayIcon.WindowHandle:X}");
            return;
        }
        catch (Exception ex)
        {
            // В лог — тип, код и состояние значка: по «TryCreate failed.» ничего не
            // понять, а по окну/HICON/окну сообщений видно, чего именно не хватило.
            if (attempt == 1)
                Log.Warn("App", $"Область уведомлений ещё не готова ({ex.GetType().Name}: {ex.Message}" +
                                $", 0x{ex.HResult:X8}); окно 0x{_tray?.TrayIcon.WindowHandle:X}, " +
                                $"HICON 0x{_tray?.TrayIcon.Icon:X}, окно сообщений {_tray?.TrayIcon.MessageWindow.IsCreated} " +
                                "— повторю попытки");

            if (attempt >= TrayAttempts)
            {
                Log.Error("App", $"Значок в трее так и не создался за {TrayAttempts} попыток " +
                                 $"({ex.GetType().Name}: {ex.Message}, 0x{ex.HResult:X8}) — " +
                                 "приложение работает без него");
                return;
            }

            // 1, 2, 4, 8… но не дольше полуминуты между попытками
            var delay = TimeSpan.FromSeconds(Math.Min(30, 1 << (attempt - 1)));
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = delay };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                TryCreateTray(attempt + 1);
            };
            timer.Start();
        }
    }

    /// <summary>Трей показывает реальное состояние: подсказка и пункты меню.</summary>
    private void UpdateTray()
    {
        if (_tray is null) return;
        var engine = Services.Engine;
        bool running = engine.ReplayActive;

        // Shell_NotifyIcon может отказать после перезапуска Explorer или потери
        // значка. Это сбой оболочки, а не захвата: исключение из StateChanged
        // иначе доходит до StartLocked и останавливает уже запущенный конвейер.
        try
        {
            _tray.ToolTipText = engine.State == EngineState.CaptureBlocked
                              ? Loc.Text("Aura: захват не восстановился — сохраните повтор", "Aura · capture blocked, save your replay")
                              : engine.IsRecordingToFile ? Loc.Text("Aura: идёт запись", "Aura · recording")
                              : running ? Loc.Text("Aura: повтор пишется", "Aura · buffering replay") : Loc.Text("Aura: выключено", "Aura · off");
        }
        catch (InvalidOperationException ex)
        {
            Log.Warn("App", $"Не удалось обновить подсказку значка в трее: {ex.Message}");
        }
        if (_trayToggle is not null) _trayToggle.Header = running ? Loc.Text("Выключить повтор", "Disable replay") : Loc.Text("Включить повтор", "Enable replay");
        // Сохранить накопленный повтор можно и в терминальной блокировке: именно
        // для этого этап её и вводит. Раньше пункт включался только в Running.
        if (_traySave is not null) _traySave.IsEnabled = engine.ReplayBufferAvailable;
    }

    /// <summary>
    /// Ждём сигнала от новых копий приложения в фоне: именованное событие работает
    /// и при спрятанном окне, и когда окна ещё нет (запуск свёрнутым в трей).
    /// </summary>
    private void StartShowWindowListener()
    {
        if (!_devInstance)
        {
            try { _showWindowSignal = AppSignals.CreateEvent(ShowWindowEventName); }
            catch (Exception ex) { Log.Warn("App", $"Сигнал показа окна недоступен: {ex.Message}"); }

            if (_showWindowSignal is not null) new Thread(() =>
            {
                while (true)
                {
                    try { _showWindowSignal.WaitOne(); } catch { return; }
                    Services.Ui.Enqueue(ShowMainWindow);
                }
            })
            { IsBackground = true, Name = "ShowWindowSignal" }.Start();
        }

        // Штатный выход по просьбе снаружи (Aura.exe --quit): установщик и проверки
        EventWaitHandle quit;
        try { quit = _devInstance ? new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName + ".dev") : AppSignals.CreateEvent(QuitEventName); }
        catch (Exception ex) { Log.Warn("App", $"Сигнал выхода недоступен: {ex.Message}"); return; }
        new Thread(() =>
        {
            try { quit.WaitOne(); } catch { return; }
            Log.Info("App", "Выход по просьбе снаружи (--quit)");
            Services.Ui.Enqueue(ExitApp);
        })
        { IsBackground = true, Name = "QuitSignal" }.Start();
    }

    public void ShowMainWindow() => Services.Ui.Enqueue(() =>
    {
        // Страховка на случай, если окно всё же оказалось закрытым: показать такое
        // нельзя, WPF бросает исключение прямо из обработчика сообщения окна — оно
        // не проходит через диспетчер и убивает процесс. Проверяем и пересоздаём.
        if (_main is not null && IsClosed(_main)) _main = null;

        _main ??= new MainWindow();
        MainWindow = _main;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();

        // Спрятанное окно после Activate остаётся за активным (обычно за игрой) —
        // поднимаем его явно.
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_main).Handle;
            Core.Interop.NativeMethods.ShowWindow(hwnd, Core.Interop.NativeMethods.SW_RESTORE);
            Core.Interop.NativeMethods.SetForegroundWindow(hwnd);
        }
        catch { }

        // Запуск свёрнутым в трей — обычное дело (автозапуск вместе с Windows), и
        // «что нового» ждёт здесь: показывать список поверх игры незачем.
        ShowChangelogIfUpdated();
    });

    /// <summary>Закрыто ли окно: у WPF нет публичного признака, спрашиваем по-другому.</summary>
    private static bool IsClosed(Window window)
    {
        try
        {
            // У закрытого окна источник представления уже уничтожен, а хендл сброшен.
            var source = System.Windows.PresentationSource.FromVisual(window);
            if (source is not null) return false;
            return new System.Windows.Interop.WindowInteropHelper(window).Handle == IntPtr.Zero
                   && !window.IsLoaded;
        }
        catch { return true; }
    }

    /// <summary>Когда в последний раз показывали уведомление о сбое интерфейса.</summary>
    private static DateTime _lastUiFailureShown = DateTime.MinValue;

    /// <summary>
    /// Сказать пользователю, что действие не выполнилось, и куда смотреть.
    /// Само уведомление тоже может упасть — тогда остаёмся с записью в логе,
    /// но процесс не роняем: мы уже внутри обработчика последнего рубежа.
    /// </summary>
    private static void ReportUiFailure(Exception ex)
    {
        try
        {
            if ((DateTime.UtcNow - _lastUiFailureShown).TotalSeconds < 30) return;
            _lastUiFailureShown = DateTime.UtcNow;

            Services.Notifications.Show(NotificationKind.Warning,
                Loc.Text("Действие не выполнилось", "Action failed"),
                (Loc.English ? $"{ex.Message} · See the log in App → Open logs folder" : $"{ex.Message} · подробности в логе (Настройки → Открыть логи)"));
        }
        catch (Exception inner)
        {
            Log.Warn("App", $"Не удалось показать уведомление о сбое: {inner.Message}");
        }
    }

    /// <summary>
    /// Выход из приложения. Каждый шаг разбора — в своём try/catch.
    ///
    /// ЗАЧЕМ. Раньше обёрнут был только MFShutdown, а Engine.Dispose и Hotkeys.Dispose
    /// шли голыми. Исключение при остановке конвейера улетало в глобальный обработчик,
    /// тот ставил Handled = true, и до Environment.Exit(0) дело не доходило: приложение
    /// оставалось жить с полуразобранным движком, а «Выход» переставал работать вовсе.
    /// Выход обязан доводиться до конца, чем бы ни закончился любой отдельный шаг.
    /// </summary>
    public void ExitApp()
    {
        Step("автозапуск", () => _autostartCts.Cancel());
        Step("плагины", Services.Plugins.Dispose);
        Step("настройки", () => Services.Settings.FlushDeferred());
        Step("события системы", () => Services.Activity.Dispose());
        Step("слежение за папкой", () => Services.Storage.Dispose());
        Step("хоткеи", () => Services.Hotkeys.Dispose());
        Step("движок", () => Services.Engine.Dispose());
        Step("значок в трее", () =>
        {
            _tray?.Dispose();
            if (_trayIconHandle != 0)
            {
                DestroyIcon(_trayIconHandle);
                _trayIconHandle = 0;
            }
        });
        Step("Media Foundation", () => MediaFactory.MFShutdown());

        // Environment.Exit убивает фоновый поток лога на месте — сначала даём ему
        // дописать хвост, иначе итоги остановки конвейера до диска не доезжают.
        Step("лог", Log.Shutdown);
        Environment.Exit(0);

        static void Step(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { Log.Error("App", $"Выход, шаг «{what}»: {ex.Message}"); }
        }
    }
}
