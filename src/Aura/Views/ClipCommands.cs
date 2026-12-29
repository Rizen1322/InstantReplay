using Aura.Core.Settings;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using Aura.Core.Library;
using Aura.Core.Logging;
using Aura.Core.Storage;

namespace Aura.Views;

/// <summary>
/// Действия над записью из контекстного меню карточки.
///
/// Команды, а не обработчики: карточка живёт в шаблоне из словаря ресурсов, у него
/// нет code-behind. Привязки зарегистрированы на PageBase, поэтому меню работает
/// одинаково и в «Клипах», и в «Последних записях» на обзоре.
/// </summary>
public static class ClipCommands
{
    // Обычные ICommand, а не RoutedCommand: маршрутизируемая команда из всплывающего
    // меню ищет обработчик по фокусу, а у popup своё дерево — пункты открывались
    // серыми и не нажимались. Здесь выполнение не зависит ни от фокуса, ни от дерева.
    public static ICommand Open { get; } = new ClipAction(item => OpenFile(item.FullPath));
    public static ICommand Reveal { get; } = new ClipAction(item => RevealFile(item.FullPath));
    /// <summary>Копировать сам снимок в буфер обмена. Есть только у скриншотов.</summary>
    public static ICommand CopyImage { get; } = new ClipAction(CopyImageToClipboard, item => item.IsScreenshot);
    /// <summary>Копировать файл в буфер обмена для быстрой вставки (Discord, Telegram, Проводник).</summary>
    public static ICommand CopyFile { get; } = new ClipAction(item => CopyFileToClipboard(item.FullPath), item => !item.IsScreenshot);
    /// <summary>Экспорт в анимированный GIF (нужна полная сборка ffmpeg).</summary>
    public static ICommand ExportGif { get; } = new ClipAction(ExportGifAsync, item => !item.IsScreenshot && !item.IsGif);
    public static ICommand Protect { get; } = new ClipAction(item =>
    {
        if (item.NeedsProtectionConfirmation && !Dialogs.Ask(
                Loc.Text("Подтвердить защиту?", "Confirm protection?"),
                Loc.Text("Не удалось однозначно определить исходный файл. Привязать защиту к этой записи?",
                    "The original file could not be identified. Associate protection with this recording?"),
                Loc.Text("Привязать", "Associate"))) return;
        try { item.ToggleProtection(); ProtectionChanged?.Invoke(); }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Не удалось изменить защиту", "Could not change protection"), ex.Message); }
    });
    public static event Action? ProtectionChanged;
    public static ICommand Rename { get; } = new ClipAction(RenameAsync);
    public static ICommand Delete { get; } = new ClipAction(DeleteAsync);

    /// <summary>Открыть встроенный редактор Aura. Для скриншотов и GIF пункт неактивен.</summary>
    public static ICommand Edit { get; } = new ClipAction(ClipEditorWindow.ShowFor, item => !item.IsScreenshot && !item.IsGif);
    public static ICommand EditMany { get; } = new ClipsAction(items =>
    {
        if (items.Any(i => i.IsScreenshot || i.IsGif))
        { Dialogs.Say(Loc.Text("Выберите видео", "Select videos"), Loc.Text("Для монтажа выделите только видео, без скриншотов и GIF.", "Select only videos for editing. Deselect images and GIFs.")); return; }
        if (items.Count == 1) ClipEditorWindow.ShowFor(items[0]);
        else VideoAssemblyWindow.ShowFiles(items.Select(i => i.FullPath));
    });

    /// <summary>Пережать под лимит вложения. Скриншоты и GIF и так лёгкие.</summary>
    public static ICommand Compress { get; } = CreateCompressionCommand(TryCopyFileQuietly);

    internal static ICommand CreateCompressionCommand(Func<string, bool> copyFile) =>
        new ClipAction(item => CompressAsync(item, copyFile), item => !item.IsScreenshot && !item.IsGif);

    /// <summary>
    /// Создать отдельную копию для Vegas без перекодирования.
    /// </summary>
    public static ICommand MakeCompatible { get; } = new ClipAction(MakeCompatibleAsync, item => !item.IsScreenshot && !item.IsGif);

    /// <summary>
    /// «Выделить» из меню карточки: включает режим выделения и берёт эту запись
    /// первой. Дальше обычные клики выделяют, а не открывают файл.
    /// </summary>
    public static ICommand SelectItem { get; } = new ClipAction(item => SelectRequested?.Invoke(item));

    /// <summary>Страница клипов слушает это, чтобы войти в режим выделения.</summary>
    public static event Action<ClipItem>? SelectRequested;

    // ---------- Действия над ВЫДЕЛЕНИЕМ ----------
    //
    // Отдельные команды, а не те же самые: у групповых операций другой вопрос
    // пользователю («удалить 7 записей» вместо имени файла) и другая цена ошибки.

    /// <summary>Удалить все выделенные записи в корзину — один вопрос на всех.</summary>
    public static ICommand DeleteMany { get; } = new ClipsAction(DeleteManyAsync);

    /// <summary>Библиотека изменилась — страницам пора перечитать список.</summary>
    public static event Action? LibraryChanged;

    /// <summary>
    /// Появился один новый файл. Отдельно от <see cref="LibraryChanged"/> намеренно:
    /// полное перечитывание обходит обе папки рекурсивно и делает FileInfo на каждый
    /// файл, а после каждого скриншота это лишняя работа на ровном месте — новый файл
    /// известен по имени, его достаточно вставить в уже собранный список.
    /// </summary>
    public static event Action<string>? ClipAdded;

    /// <summary>Сообщить страницам, что в папке записей что-то поменялось.</summary>
    public static void NotifyLibraryChanged() =>
        Core.Observers.Notify("Library", LibraryChanged, static send => send());

    /// <summary>Сообщить страницам про один новый файл.</summary>
    public static void NotifyClipAdded(string path)
    {
        if (Core.Storage.ClipIndex.IsLibraryFile(path))
            Core.Observers.Notify("Library", ClipAdded, send => send(path));
    }

    // Файл уже опубликован. Сбой индекса, плагина или всплывающего уведомления
    // не должен маскировать успешный экспорт и мешать остальным подписчикам.
    private static void AfterSave(string action, Action notify)
    {
        try { notify(); }
        catch (Exception ex) { Log.Warn("Library", $"{action} после сохранения: {ex}"); }
    }

    internal static void RegisterSavedVideo(string path)
    {
        string relative = Path.GetRelativePath(Services.Settings.Current.SaveRootPath, Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar)) return;
        AfterSave("Индекс", () => Services.Storage.RegisterSaved(path));
        NotifyClipAdded(path);
    }

    /// <summary>Перечитать библиотеку при смене любой из её папок, в том числе при сбросе настроек.</summary>
    public static void Register()
    {
        var settings = Services.Settings;
        var roots = (settings.Current.SaveRootPath, settings.Current.ScreenshotFolder);
        settings.Changed += group =>
        {
            if (group is not ("" or "storage")) return;
            var current = settings.Current;
            var updated = (current.SaveRootPath, current.ScreenshotFolder);
            if (updated == roots) return;
            roots = updated;
            NotifyLibraryChanged();
        };
    }

    /// <summary>
    /// Выполнить действие ПОСЛЕ того, как контекстное меню закроется.
    ///
    /// Пункты меню выполняются, пока всплывающее окно ещё живо и держит мышь и
    /// фокус. Действиям вроде «Открыть» это не мешает, но «Переименовать» и
    /// «Удалить» открывают модальное окно, и оно оказывалось за меню: диалог висел
    /// без фокуса, клики уходили в закрывающийся popup, и со стороны выглядело так,
    /// будто пункт просто не работает. Откладываем на холостой ход диспетчера —
    /// к этому моменту меню закрыто, и окно получает фокус нормально.
    /// </summary>
    private static void AfterMenuCloses(Action action) =>
        Application.Current?.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            () =>
            {
                // Своя обработка вместо глобальной: там исключение только пишется в
                // лог и гасится, а человек видит кнопку, которая «ничего не делает».
                try { action(); }
                catch (Exception ex)
                {
                    Log.Error("Library", ex);
                    Services.Notifications.Show(Core.Notifications.NotificationKind.Warning,
                                                Loc.Text("Действие не выполнилось", "Action failed"), ex.Message);
                }
            });

    private sealed class ClipsAction(Action<IReadOnlyList<ClipItem>> action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is IReadOnlyList<ClipItem> { Count: > 0 };
        public void Execute(object? parameter)
        {
            if (parameter is IReadOnlyList<ClipItem> items && items.Count > 0)
                AfterMenuCloses(() => action(items.DistinctBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase).ToArray()));
        }
    }

    internal static void AddPluginCommands(ContextMenu menu, ClipItem? clip)
    {
        if (clip == null) return;
        var added = new List<MenuItem>();
        foreach (var entry in Services.Plugins.Entries)
        {
            if (entry.Session is not { } session) continue;
            foreach (var (ru, en, run) in session.ClipCommands)
            {
                var item = new MenuItem { Header = Loc.Text(ru, en), ToolTip = session.Name };
                item.SetResourceReference(FrameworkElement.StyleProperty, "TrayMenuItem");
                item.Click += (_, _) => AfterMenuCloses(() =>
                    Services.Plugins.Invoke(entry, session, () => run(clip.FullPath)));
                menu.Items.Add(item);
                added.Add(item);
            }
        }
        if (added.Count > 0) menu.Closed += RemoveCommands;

        void RemoveCommands(object sender, RoutedEventArgs e)
        {
            menu.Closed -= RemoveCommands;
            foreach (var item in added) menu.Items.Remove(item);
        }
    }

    private sealed class ClipAction(Action<ClipItem> action, Func<ClipItem, bool>? enabled = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) =>
            parameter is ClipItem item && (enabled?.Invoke(item) ?? true);
        public void Execute(object? parameter)
        {
            if (parameter is ClipItem item) AfterMenuCloses(() => action(item));
        }
    }

    /// <summary>
    /// Открываем через explorer.exe, а не прямым запуском: приложение работает с
    /// правами администратора, а упакованные плееры Windows из такого процесса
    /// активируются криво и жалуются на «файл не найден».
    /// </summary>
    private static void OpenFile(string path) => Shell($"\"{path}\"");

    private static void RevealFile(string path) => Shell($"/select,\"{path}\"");

    private static void Shell(string args)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("Library", $"explorer.exe {args}: {ex.Message}"); }
    }

    private static void CopyFileToClipboard(string path, bool notify = true)
    {
        try
        {
            if (!File.Exists(path))
            {
                if (notify) Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, Loc.Text("Файл не найден", "File not found"), Path.GetFileName(path));
                return;
            }
            var list = new System.Collections.Specialized.StringCollection { path };
            Clipboard.SetFileDropList(list);
            if (notify)
                Services.Notifications.Show(Core.Notifications.NotificationKind.Info, Loc.Text("Файл скопирован", "File copied"), Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Не удалось скопировать файл {path}: {ex.Message}");
            if (notify)
                Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, Loc.Text("Не удалось скопировать", "Copy failed"), ex.Message);
        }
    }

    private static bool TryCopyFileQuietly(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
            return true;
        }
        catch { return false; }
    }
    private static async void CopyImageToClipboard(ClipItem item)
    {
        try
        {
            if (await ImageClipboard.CopyFileAsync(item.FullPath))
                Services.Notifications.Show(Core.Notifications.NotificationKind.Screenshot,
                    Loc.Text("Скриншот скопирован", "Screenshot copied"));
            else
                Services.Notifications.Show(Core.Notifications.NotificationKind.Warning,
                    Loc.Text("Не удалось скопировать", "Copy failed"), Loc.Text("буфер обмена занят другой программой", "Another app is using the clipboard"));
        }
        catch (Exception ex)
        {
            // async void вне try/catch обрушил бы приложение после await, а не показал
            // предупреждение: вызывающий код такой метод уже не оборачивает.
            Log.Error("Library", ex);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning,
                Loc.Text("Не удалось скопировать", "Copy failed"), ex.Message);
        }
    }

    private static async void RenameAsync(ClipItem item)
    {
        string? name = Dialogs.Prompt(Loc.Text("Новое имя файла", "New file name"), item.Title, Loc.Text("Переименовать", "Rename"));
        if (name is null) return;

        name = name.Trim();
        if (name.Length == 0 || name == item.Title) return;
        string extension = Path.GetExtension(item.FullPath);
        if (!FileNaming.IsValidStem(name, extension))
        {
            bool temporary = extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) && FileNaming.IsWorkingMp4Stem(name);
            Dialogs.Say(Loc.Text("Недопустимое имя", "Invalid name"), temporary
                ? Loc.Text("Имена с окончанием .part или .cut с номером зарезервированы для временных файлов.",
                           "Names ending in .part or .cut followed by digits are reserved for temporary files.")
                : Loc.Text("Проверьте длину имени, запрещённые символы и зарезервированные имена Windows.",
                           "Check the name length, invalid characters and reserved Windows names."));
            return;
        }

        string target = Path.Combine(Path.GetDirectoryName(item.FullPath)!, name + extension);
        try
        {
            if (FileNaming.IsTaken(target))
            {
                Dialogs.Say(Loc.Text("Файл уже есть", "File already exists"), Loc.Text("В этой папке уже лежит файл с таким именем.", "This folder already contains a file with that name."));
                return;
            }
            using var saving = App.Installation.TryBeginWrite();
            if (saving is null) return;
            await Task.Run(() => ClipItem.Protected.Rename(item.FullPath, target));
            ClipThumbnails.Forget(item);                 // ключ кэша построен на старом пути
            Services.Storage.Rename(item.FullPath, target);
            NotifyLibraryChanged();
        }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Не удалось переименовать", "Could not rename"), ex.Message); }
    }

    // ---------------- Сжатие под вложение ----------------

    private static CancellationTokenSource? _compression;

    /// <summary>
    /// Пережать клип так, чтобы он влез во вложение Discord. Считает битрейт по
    /// длительности и при нехватке опускает разрешение — 1440p на 400 кбит/с
    /// выглядит хуже, чем 720p на тех же килобитах.
    /// </summary>
    private static async void CompressAsync(ClipItem item, Func<string, bool> copyFile)
    {
        try { await CompressPathAsync(item.FullPath, item.Duration, copyFile); }
        catch (Exception ex)
        {
            Log.Error("Library", ex);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, Loc.Text("Не удалось сжать", "Compression failed"), ex.Message);
        }
    }

    /// <summary>Пережать файл по пути под лимит вложения и сразу скопировать результат в буфер обмена.</summary>
    public static void CompressPath(string path) => _ = CompressPathAsync(path, null, TryCopyFileQuietly);

    private static async Task CompressPathAsync(string path, TimeSpan? knownDuration, Func<string, bool> copyFile)
    {
        if (_compression is { } active)
        {
            if (!active.IsCancellationRequested &&
                Dialogs.Ask(Loc.Text("Уже сжимаю", "Compression in progress"), Loc.Text("Остановить сжатие предыдущего клипа?", "Stop compressing the previous clip?"), Loc.Text("Остановить", "Stop")) &&
                _compression == active)
                active.Cancel();
            return;
        }

        string? ffmpeg = await EnsureFfmpegAsync(Loc.Text("Для сжатия нужен ffmpeg.exe в папке, защищённой от записи обычными пользователями, например в Program Files. Aura запомнит путь.", "Compression requires ffmpeg.exe in a folder that only administrators can write to, such as Program Files. Aura will remember the path."));
        if (ffmpeg is null) return;

        var duration = knownDuration ?? await ReadDurationAsync(path);
        if (duration is null || duration.Value <= TimeSpan.Zero)
        {
            Dialogs.Say(Loc.Text("Не получилось", "Something went wrong"), Loc.Text("Не удалось определить длительность клипа.", "Could not determine clip duration."));
            return;
        }

        int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
        if (_compression is not null) return;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            using var saving = App.Installation.TryBeginWrite();
            if (saving is null) return;
            toast = Services.Notifications.ShowCompression((Loc.English ? $"Compressing to {limit} MB…" : $"Сжимаю до {limit} МБ…"), cancellation.Cancel);
            string output = await Core.Tools.Ffmpeg.CompressAsync(ffmpeg, path, duration.Value, limit, cancellation.Token);
            AfterSave("Индекс", () => Services.Storage.RegisterSaved(output));
            AfterSave("Плагины", () => Services.Plugins.Publish(new(PluginSdk.EventKind.Compressed, output)));
            AfterSave("Уведомление", () => Services.Notifications.ShowExport(output, copied: copyFile(output)));
            NotifyLibraryChanged();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, Loc.Text("Сжатие отменено", "Compression canceled"));
        }
        catch (Exception ex)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, Loc.Text("Не удалось сжать", "Compression failed"), ex.Message);
            Log.Warn("Ffmpeg", ex.Message);
        }
        finally
        {
            _compression = null;
            toast?.Close();
        }
    }

    private static async void ExportGifAsync(ClipItem item)
    {
        if (_compression is { } active)
        {
            if (!active.IsCancellationRequested &&
                Dialogs.Ask(Loc.Text("Уже выполняю экспорт", "Export in progress"), Loc.Text("Остановить текущую операцию?", "Stop the current operation?"), Loc.Text("Остановить", "Stop")) &&
                _compression == active)
                active.Cancel();
            return;
        }

        var settings = Services.Settings.Current;
        string? ffmpeg = Core.Tools.Ffmpeg.Find(settings.FfmpegPath, settings.LosslessCutPath);
        if (ffmpeg is null || !Core.Tools.Ffmpeg.SupportsGif(ffmpeg))
        {
            if (Core.Tools.FfmpegInstaller.IsInstalled && Core.Tools.Ffmpeg.SupportsGif(Core.Tools.FfmpegInstaller.InstalledPath))
            {
                ffmpeg = Core.Tools.FfmpegInstaller.InstalledPath;
            }
            else if (!Dialogs.Ask(Loc.Text("Нужен полный FFmpeg", "Full FFmpeg required"),
                Loc.Text("Для экспорта в GIF нужен полный FFmpeg. Скачать и установить его автоматически в Program Files? (~170 МБ, один раз)", "GIF export requires the full version of FFmpeg. Download and install it in Program Files? (about 170 MB, once)"),
                Loc.Text("Установить", "Install")))
            {
                return;
            }
        }

        var duration = item.Duration ?? await ReadDurationAsync(item.FullPath);
        if (duration is null || duration.Value <= TimeSpan.Zero)
        {
            Dialogs.Say(Loc.Text("Не получилось", "Something went wrong"), Loc.Text("Не удалось определить длительность клипа.", "Could not determine clip duration."));
            return;
        }

        if (_compression is not null) return;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            using var saving = App.Installation.TryBeginWrite();
            if (saving is null) return;
            if (ffmpeg is null || !Core.Tools.Ffmpeg.SupportsGif(ffmpeg))
            {
                toast = Services.Notifications.ShowCompression(Loc.Text("Скачиваю FFmpeg…", "Downloading FFmpeg…"), cancellation.Cancel);
                var progress = new Progress<string>(text => toast?.UpdateBusyTitle(text));
                ffmpeg = await Core.Tools.FfmpegInstaller.InstallAsync(progress, cancellation.Token);
                Services.Settings.Update(s => s.FfmpegPath = ffmpeg, "tools");
                toast?.UpdateBusyTitle(Loc.Text("Делаю GIF…", "Creating GIF…"));
            }
            else
            {
                toast = Services.Notifications.ShowCompression(Loc.Text("Делаю GIF…", "Creating GIF…"), cancellation.Cancel);
            }

            string output = await Core.Tools.Ffmpeg.ExportGifAsync(ffmpeg, item.FullPath, duration.Value, ct: cancellation.Token);
            AfterSave("Индекс", () => Services.Storage.RegisterSaved(output));
            AfterSave("Уведомление", () =>
            {
                string detail = ByteSize.Format(new FileInfo(output).Length);
                if (TryCopyFileQuietly(output))
                    detail += Loc.Text(" · скопировано в буфер", " · copied to clipboard");
                Services.Notifications.Show(Core.Notifications.NotificationKind.Saved, Loc.Text("GIF готов", "GIF ready"), detail);
            });
            AfterSave("Плагины", () => Services.Plugins.Publish(new(PluginSdk.EventKind.GifSaved, output)));
            NotifyClipAdded(output);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, Loc.Text("Экспорт GIF отменён", "GIF export canceled"));
        }
        catch (Exception ex)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, Loc.Text("Не удалось сделать GIF", "Could not create GIF"), ex.Message);
            Log.Warn("Ffmpeg", ex.Message);
        }
        finally
        {
            _compression = null;
            toast?.Close();
        }
    }

    private static Task<string?> EnsureFfmpegAsync(string prompt)
    {
        var settings = Services.Settings.Current;
        string? ffmpeg = Core.Tools.Ffmpeg.Find(settings.FfmpegPath, settings.LosslessCutPath);
        if (ffmpeg is not null) return Task.FromResult<string?>(ffmpeg);

        return InstallFfmpegWithPromptAsync(prompt);
    }

    private static async Task<string?> InstallFfmpegWithPromptAsync(string prompt)
    {
        if (_compression is { } active)
        {
            if (!active.IsCancellationRequested &&
                Dialogs.Ask(Loc.Text("Уже выполняю экспорт", "Export in progress"), Loc.Text("Остановить текущую операцию?", "Stop the current operation?"), Loc.Text("Остановить", "Stop")) &&
                _compression == active)
                active.Cancel();
            return null;
        }

        if (!Dialogs.Ask(Loc.Text("Нужен FFmpeg", "FFmpeg required"), prompt, Loc.Text("Установить", "Install")))
            return null;

        if (_compression is not null) return null;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            toast = Services.Notifications.ShowCompression(Loc.Text("Скачиваю FFmpeg…", "Downloading FFmpeg…"), cancellation.Cancel);
            var progress = new Progress<string>(text => toast?.UpdateBusyTitle(text));
            using var saving = App.Installation.TryBeginWrite();
            if (saving is null) return null;
            string installed = await Core.Tools.FfmpegInstaller.InstallAsync(progress, cancellation.Token);
            Services.Settings.Update(s => s.FfmpegPath = installed, "tools");
            return installed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, Loc.Text("Установка FFmpeg отменена", "FFmpeg installation canceled"));
            return null;
        }
        catch (Exception ex)
        {
            Dialogs.Say(Loc.Text("Не удалось установить FFmpeg", "Could not install FFmpeg"), ex.Message);
            Log.Warn("Ffmpeg", ex.Message);
            return null;
        }
        finally
        {
            _compression = null;
            toast?.Close();
        }
    }

    private static async void MakeCompatibleAsync(ClipItem item)
    {
        try
        {
            string output = FileNaming.NextAvailablePath(Path.ChangeExtension(item.FullPath, ".mp4"), suffix: " (Vegas)");
            bool converted;
            using (var saving = App.Installation.TryBeginWrite())
            {
                if (saving is null) return;
                converted = await Task.Run(() => Core.Saving.Mp4.Mp4Defragment.ConvertCopy(item.FullPath, output));
            }
            if (!converted)
            {
                Dialogs.Say(Loc.Text("Копия не создана", "No copy created"),
                    Loc.Text("Файл уже обычный MP4 или его фрагменты не удалось прочитать. Оригинал сохранён.",
                             "The file is already a regular MP4 or its fragments could not be read. The original is unchanged."));
                return;
            }
            RegisterSavedVideo(output);
            Log.Info("Library", $"Создана копия для Vegas: {Path.GetFileName(output)}");
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info,
                Loc.Text("Копия для Vegas готова", "Vegas copy ready"), Path.GetFileName(output));
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Обычный MP4 не получился: {ex.Message}");
            Dialogs.Say(Loc.Text("Не получилось", "Something went wrong"), ex.Message);
        }
    }

    /// <summary>Длительность файла у системы — если её ещё не подтянула карточка.</summary>
    private static async Task<TimeSpan?> ReadDurationAsync(string path)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var props = await file.Properties.GetVideoPropertiesAsync();
            return props.Duration > TimeSpan.Zero ? props.Duration : null;
        }
        catch { return null; }
    }

    private static ClipProtection.DeletionTarget? SelectForDeletion(ClipItem item)
    {
        try { return ClipItem.Protected.SelectForDeletion(item.FullPath, item.SizeBytes, item.Created.ToUniversalTime()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Library", $"Проверка защиты перед удалением: {ex.Message}");
            return null;
        }
    }

    private static void ExplainSkippedDeletion() =>
        Dialogs.Say(Loc.Text("Удаление отменено", "Deletion cancelled"), Loc.Text(
            "Файл изменился, недоступен или защищён. Обновите список и проверьте защиту записи.",
            "The file has changed, is unavailable or is protected. Refresh the library and check its protection."));

    private static async Task DeleteConfirmedAsync(ClipItem item, ClipProtection.DeletionTarget target, string root)
    {
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(target.Path);
        if (!ClipItem.Protected.CanDelete(target))
            throw new IOException(Loc.Text("Файл изменился или защищён. Обновите список.",
                "The file has changed or is protected. Refresh the library."));
        await file.DeleteAsync(Windows.Storage.StorageDeleteOption.Default);
        if (File.Exists(target.Path)) return; // A replacement owns its own metadata.
        ClipCleanup.RemoveTraces(item, root);
        Services.Storage.Forget(target.Path);
    }

    private static async void DeleteAsync(ClipItem item)
    {
        var target = SelectForDeletion(item);
        if (target is null) { ExplainSkippedDeletion(); return; }
        bool ok = Dialogs.Ask(Loc.Text("Удалить запись?", "Delete recording?"),
            (Loc.English ? $"{item.FileName} ({item.SizeText}) will move to the Recycle Bin. You can restore it later." : $"«{item.FileName}» ({item.SizeText}) уедет в корзину. Оттуда её можно вернуть."), Loc.Text("Удалить", "Delete"));
        if (!ok) return;

        try
        {
            using var deleting = App.Installation.TryBeginWrite();
            if (deleting is null) return;
            await DeleteConfirmedAsync(item, target, Services.Settings.Current.SaveRootPath);
            NotifyLibraryChanged();
        }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Не удалось удалить", "Could not delete"), ex.Message); }
    }

    /// <summary>
    /// Удаление выделенного. Вопрос задаётся один раз на всю пачку, а список
    /// перечитывается тоже один раз — иначе страница перестраивалась бы на каждом
    /// файле, и на трёх десятках записей это заметная судорога.
    /// </summary>
    private static async void DeleteManyAsync(IReadOnlyList<ClipItem> items)
    {
        var selection = items.ToArray();
        var targets = await Task.Run(() => selection.Select(i => (Item: i, Target: SelectForDeletion(i)))
            .Where(p => p.Target != null).ToArray());
        if (App.Installation.Closing) return;
        int skipped = selection.Length - targets.Length;
        items = targets.Select(p => p.Item).ToArray();
        if (items.Count == 0) { ExplainSkippedDeletion(); return; }
        string preview = string.Join("\n", items.Take(6).Select(i => "• " + i.FileName));
        if (items.Count > 6) preview += (Loc.English ? $"\n… and {items.Count - 6} more" : $"\n… и ещё {items.Count - 6}");
        if (skipped > 0) preview += (Loc.English ? $"\nProtected, unavailable or changed files to keep: {skipped}" : $"\nПропущено защищённых, недоступных или изменённых файлов: {skipped}");
        long bytes = items.Sum(i => i.SizeBytes);
        bool ok = Dialogs.Ask((Loc.English ? $"Delete {Plural(items.Count)}?" : $"Удалить {Plural(items.Count)}?"),
            (Loc.English ? $"{Core.Storage.ByteSize.Format(bytes)} will move to the Recycle Bin.\n{preview}" : $"{Core.Storage.ByteSize.Format(bytes)} будут отправлены в корзину.\n{preview}"), Loc.Text("Удалить", "Delete"));
        if (!ok) return;

        string root = Services.Settings.Current.SaveRootPath;
        var failed = new List<string>();
        foreach (var (item, target) in targets)
        {
            try
            {
                using var deleting = App.Installation.TryBeginWrite();
                if (deleting is null) break;
                await DeleteConfirmedAsync(item, target!, root);
            }
            catch (Exception ex)
            {
                Log.Warn("Library", $"Не удалось удалить {item.FileName}: {ex.Message}");
                failed.Add(item.FileName);
            }
        }

        NotifyLibraryChanged();
        if (failed.Count > 0)
            Dialogs.Say(Loc.Text("Удалились не все", "Some files could not be deleted"),
                (Loc.English ? $"{failed.Count} remaining: {string.Join(", ", failed.Take(5))}" : $"Осталось {failed.Count}: {string.Join(", ", failed.Take(5))}") +
                (failed.Count > 5 ? Loc.Text(" и другие", " and others") : ""));
    }

    /// <summary>«7 записей» / «1 запись» / «2 записи» — по-русски.</summary>
    private static string Plural(int count) => Loc.English
        ? $"{count} {(count == 1 ? "recording" : "recordings")}"
        : (count % 10, count % 100) switch
    {
        (1, not 11) => $"{count} запись",
        (2 or 3 or 4, not (12 or 13 or 14)) => $"{count} записи",
        _ => $"{count} записей"
    };
}
