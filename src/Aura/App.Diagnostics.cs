using System.Windows;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura;

public partial class App
{
    private static bool IsHeadlessCheck(string[] args) =>
        args.Contains("--snapshot") || args.Contains("--selftest-record") ||
        args.Contains("--selftest-replay") || args.Contains("--whatsnew-test") ||
        args.Contains("--selftest-saves") || args.Contains("--editor-seek-test");

    // Вызывается исключительно для отдельного экземпляра --dev.
    private bool StartDiagnostics(string[] args)
    {
        ConfigureEncoderChecks(args);
        StartRecordingCheck(args);
        StartReplayChecks(args);
        return TryRunViewCheck(args);
    }

    private static void ConfigureEncoderChecks(string[] args)
    {
        // --selftest-freeze N: через N секунд остановить все потоки процесса на 7 с,
        // как при зависании системы (сторож энкодера не должен принять это за NVENC)
        int freezeArg = Array.IndexOf(args, "--selftest-freeze");
        if (freezeArg >= 0 && freezeArg + 1 < args.Length &&
            int.TryParse(args[freezeArg + 1], out int freezeAfter))
            new Thread(() => Core.Diagnostics.ProcessFreeze.Run(freezeAfter * 1000, 7000)) { IsBackground = true }.Start();

        // --selftest-encoder-stall N: через N секунд NVENC молчит 8 с (сторож энкодера)
        int stallArg = Array.IndexOf(args, "--selftest-encoder-stall");
        if (stallArg >= 0 && stallArg + 1 < args.Length &&
            int.TryParse(args[stallArg + 1], out int stallAfter))
            _ = Task.Run(async () =>
            {
                await Task.Delay(stallAfter * 1000);
                Log.Info("SelfTest", "NVENC замолкает на 8 с");
                Core.Encoding.VideoEncoder.TestStallMs = 8000;
            });

        // --selftest-kill-encoder N: через N секунд убить хост NVENC снаружи, как при
        // падении драйвера: повтор обязан продолжиться с новым хостом
        int killArg = Array.IndexOf(args, "--selftest-kill-encoder");
        if (killArg >= 0 && killArg + 1 < args.Length &&
            int.TryParse(args[killArg + 1], out int killAfter) && killAfter > 0)
            _ = Task.Run(async () =>
            {
                // --selftest-kill-repeat K: убить K раз с тем же шагом
                int repeatArg = Array.IndexOf(args, "--selftest-kill-repeat");
                int repeats = repeatArg >= 0 && repeatArg + 1 < args.Length && int.TryParse(args[repeatArg + 1], out int r) ? r : 1;
                for (int k = 0; k < repeats; k++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(killAfter));
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    using var self = System.Diagnostics.Process.GetCurrentProcess();
                    Log.Info("SelfTest", $"Перед остановкой {k + 1}: частная память Aura {self.PrivateMemorySize64 >> 20} МБ, " +
                                         $"куча {GC.GetTotalMemory(false) >> 20} МБ");
                    Core.Diagnostics.MemoryMap.Log($"Перед остановкой {k + 1}");
                    WithEncoderHost(host =>
                    {
                        Log.Info("SelfTest", $"Остановка хоста NVENC PID {host.Id}");
                        host.Kill();
                    });
                }
            });
    }

    // На машине могут одновременно работать разные экземпляры Aura. Используем
    // только PID активного конвейера и перепроверяем его поколение после открытия.
    private static void WithEncoderHost(Action<System.Diagnostics.Process> action)
    {
        if (Services.Engine.CurrentVideo is not { EncoderHostPid: int pid } capture) return;
        try
        {
            using var host = System.Diagnostics.Process.GetProcessById(pid);
            string expected = Path.Combine(AppContext.BaseDirectory, "Aura.EncoderHost.exe");
            if (!string.Equals(host.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase) ||
                Services.Engine.CurrentVideo is not { } current || current.Generation != capture.Generation ||
                current.EncoderHostPid != pid || host.HasExited) return;
            action(host);
        }
        catch (Exception ex) { Log.Warn("SelfTest", $"Хост NVENC {pid}: {ex.Message}"); }
    }

    private void StartRecordingCheck(string[] args)
    {
        // --selftest-record N: записать N секунд в файл без повтора и выйти. Только
        // для проверки конвейера записи без рук (--dev и своя папка данных).
        int selfTestArg = Array.IndexOf(args, "--selftest-record");
        if (selfTestArg >= 0 && selfTestArg + 1 < args.Length &&
            int.TryParse(args[selfTestArg + 1], out int selfTestSeconds))
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1000);
                // Из потока интерфейса, как при нажатии кнопки: из пула потоков
                // (MTA) проверка не ловила ошибки, которые бывают только в STA.
                Current.Dispatcher.Invoke(SafeStartRecording);
                Log.Info("SelfTest", $"запись идёт: {Services.Engine.IsRecordingToFile}, повтор: {Services.Engine.ReplayActive}, " +
                                     $"конвейер: {Services.Engine.State}");
                if (args.Contains("--selftest-replay-during"))
                {
                    await Task.Delay(selfTestSeconds * 500);
                    Current.Dispatcher.Invoke(SafeStartEngine);
                    Log.Info("SelfTest", $"включил повтор посреди записи: повтор {Services.Engine.ReplayActive}");
                    await Task.Delay(selfTestSeconds * 500);
                }
                else if (args.Contains("--selftest-replay-toggle"))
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
                else if (args.Contains("--selftest-reconfig"))
                {
                    // Контроллер нагрузки NVENC: посреди записи снять второй проход, потом AQ
                    await Task.Delay(selfTestSeconds * 333);
                    Services.Engine.ReconfigureNvencForTest(0, true);
                    await Task.Delay(selfTestSeconds * 333);
                    Services.Engine.ReconfigureNvencForTest(0, false);
                    await Task.Delay(selfTestSeconds * 334);
                }
                else if (args.Contains("--selftest-update-guard") || args.Contains("--selftest-discard"))
                {
                    // Старое имя параметра оставлено для совместимости со стендом.
                    await Task.Delay(selfTestSeconds * 1000);
                    if (Current.Dispatcher.Invoke(() => Installation.CanInstall))
                        throw new InvalidOperationException("Обновление разрешено во время записи.");
                    Log.Info("SelfTest", "Обновление отложено, запись будет сохранена");
                }
                else if (args.Contains("--selftest-format-change"))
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
    }

    private void StartReplayChecks(string[] args)
    {
        // --selftest-saves N: повтор и N сохранений подряд раз в 4 с; после каждого
        // память процесса и хоста NVENC — проверка, что сохранения выходят на плато
        int savesArg = Array.IndexOf(args, "--selftest-saves");
        if (savesArg >= 0 && savesArg + 1 < args.Length &&
            int.TryParse(args[savesArg + 1], out int saveCount))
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
                    long hostBytes = 0;
                    WithEncoderHost(host => hostBytes = host.PrivateMemorySize64);
                    Log.Info("SelfTest", $"сохранение {i}: сохранено {saved}, частная память Aura {self.PrivateMemorySize64 >> 20} МБ, " +
                                         $"рабочий набор {self.WorkingSet64 >> 20} МБ, хост NVENC {hostBytes >> 20} МБ, " +
                                         $"управляемая куча {GC.GetTotalMemory(false) >> 20} МБ");
                }
                Current.Dispatcher.Invoke(ExitApp);
            });
        }

        // --selftest-replay N: включить повтор, через N секунд сохранить клип и выйти
        int replayTestArg = Array.IndexOf(args, "--selftest-replay");
        if (replayTestArg >= 0 && replayTestArg + 1 < args.Length &&
            int.TryParse(args[replayTestArg + 1], out int replayTestSeconds))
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
    }

    private bool TryRunViewCheck(string[] args)
    {
        // --editor-seek-test файл папка: перемотки в редакторе за пределами экрана
        int seekTest = Array.IndexOf(args, "--editor-seek-test");
        if (seekTest >= 0 && seekTest + 2 < args.Length)
        {
            string clip = args[seekTest + 1], outDir = args[seekTest + 2];
            Services.Ui.Enqueue(() =>
            {
                try { Views.ClipEditorWindow.RunSeekSelfTest(clip, outDir); }
                catch (Exception ex) { Log.Error("SelfTest", ex); }
                ExitApp();
            });
            return true;
        }

        // --whatsnew-test: проиграть ролик «что нового» за пределами экрана без звука
        if (args.Contains("--whatsnew-test"))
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
            return true;
        }

        // --snapshot файл.png — снимок вёрстки без экрана: окно открывается за его
        // пределами и без фокуса (не мешает игре или работе), рисуется в картинку,
        // и приложение закрывается. Только вместе с --dev.
        int snapArg = Array.IndexOf(args, "--snapshot");
        if (snapArg >= 0 && snapArg + 1 < args.Length)
        {
            int clipArg = Array.IndexOf(args, "--editor");
            Window target = clipArg >= 0 && clipArg + 1 < args.Length
                ? Views.ClipEditorWindow.CreateForSnapshot(args[clipArg + 1])
                : args.Contains("--toast") ? SnapshotToast()
                : args.Contains("--whatsnew") && Views.WhatsNewVideo.FileFor(Core.SystemIntegration.UpdateService.CurrentVersion) is { } whatsNew
                    ? Views.WhatsNewVideo.Create(whatsNew)
                : args.Contains("--changelog")
                    ? Views.Dialogs.CreateChangelogWindow(Core.SystemIntegration.Changelog.Entries.Take(1).ToList())
                    : EnsureMainWindow();
            SnapshotAndExit(target, args[snapArg + 1]);
            return true;
        }
        return false;
    }
}
