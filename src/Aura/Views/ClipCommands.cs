using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using Aura.Core.Library;
using Aura.Core.Logging;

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
        try { item.ToggleProtection(); ProtectionChanged?.Invoke(); }
        catch (Exception ex) { Dialogs.Say("Не удалось изменить защиту", ex.Message); }
    });
    public static event Action? ProtectionChanged;
    public static ICommand Rename { get; } = new ClipAction(RenameAsync);
    public static ICommand Delete { get; } = new ClipAction(DeleteAsync);

    /// <summary>Открыть встроенный редактор Aura. Для скриншотов и GIF пункт неактивен.</summary>
    public static ICommand Edit { get; } = new ClipAction(ClipEditorWindow.ShowFor, item => !item.IsScreenshot && !item.IsGif);
    public static ICommand EditMany { get; } = new ClipsAction(items =>
    {
        if (items.Any(i => i.IsScreenshot || i.IsGif))
        { Dialogs.Say("Выберите видео", "Для монтажа выделите только видео, без скриншотов и GIF."); return; }
        if (items.Count == 1) ClipEditorWindow.ShowFor(items[0]);
        else VideoAssemblyWindow.ShowFiles(items.Select(i => i.FullPath));
    });

    /// <summary>Пережать под лимит вложения. Скриншоты и GIF и так лёгкие.</summary>
    public static ICommand Compress { get; } = new ClipAction(CompressAsync, item => !item.IsScreenshot && !item.IsGif);

    /// <summary>
    /// Сделать запись обычным MP4 для Vegas и других строгих редакторов. Данные не
    /// перекодируются: дописывается оглавление, это доли секунды.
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
    public static void NotifyLibraryChanged() => LibraryChanged?.Invoke();

    /// <summary>Сообщить страницам про один новый файл.</summary>
    public static void NotifyClipAdded(string path)
    {
        if (Core.Storage.ClipIndex.IsLibraryFile(path)) ClipAdded?.Invoke(path);
    }

    internal static void RegisterSavedVideo(string path)
    {
        string relative = Path.GetRelativePath(Services.Settings.Current.SaveRootPath, Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar)) return;
        Services.Storage.RegisterSaved(path);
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
                                                "Действие не выполнилось", ex.Message);
                }
            });

    private sealed class ClipsAction(Action<IReadOnlyList<ClipItem>> action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => parameter is IReadOnlyList<ClipItem> { Count: > 0 };
        public void Execute(object? parameter)
        {
            if (parameter is IReadOnlyList<ClipItem> items && items.Count > 0)
                AfterMenuCloses(() => action(items));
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
                if (notify) Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, "Файл не найден", Path.GetFileName(path));
                return;
            }
            var list = new System.Collections.Specialized.StringCollection { path };
            Clipboard.SetFileDropList(list);
            if (notify)
                Services.Notifications.Show(Core.Notifications.NotificationKind.Info, "Файл скопирован", Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Не удалось скопировать файл {path}: {ex.Message}");
            if (notify)
                Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, "Не удалось скопировать", ex.Message);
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
                    "Скриншот скопирован");
            else
                Services.Notifications.Show(Core.Notifications.NotificationKind.Warning,
                    "Не удалось скопировать", "буфер обмена занят другой программой");
        }
        catch (Exception ex)
        {
            // async void вне try/catch обрушил бы приложение после await, а не показал
            // предупреждение: вызывающий код такой метод уже не оборачивает.
            Log.Error("Library", ex);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning,
                "Не удалось скопировать", ex.Message);
        }
    }

    private static async void RenameAsync(ClipItem item)
    {
        string? name = Dialogs.Prompt("Новое имя файла", item.Title, "Переименовать");
        if (name is null) return;

        name = name.Trim();
        if (name.Length == 0 || name == item.Title) return;
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Dialogs.Say("Недопустимое имя", "В имени файла есть символы, которые Windows не разрешает.");
            return;
        }

        string target = Path.Combine(Path.GetDirectoryName(item.FullPath)!, name + Path.GetExtension(item.FullPath));
        try
        {
            if (File.Exists(target))
            {
                Dialogs.Say("Файл уже есть", "В этой папке уже лежит файл с таким именем.");
                return;
            }
            bool protect = item.IsProtected;
            if (protect) ClipItem.Protected.Set(target, true);
            await Task.Run(() => File.Move(item.FullPath, target));
            if (protect) ClipItem.Protected.Set(item.FullPath, false);
            ClipThumbnails.Forget(item);                 // ключ кэша построен на старом пути
            Services.Storage.Rename(item.FullPath, target);
            LibraryChanged?.Invoke();
        }
        catch (Exception ex) { Dialogs.Say("Не удалось переименовать", ex.Message); }
    }

    // ---------------- Сжатие под вложение ----------------

    private static CancellationTokenSource? _compression;

    /// <summary>
    /// Пережать клип так, чтобы он влез во вложение Discord. Считает битрейт по
    /// длительности и при нехватке опускает разрешение — 1440p на 400 кбит/с
    /// выглядит хуже, чем 720p на тех же килобитах.
    /// </summary>
    private static async void CompressAsync(ClipItem item)
    {
        try { await CompressPathAsync(item.FullPath, item.Duration); }
        catch (Exception ex)
        {
            Log.Error("Library", ex);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, "Не удалось сжать", ex.Message);
        }
    }

    /// <summary>Пережать файл по пути под лимит вложения и сразу скопировать результат в буфер обмена.</summary>
    public static void CompressPath(string path) => _ = CompressPathAsync(path, null);

    private static async Task CompressPathAsync(string path, TimeSpan? knownDuration)
    {
        if (_compression is { } active)
        {
            if (!active.IsCancellationRequested &&
                Dialogs.Ask("Уже сжимаю", "Остановить сжатие предыдущего клипа?", "Остановить") &&
                _compression == active)
                active.Cancel();
            return;
        }

        string? ffmpeg = await EnsureFfmpegAsync("Для сжатия нужен ffmpeg.exe в папке, защищённой от записи обычными пользователями, например в Program Files. Aura запомнит путь.");
        if (ffmpeg is null) return;

        var duration = knownDuration ?? await ReadDurationAsync(path);
        if (duration is null || duration.Value <= TimeSpan.Zero)
        {
            Dialogs.Say("Не получилось", "Не удалось определить длительность клипа.");
            return;
        }

        int limit = Math.Max(2, Services.Settings.Current.AttachmentSizeMb);
        if (_compression is not null) return;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            toast = Services.Notifications.ShowCompression($"Сжимаю до {limit} МБ…", cancellation.Cancel);
            string output = await Core.Tools.Ffmpeg.CompressAsync(ffmpeg, path, duration.Value, limit, cancellation.Token);
            long size = new FileInfo(output).Length;
            Services.Storage.RegisterSaved(output);
            bool copied = TryCopyFileQuietly(output);
            string detail = copied
                ? $"{Core.Storage.ByteSize.Format(size)} · скопировано в буфер"
                : Core.Storage.ByteSize.Format(size);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Saved, "Готово для отправки", detail);
            LibraryChanged?.Invoke();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, "Сжатие отменено");
        }
        catch (Exception ex)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, "Не удалось сжать", ex.Message);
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
                Dialogs.Ask("Уже выполняю экспорт", "Остановить текущую операцию?", "Остановить") &&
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
            else if (!Dialogs.Ask("Нужен полный FFmpeg",
                "Для экспорта в GIF нужен полный FFmpeg. Скачать и установить его автоматически в Program Files? (~170 МБ, один раз)",
                "Установить"))
            {
                return;
            }
        }

        var duration = item.Duration ?? await ReadDurationAsync(item.FullPath);
        if (duration is null || duration.Value <= TimeSpan.Zero)
        {
            Dialogs.Say("Не получилось", "Не удалось определить длительность клипа.");
            return;
        }

        if (_compression is not null) return;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            if (ffmpeg is null || !Core.Tools.Ffmpeg.SupportsGif(ffmpeg))
            {
                toast = Services.Notifications.ShowCompression("Скачиваю FFmpeg…", cancellation.Cancel);
                var progress = new Progress<string>(text => toast?.UpdateBusyTitle(text));
                ffmpeg = await Core.Tools.FfmpegInstaller.InstallAsync(progress, cancellation.Token);
                Services.Settings.Update(s => s.FfmpegPath = ffmpeg, "tools");
                toast?.UpdateBusyTitle("Делаю GIF…");
            }
            else
            {
                toast = Services.Notifications.ShowCompression("Делаю GIF…", cancellation.Cancel);
            }

            string output = await Core.Tools.Ffmpeg.ExportGifAsync(ffmpeg, item.FullPath, duration.Value, ct: cancellation.Token);
            long size = new FileInfo(output).Length;
            Services.Storage.RegisterSaved(output);
            bool copied = TryCopyFileQuietly(output);
            string detail = copied
                ? $"{Core.Storage.ByteSize.Format(size)} · скопировано в буфер"
                : Core.Storage.ByteSize.Format(size);
            Services.Notifications.Show(Core.Notifications.NotificationKind.Saved, "GIF готов", detail);
            NotifyClipAdded(output);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, "Экспорт GIF отменён");
        }
        catch (Exception ex)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Warning, "Не удалось сделать GIF", ex.Message);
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
                Dialogs.Ask("Уже выполняю экспорт", "Остановить текущую операцию?", "Остановить") &&
                _compression == active)
                active.Cancel();
            return null;
        }

        if (!Dialogs.Ask("Нужен FFmpeg", prompt, "Установить"))
            return null;

        if (_compression is not null) return null;
        using var cancellation = new CancellationTokenSource();
        _compression = cancellation;
        Aura.Notifications.ToastWindow? toast = null;
        try
        {
            toast = Services.Notifications.ShowCompression("Скачиваю FFmpeg…", cancellation.Cancel);
            var progress = new Progress<string>(text => toast?.UpdateBusyTitle(text));
            string installed = await Core.Tools.FfmpegInstaller.InstallAsync(progress, cancellation.Token);
            Services.Settings.Update(s => s.FfmpegPath = installed, "tools");
            return installed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Services.Notifications.Show(Core.Notifications.NotificationKind.Info, "Установка FFmpeg отменена");
            return null;
        }
        catch (Exception ex)
        {
            Dialogs.Say("Не удалось установить FFmpeg", ex.Message);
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
            bool converted = await Task.Run(() =>
                Core.Saving.Mp4.Mp4Defragment.IsFragmented(item.FullPath) &&
                Core.Saving.Mp4.Mp4Defragment.ConvertFile(item.FullPath));
            if (converted)
            {
                Log.Info("Library", $"Сделан обычный MP4: {item.FileName}");
                Services.Notifications.Show(Core.Notifications.NotificationKind.Info,
                                            "Готово: файл откроется в Vegas", item.FileName);
            }
            else
                Dialogs.Say("Уже совместим", "Этот файл и так обычный MP4: его откроет любой редактор.");
        }
        catch (IOException ex)
        {
            Dialogs.Say("Файл занят", $"Закрой программу, в которой открыт клип, и попробуй снова. {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Warn("Library", $"Обычный MP4 не получился: {ex.Message}");
            Dialogs.Say("Не получилось", ex.Message);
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

    private static async void DeleteAsync(ClipItem item)
    {
        if (item.IsProtected) { Dialogs.Say("Запись защищена", "Сначала снимите защиту в меню записи."); return; }
        bool ok = Dialogs.Ask("Удалить запись?",
            $"«{item.FileName}» ({item.SizeText}) уедет в корзину. Оттуда её можно вернуть.", "Удалить");
        if (!ok) return;

        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.FullPath);
            // Default вместо PermanentDelete — файл уходит в корзину
            await file.DeleteAsync(Windows.Storage.StorageDeleteOption.Default);

            // Кэш миниатюры, обрывки .part/.tmp и опустевшая папка игры уходят следом:
            // иначе от удалённой записи остаётся невидимый хвост на диске.
            ClipCleanup.RemoveTraces(item, Services.Settings.Current.SaveRootPath);
            Services.Storage.Forget(item.FullPath);      // индекс папки и статистика
            LibraryChanged?.Invoke();
        }
        catch (Exception ex) { Dialogs.Say("Не удалось удалить", ex.Message); }
    }

    /// <summary>
    /// Удаление выделенного. Вопрос задаётся один раз на всю пачку, а список
    /// перечитывается тоже один раз — иначе страница перестраивалась бы на каждом
    /// файле, и на трёх десятках записей это заметная судорога.
    /// </summary>
    private static async void DeleteManyAsync(IReadOnlyList<ClipItem> items)
    {
        int skipped = items.Count(i => i.IsProtected);
        items = items.Where(i => !i.IsProtected).ToArray();
        if (items.Count == 0) { Dialogs.Say("Записи защищены", "Сначала снимите защиту в меню записи."); return; }
        string preview = string.Join("\n", items.Take(6).Select(i => "• " + i.FileName));
        if (items.Count > 6) preview += $"\n… и ещё {items.Count - 6}";
        if (skipped > 0) preview += $"\nОстанутся защищённые записи: {skipped}";
        long bytes = items.Sum(i => i.SizeBytes);
        bool ok = Dialogs.Ask($"Удалить {Plural(items.Count)}?",
            $"{Core.Storage.ByteSize.Format(bytes)} будут отправлены в корзину.\n{preview}", "Удалить");
        if (!ok) return;

        string root = Services.Settings.Current.SaveRootPath;
        var failed = new List<string>();
        foreach (var item in items)
        {
            try
            {
                if (item.IsProtected) continue;
                var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(item.FullPath);
                await file.DeleteAsync(Windows.Storage.StorageDeleteOption.Default);
                ClipCleanup.RemoveTraces(item, root);
                Services.Storage.Forget(item.FullPath);
            }
            catch { failed.Add(item.FileName); }
        }

        LibraryChanged?.Invoke();
        if (failed.Count > 0)
            Dialogs.Say("Удалились не все",
                $"Осталось {failed.Count}: {string.Join(", ", failed.Take(5))}" +
                (failed.Count > 5 ? " и другие" : ""));
    }

    /// <summary>«7 записей» / «1 запись» / «2 записи» — по-русски.</summary>
    private static string Plural(int count) => (count % 10, count % 100) switch
    {
        (1, not 11) => $"{count} запись",
        (2 or 3 or 4, not (12 or 13 or 14)) => $"{count} записи",
        _ => $"{count} записей"
    };
}
