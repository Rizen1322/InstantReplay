using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using NAudio.Wave;
using NLayer.NAudioSupport;
using Aura.Core.SystemIntegration;

namespace InstantReplaySetup;

public partial class MainWindow : Window
{
    private const string AppName = "Aura";
    private const string ExeName = "Aura.exe";
    private const string ProcessName = "Aura";
    private const string UninstallerName = "AuraUninstall.exe";
    private const string InstallMarkerName = ".aura-install-root";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Aura";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    // Имя файла установщика (InstantReplaySetup.exe) менять НЕЛЬЗЯ: установленные
    // версии 1.0.x ищут в релизе именно его. Всё остальное — папки, ярлыки, процесс,
    // задача автозапуска — переезжает на Aura, а старые следы убираются.
    private const string OldAppName = "Instant Replay";
    private const string OldProcessName = "InstantReplay";
    private const string OldUninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\InstantReplay";

    // Sparse-пакет: даёт приложению package identity, без которой Windows не отдаёт
    // право graphicsCaptureWithoutBorder и рисует жёлтую рамку поверх записи.
    // Файлы приложения он не содержит — только манифест, а внешним расположением
    // назначается папка app\. Имя должно совпадать с Identity/@Name в манифесте
    // пакета и с packageName в app.manifest приложения.
    private const string IdentityPackageFile = "Aura.Identity.msix";

    private readonly InstallerAudioState _audioState = new();
    private Stream? _musicStream;
    private Mp3FileReaderBase? _musicReader;
    private WaveOutEvent? _music;

    // Снимаются с UI ДО фоновой работы: PathBox трогать из другого потока нельзя
    private string _root = "", _appDir = "", _mainExe = "";
    private bool _autostartWarning;
    private InstallOperation? _operation;
    private readonly List<string> _cleanupWarnings = [];

    /// <summary>
    /// Папка установки по умолчанию: Program Files. Раньше Aura ставилась в
    /// %LocalAppData%\Programs, куда может писать любая программа пользователя,
    /// а сама Aura работает от администратора и стартует задачей с наивысшими
    /// правами. Подменённый там Aura.exe или подложенная рядом DLL получили бы
    /// права администратора без запроса UAC.
    /// </summary>
    private static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Aura");

    /// <summary>Установка лежит в папке пользователя, откуда её нужно перенести.</summary>
    private static bool IsUserWritableLocation(string root)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string full = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        return full.StartsWith(local.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(roaming.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(profile.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private void SnapshotPaths()
    {
        _root = PathBox.Text.Trim();
        _appDir = Path.Combine(_root, "app");
        _mainExe = Path.Combine(_appDir, ExeName);
    }

    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) => StopMusic();
        PathBox.Text = DefaultRoot;

        long payload = GetPayloadSize();
        SizeText.Text = payload > 0 ? $"потребуется ~{payload * 2.2 / (1024 * 1024):0} МБ" : "";

        if (App.SnapshotPath is { } snapshot) { Snapshot(snapshot); return; }
        if (App.UpdateMode) { StartUpdate(); return; }

        StartMusic();

        if (App.UninstallMode) SwitchToUninstall();
        else if (InstallerSettings.PreviousAutostart(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Log) is bool previous)
            Autostart.IsChecked = previous;
    }

    // ---------------- Тихое обновление ----------------

    /// <summary>
    /// Режим «/update &lt;папка&gt;»: без музыки, вопросов и кнопок — сразу ставим новую
    /// версию в ту же папку и запускаем приложение. Ярлыки и запись в реестре
    /// обновляются попутно (пути те же), настройки и записи не трогаются.
    /// </summary>
    private async void StartUpdate()
    {
        if (!string.IsNullOrWhiteSpace(App.UpdateTarget))
            PathBox.Text = IsUserWritableLocation(App.UpdateTarget!) ? DefaultRoot : App.UpdateTarget!;
        SnapshotPaths();

        Title = "Обновление Aura";
        TitleMode.Text = "обновление";
        ProgressTitle.Text = "Обновление…";
        PageOptions.Visibility = Visibility.Collapsed;
        PageProgress.Visibility = Visibility.Visible;
        if (await RunInstallationAsync(desktop: false, autostart: null))
            LaunchInstalled();
        if (IsLoaded) Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_operation is { } operation)
        {
            e.Cancel = true;
            ProgressStatus.Text = operation.RequestClose()
                ? "Отмена операции…"
                : "Закроем окно после завершения операции…";
        }
        base.OnClosing(e);
    }

    private async Task<bool> RunInstallationAsync(bool desktop, bool? autostart)
    {
        _cleanupWarnings.Clear();
        var operation = _operation = new InstallOperation();
        try
        {
            await Task.Run(() => DoInstall(operation, desktop, autostart));
            return !operation.CloseRequested;
        }
        catch (OperationCanceledException) when (operation.CloseRequested)
        {
            TryRestartPrevious(operation);
            return false;
        }
        catch (Exception ex)
        {
            Log($"Установка Aura: {ex}");
            TryRestartPrevious(operation);
            MessageBox.Show(this, ex.Message, operation.Committed
                ? "Aura установлена, но не все дополнительные действия выполнены"
                : App.UpdateMode ? "Ошибка обновления" : "Ошибка установки", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _operation = null;
            if (_cleanupWarnings.Count > 0)
                MessageBox.Show(this, string.Join("\n\n", _cleanupWarnings), "Очистка файлов установки Aura",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            if (operation.CloseRequested) Close();
        }
    }

    private void CleanupWarning(string text)
    {
        Log(text);
        _cleanupWarnings.Add(text);
    }

    private void TryRestartPrevious(InstallOperation operation)
    {
        if (operation.PreviousExecutable is not { } previous || InstallTransaction.IsPending(_root)) return;
        try
        {
            if (File.Exists(previous) && Aura.Core.Tools.ExecutableTrust.IsProtected(previous))
                Launch(previous);
        }
        catch (Exception ex) { Log($"Не удалось запустить прежнюю Aura: {ex.Message}"); }
    }

    private static void Launch(string executable)
    {
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = true
        }) ?? throw new IOException("Windows не запустила приложение.");
    }

    private void LaunchInstalled()
    {
        try { Launch(_mainExe); }
        catch (Exception ex)
        {
            Log($"Не удалось запустить установленную Aura: {ex.Message}");
            MessageBox.Show(this, $"Aura установлена, но не запустилась:\n\n{ex.Message}\n\nОткройте её вручную:\n{_mainExe}",
                "Запуск Aura", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------- Музыка ----------------

    /// <summary>Снимок вёрстки: окно за пределами экрана, без фокуса, потом выход.</summary>
    private void Snapshot(string path)
    {
        if (App.UninstallMode) SwitchToUninstall();
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -32000;
        Top = -32000;
        ContentRendered += async (_, _) =>
        {
            await Task.Delay(800);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)ActualWidth, (int)ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render((System.Windows.Media.Visual)Content);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) encoder.Save(file);
            Environment.Exit(0);
        };
    }

    private void StartMusic()
    {
        try
        {
            _musicStream = OpenResource("setup_music.mp3");
            if (_musicStream is null) return;

            var builder = new Mp3FileReaderBase.FrameDecompressorBuilder(
                waveFormat => new Mp3FrameDecompressor(waveFormat));
            _musicReader = new Mp3FileReaderBase(_musicStream, builder);
            var output = new WaveOutEvent { Volume = (float)_audioState.Volume };
            output.PlaybackStopped += (_, e) => Dispatcher.BeginInvoke(() =>
            {
                if (_music is null || _musicReader is null) return;
                if (e.Exception is not null)
                {
                    Log($"Музыка установщика: {e.Exception.Message}");
                    return;
                }

                try
                {
                    _musicReader.Position = 0;
                    _music.Play();
                }
                catch (Exception ex) { Log($"Повтор музыки установщика: {ex.Message}"); }
            });
            _music = output;
            output.Init(_musicReader);
            output.Play();
        }
        catch (Exception ex)
        {
            Log($"Музыка установщика: {ex.Message}");
            StopMusic();
        }
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _audioState.ToggleMute();
        // Глифы Segoe Fluent Icons: E74F динамик перечёркнут, E767 динамик со звуком.
        MuteBtn.Content = _audioState.IsMuted ? "" : "";
        if (_music is not null) _music.Volume = (float)_audioState.Volume;
    }

    private void StopMusic()
    {
        var output = _music;
        var reader = _musicReader;
        var stream = _musicStream;
        _music = null;
        _musicReader = null;
        _musicStream = null;

        // Сбой устройства не должен помешать закрыть декодер и поток ресурса.
        Exception? firstFailure = null;
        if (output is not null)
        {
            Release(output.Stop);
            Release(output.Dispose);
        }
        if (reader is not null) Release(reader.Dispose);
        if (stream is not null) Release(stream.Dispose);
        if (firstFailure is not null) Log($"Завершение музыки установщика: {firstFailure.Message}");

        void Release(Action close)
        {
            try { close(); }
            catch (Exception ex) { firstFailure ??= ex; }
        }
    }

    // ---------------- Ресурсы ----------------

    private static Stream? OpenResource(string nameEndsWith)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? res = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(nameEndsWith, StringComparison.OrdinalIgnoreCase));
        return res is null ? null : asm.GetManifestResourceStream(res);
    }

    private static long GetPayloadSize()
    {
        using var s = OpenResource("payload.zip");
        return s?.Length ?? 0;
    }

    // ---------------- Установка ----------------

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Папка установки" };
        if (dlg.ShowDialog() == true)
            PathBox.Text = Path.Combine(dlg.FolderName, "Aura");
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        SnapshotPaths();
        if (string.IsNullOrWhiteSpace(_root)) return;

        PageOptions.Visibility = Visibility.Collapsed;
        PageProgress.Visibility = Visibility.Visible;

        bool desktop = DesktopShortcut.IsChecked == true;
        bool autostart = Autostart.IsChecked == true;

        if (await RunInstallationAsync(desktop, autostart))
        {
            DoneText.Text = $"Aura установлена в\n{_root}";
            if (_autostartWarning)
                MessageBox.Show(this, "Не удалось настроить автозапуск. Проверьте его в настройках Aura.",
                    "Автозапуск Aura", MessageBoxButton.OK, MessageBoxImage.Warning);
            PageProgress.Visibility = Visibility.Collapsed;
            PageDone.Visibility = Visibility.Visible;
        }
        else
        {
            PageProgress.Visibility = Visibility.Collapsed;
            PageOptions.Visibility = Visibility.Visible;
        }
    }

    private void DoInstall(InstallOperation operation, bool desktopShortcut, bool? autostart)
    {
        using var exclusive = InstallOperation.AcquireExclusive();
        operation.CheckCancellation();
        // Даже восстановление оборванной установки может менять существующие
        // файлы. Сначала полностью читаем и проверяем именно встроенный архив.
        SetStatus("Проверка поставки…", 1);
        using var payload = InstallerPayloadVerification.OpenEmbedded();
        InstallerPayloadVerification.VerifyEmbedded(payload);
        operation.CheckCancellation();
        _autostartWarning = false;
        _root = Path.GetFullPath(_root);
        _appDir = Path.Combine(_root, "app");
        _mainExe = Path.Combine(_appDir, ExeName);
        var previousRoots = FindPreviousRoots();
        ValidateInstallTarget();

        string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura");
        var roots = previousRoots.Append(_root).ToArray();
        PrepareForReplacement(operation, profile, roots);
        InstallAndRegister(operation, roots, desktopShortcut, payload);
        FinishInstallation(previousRoots);
        ConfigureAutostart(profile, autostart);
        SetStatus("Готово", 100);
    }

    private void ValidateInstallTarget()
    {
        if (InstallTransaction.IsPending(_root))
        {
            InstallShutdown.EnsureClosed([_root]);
            InstallTransaction.Recover(_root, CleanupWarning);
            Log("Восстановлена версия после прерванной установки.");
        }
        bool migrating = App.UpdateMode && !string.IsNullOrWhiteSpace(App.UpdateTarget) &&
            !Path.TrimEndingDirectorySeparator(Path.GetFullPath(App.UpdateTarget!))
                .Equals(Path.TrimEndingDirectorySeparator(_root), StringComparison.OrdinalIgnoreCase);
        if (migrating)
        {
            InstallTransaction.RejectLinks(App.UpdateTarget!);
            InstallTransaction.RejectLinks(Path.Combine(App.UpdateTarget!, "app"));
        }
        if (InstallTransaction.IsLegacyInstallRoot(_root)) InstallTransaction.EnsureMarker(_root);
        if (App.UpdateMode && !migrating) InstallTransaction.ValidateUpdateRoot(_root);
        InstallTransaction.ValidateTargetRoot(_root);
    }

    private void PrepareForReplacement(InstallOperation operation, string profile, string[] roots)
    {
        SetStatus("Подготовка…", 2);
        operation.CheckCancellation();
        // Первичная проверка до запроса выхода. Окончательная после завершения
        // всех сохранений и переноса старого профиля. Диагностика нужна один раз.
        InstallerSettings.CheckStorageFolders(profile, roots);
        foreach (string root in roots) InstalledFiles.Inspect(Path.Combine(root, "app"));

        SetStatus("Ожидание выхода Aura…", 3);
        operation.RememberClosed(InstallShutdown.Close(roots));
        operation.CheckCancellation();
        foreach (string root in roots) InstalledFiles.Inspect(Path.Combine(root, "app"));
        InstallerSettings.MigrateFromInstantReplay(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Log);
        InstallerSettings.CheckStorageFolders(profile, roots, Log);

        Directory.CreateDirectory(_root);
        HardenDirectory(_root);
        InstallTransaction.EnsureMarker(_root);
    }

    private void InstallAndRegister(InstallOperation operation, string[] roots, bool desktopShortcut, Stream payload)
    {
        using var transaction = new InstallTransaction(_root, CleanupWarning);
        long bytes = transaction.Stage(payload, operation, (done, total) =>
            SetStatus($"Распаковка файлов… {done} из {total}", 4 + done * 82.0 / total));

        // За время распаковки пользователь мог снова открыть приложение.
        InstallShutdown.EnsureClosed(roots);
        operation.BeginCommit();
        transaction.Install();
        using var registration = new InstallRegistration();
        try
        {
            RegisterInstallation(registration, desktopShortcut, bytes);
            transaction.Complete();
        }
        catch (Exception ex)
        {
            // Зафиксировать причину до отката, который сам может закончиться ошибкой.
            Log($"Регистрация новой версии Aura: {ex}");
            throw;
        }
        registration.Complete();
        operation.Complete();
    }

    private void FinishInstallation(IEnumerable<string> previousRoots)
    {
        // Старую регистрацию, ярлыки и необязательный пакет меняем лишь после
        // успешной смены версии. Они не должны ломать откат исполняемых файлов.
        RemoveOldTraces();
        TryDelete(Path.Combine(_root, "Uninstall.exe"));
        SetStatus("Регистрация пакета identity…", 97);
        RegisterIdentityPackage();
        foreach (string old in previousRoots)
        {
            SetStatus("Удаление прежней установки…", 99);
            try { RemovePreviousRoot(old); }
            catch (Exception ex) { CleanupWarning($"Прежняя установка сохранена в {old}: {ex.Message}"); }
        }
    }

    private void ConfigureAutostart(string profile, bool? autostart)
    {
        try
        {
            InstallerSettings.ApplyAutostart(profile, autostart, enabled =>
            {
                new WindowsStartupTask().Apply(enabled, _mainExe);
                using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                run?.DeleteValue(OldProcessName, throwOnMissingValue: false);
                run?.DeleteValue(ProcessName, throwOnMissingValue: false);
            });
        }
        catch (Exception ex)
        {
            Log($"Не удалось настроить автозапуск: {ex}");
            _autostartWarning = true;
        }
    }

    private void RegisterInstallation(InstallRegistration registration, bool desktopShortcut, long bytes)
    {
        SetStatus("Создание ярлыков…", 90);
        string startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs");
        registration.Shortcut(Path.Combine(startMenu, $"{AppName}.lnk"), CreateShortcut);
        string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppName}.lnk");
        if (desktopShortcut || File.Exists(desktop)) registration.Shortcut(desktop, CreateShortcut);

        SetStatus("Регистрация…", 95);
        string uninstaller = Path.Combine(_appDir, UninstallerName);
        if (!File.Exists(uninstaller)) throw new InvalidOperationException($"В поставке нет {UninstallerName}");
        registration.RegistryValues(UninstallKey, new Dictionary<string, object>
        {
            ["DisplayName"] = AppName,
            ["DisplayVersion"] = InstalledVersion(),
            ["Publisher"] = AppName,
            ["DisplayIcon"] = _mainExe,
            ["InstallLocation"] = _root,
            ["UninstallString"] = $"\"{uninstaller}\"",
            ["NoModify"] = 1,
            ["NoRepair"] = 1,
            ["EstimatedSize"] = (int)(bytes / 1024)
        });
    }

    private List<string> FindPreviousRoots()
    {
        var candidates = new List<string?> { App.UpdateTarget };
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            foreach (var name in new[] { UninstallKey, OldUninstallKey })
            {
                using var key = hive.OpenSubKey(name);
                candidates.Add(key?.GetValue("InstallLocation") as string);
            }
        string programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        candidates.Add(Path.Combine(programs, AppName));
        candidates.Add(Path.Combine(programs, OldProcessName));
        return InstallTransaction.PreviousRoots(_root, candidates);
    }

    private static void RemovePreviousRoot(string root)
    {
        string fullRoot = Path.GetFullPath(root);
        if (Directory.GetParent(fullRoot) is null) throw new IOException("Недопустимая папка установки.");
        InstallTransaction.RejectLinks(fullRoot);
        string app = Path.Combine(fullRoot, "app");
        InstallTransaction.RejectLinks(app);
        InstallShutdown.EnsureClosed([fullRoot]);
        InstalledFiles.Inspect(app).Delete();
        TryDelete(Path.Combine(fullRoot, "Uninstall.exe"));
        TryDelete(Path.Combine(fullRoot, InstallMarkerName));
        if (Directory.Exists(fullRoot) && !Directory.EnumerateFileSystemEntries(fullRoot).Any())
            Directory.Delete(fullRoot);
    }

    /// <summary>
    /// Права на папку установки: менять файлы могут только администраторы и
    /// система, остальные только читают и запускают. В Program Files так уже
    /// есть, но папку можно выбрать и в другом месте, например на D:\.
    /// </summary>
    private static void HardenDirectory(string root)
    {
        try
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit |
                          System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            var none = System.Security.AccessControl.PropagationFlags.None;
            var allow = System.Security.AccessControl.AccessControlType.Allow;
            void Add(System.Security.Principal.WellKnownSidType sid, System.Security.AccessControl.FileSystemRights rights) =>
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(sid, null), rights, inherit, none, allow));
            Add(System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Add(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, System.Security.AccessControl.FileSystemRights.FullControl);
            Add(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, System.Security.AccessControl.FileSystemRights.ReadAndExecute);
            // «Все пакеты приложений»: так же, как в Program Files, чтобы identity
            // Aura и системные компоненты могли читать внешнюю папку пакета
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier("S-1-15-2-1"),
                System.Security.AccessControl.FileSystemRights.ReadAndExecute, inherit, none, allow));
            new DirectoryInfo(root).SetAccessControl(security);
        }
        catch (Exception ex) { throw new IOException("Не удалось защитить папку установки.", ex); }
    }

    /// <summary>
    /// Регистрирует sparse-пакет identity и привязывает его к папке приложения.
    /// Прежняя регистрация снимается сначала: повторная установка той же версии
    /// иначе падает с 0x80073CF9 («версия уже зарегистрирована»).
    ///
    /// Неудача установку НЕ срывает: без identity приложение просто останется без
    /// права на захват без рамки и само уйдёт на Desktop Duplication (рамки там нет).
    /// Самая частая причина отказа — сертификат подписи не в доверенных
    /// (0x800B0109, CERT_E_UNTRUSTEDROOT).
    /// </summary>
    private void RegisterIdentityPackage()
    {
        string msix = Path.Combine(_appDir, IdentityPackageFile);
        if (!File.Exists(msix)) { Log($"Пакет identity не найден: {msix}"); return; }

        string script =
            $"Get-AppxPackage -Name '{InstallComponents.IdentityPackageName}' | Remove-AppxPackage -ErrorAction SilentlyContinue; " +
            $"Add-AppxPackage -Path '{msix.Replace("'", "''")}' -ExternalLocation '{_appDir.Replace("'", "''")}'";

        var (code, output) = InstallComponents.RunPowerShell(script);
        Log(code == 0
            ? "Пакет identity зарегистрирован"
            : $"Пакет identity не зарегистрирован (код {code}): {output}");
    }

    /// <summary>
    /// Версия из только что распакованного exe — раньше здесь была захардкоженная
    /// строка, и «Установленные программы» показывали 1.0.0 после любого обновления.
    /// </summary>
    private string InstalledVersion()
    {
        try
        {
            if (File.Exists(_mainExe))
            {
                string? v = FileVersionInfo.GetVersionInfo(_mainExe).FileVersion;
                if (!string.IsNullOrWhiteSpace(v)) return v!;
            }
        }
        catch (Exception ex) { throw new IOException("Не удалось прочитать версию установленной Aura.", ex); }
        throw new IOException("В поставке не указана версия Aura.");
    }

    private void RemoveOldTraces()
    {
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{AppName}.lnk"));
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false); }
        catch (Exception ex) { Log($"Не удалось убрать прежнюю регистрацию Aura: {ex.Message}"); }
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                               "Programs", $"{OldAppName}.lnk"));
        TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                               $"{OldAppName}.lnk"));
        try { Registry.CurrentUser.DeleteSubKeyTree(OldUninstallKey, throwOnMissingSubKey: false); }
        catch (Exception ex) { Log($"Не удалось убрать регистрацию InstantReplay: {ex.Message}"); }
    }

    private void CreateShortcut(string lnkPath)
    {
        Type? t = Type.GetTypeFromProgID("WScript.Shell");
        if (t is null) throw new InvalidOperationException("Windows не смогла создать ярлык.");
        dynamic shell = Activator.CreateInstance(t)!;
        try
        {
            var sc = shell.CreateShortcut(lnkPath);
            sc.TargetPath = _mainExe;
            sc.WorkingDirectory = _appDir;
            sc.IconLocation = _mainExe + ",0";
            sc.Description = "Мгновенные повторы геймплея";
            sc.Save();
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
        }
    }

    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "setup.log"),
                $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            // Отказ самого журнала не должен скрыть исходную ошибку установки.
            Trace.TraceWarning($"Журнал установки Aura недоступен ({ex.Message}). {message}");
        }
    }

    private void SetStatus(string text, double percent) => Dispatcher.Invoke(() =>
    {
        if (_operation?.CloseRequested != true) ProgressStatus.Text = text;
        Progress.Value = percent;
    });

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (!App.UninstallMode && LaunchAfter.IsChecked == true) LaunchInstalled();
        Close();
    }

    // ---------------- Деинсталляция ----------------

    private void SwitchToUninstall()
    {
        TitleMode.Text = "удаление";
        Title = "Удаление Aura";
        SubTitle.Text = "Приложение будет удалено. Ваши записи останутся на месте.";
        PageOptions.Visibility = Visibility.Collapsed;
        PageDone.Visibility = Visibility.Visible;
        DoneTitle.Text = "Удалить Aura?";
        DoneText.Text = "Записи и настройки не удаляются.";
        DoneBtn.Content = "Удалить";
        DoneBtn.Style = (Style)FindResource("DangerButton");
        // Зелёная галочка на вопросе «удалить?» читалась как «уже готово».
        // E74D — корзина; плашку перекрашиваем в нейтральный серый.
        DoneGlyph.Text = "";
        DoneGlyph.Foreground = (System.Windows.Media.Brush)FindResource("FgDim");
        DoneBadge.Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x1C, 0xA3, 0xA8, 0xB2));
        DoneBadge.BorderBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x40, 0xA3, 0xA8, 0xB2));
        DoneBtn.Click -= Done_Click;
        DoneBtn.Click += Uninstall_Click;
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        PageDone.Visibility = Visibility.Collapsed;
        PageProgress.Visibility = Visibility.Visible;
        ProgressTitle.Text = "Удаление…";

        // Раньше удалялась папка, где лежит сам установщик: запуск
        // «InstantReplaySetup.exe /uninstall» из «Загрузок» стирал «Загрузки».
        // Теперь удаляем только настоящую папку установки: с меткой и app\Aura.exe.
        string? root = InstalledRoot(out var lookupFailure);
        if (root is null)
        {
            MessageBox.Show(this, lookupFailure is null ? "Установленная Aura не найдена."
                : $"Не удалось проверить установленную Aura.\n{lookupFailure}", "Удаление Aura",
                MessageBoxButton.OK, lookupFailure is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
            Close();
            return;
        }
        var operation = _operation = new InstallOperation();
        bool finished = false;
        try
        {
            await Task.Run(() => Uninstall(root, operation));
            finished = true;
        }
        catch (OperationCanceledException) when (operation.CloseRequested)
        {
            Log("Удаление отменено пользователем до изменения файлов.");
        }
        catch (Exception ex)
        {
            Log($"Удаление: {ex}");
            MessageBox.Show(this, ex.Message, "Не удалось удалить Aura", MessageBoxButton.OK, MessageBoxImage.Warning);
            PageProgress.Visibility = Visibility.Collapsed;
            PageDone.Visibility = Visibility.Visible;
        }
        finally
        {
            _operation = null;
            if (finished || operation.CloseRequested) Close();
        }
    }

    private void Uninstall(string root, InstallOperation operation)
    {
        using var exclusive = InstallOperation.AcquireExclusive();
        operation.CheckCancellation();
        string app = Path.Combine(root, "app");
        InstalledFiles.Inspect(app);
        SetStatus("Ожидание выхода Aura…", 15);
        InstallShutdown.Close([root]);
        InstallShutdown.EnsureClosed([root]);
        operation.BeginCommit();
        SetStatus("Удаление файлов…", 40);
        InstallRemoval.Apply(root, Environment.ProcessPath, () =>
        {
            SetStatus("Удаление ярлыков…", 60);
            foreach (string name in new[] { AppName, OldAppName })
            {
                File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", $"{name}.lnk"));
                File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", $"{name}.lnk"));
                File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{name}.lnk"));
            }
            using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue(ProcessName, throwOnMissingValue: false);
            run?.DeleteValue(OldProcessName, throwOnMissingValue: false);
            new WindowsStartupTask().Apply(false, Path.Combine(app, ExeName));
            SetStatus("Удаление пакета identity…", 75);
            InstallComponents.RemoveIdentityPackage(InstallComponents.RunPowerShell);
        }, () => InstallRemoval.Unregister(root), file => InstallRemoval.ScheduleCleanup(file, silent: false));
        operation.Complete();
    }

    /// <summary>Корень установленной Aura из записи «Установленных программ»; null — не найдено.</summary>
    private static string? InstalledRoot(out string? failure)
    {
        failure = null;
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
            try
            {
                using var key = hive.OpenSubKey(UninstallKey);
                if (key?.GetValue("InstallLocation") is not string rawRoot || string.IsNullOrWhiteSpace(rawRoot))
                    continue;
                string root = Path.GetFullPath(rawRoot);
                if (Directory.GetParent(root) is null) continue;
                InstallTransaction.RejectLinks(root);
                string appDir = Path.Combine(root, "app");
                InstallTransaction.RejectLinks(appDir);
                var marker = new FileInfo(Path.Combine(root, InstallMarkerName));
                if (!marker.Exists || (marker.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                string exePath = Path.Combine(appDir, ExeName);
                if (!File.Exists(exePath)) exePath = Path.Combine(appDir, UninstallerName);
                if (!File.Exists(exePath) || !Aura.Core.Tools.ExecutableTrust.IsProtected(exePath))
                    continue;
                return root;
            }
            catch (Exception ex)
            {
                failure ??= ex.Message;
                Log($"Проверка расположения Aura в {hive.Name}: {ex.Message}");
            }
        return null;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { Log($"Не удалось удалить {path}: {ex.Message}"); }
    }

    // ---------------- Окно ----------------

    private void TitleBar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
