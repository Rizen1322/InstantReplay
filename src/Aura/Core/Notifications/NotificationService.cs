using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.Core.Settings;
using Aura.Notifications;

namespace Aura.Core.Notifications;

public enum NotificationKind { ReplayOn, Saved, Stopped, Warning, Screenshot, Recording, Info }

/// <summary>
/// Уведомления поверх игры. Само окно и анимации — в <see cref="ToastWindow"/>,
/// здесь только логика: что показывать, каким цветом и когда.
///
/// Сохранение показывается в два этапа: как только буфер снят, появляется
/// капсула «Сохраняю повтор…», а когда файл дописан на диск — она разворачивается
/// в карточку с кадром и весом. Пользователь видит, что работа идёт, и не жмёт
/// хоткей повторно.
/// </summary>
public sealed class NotificationService(SettingsManager settings, UiDispatcher dispatcher)
{
    private ToastWindow? _window;

    /// <summary>Кадр для превью берётся у работающего захвата; выключен — превью не будет.</summary>
    public Capture.LiveFrameProvider? PreviewSource { get; set; }

    /// <summary>
    /// Без окон и звуков: самопроверки отладочной копии идут, пока человек может
    /// быть в игре, и уведомления с их звуками ему там не нужны.
    /// </summary>
    public bool Muted { get; set; }

    /// <summary>Разовое уведомление: заголовок, необязательная вторая строка и кнопка быстрого действия.</summary>
    public void Show(NotificationKind kind, string message, string? detail = null,
                     string? actionLabel = null, Action? actionCallback = null)
    {
        if (Muted) return;
        var s = settings.Current;
        // Скриншот без звука: его делают часто и посреди игры, щелчок на каждый
        // только мешает. Звук остаётся у сохранения повтора и записи.
        if (kind is NotificationKind.Saved)
            NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;

        dispatcher.Enqueue(() =>
        {
            if (kind == NotificationKind.Info && actionCallback is null && _window?.HasActiveAction == true)
                return;

            var (icon, tint) = Look(kind);
            Window().ShowToast(
                // Второй строки по умолчанию нет: у включения повтора и старта записи
                // заголовок самодостаточен, а подпись вроде «идёт запись в файл» только
                // дробила карточку. Без неё заголовок крупнее и стоит по центру
                // (см. ToastWindow.ApplyTitleLayout).
                new ToastContent(message, detail ?? "", icon, tint,
                                 WantsThumbnail: kind is NotificationKind.Saved or NotificationKind.Screenshot,
                                 ActionLabel: actionLabel, ActionCallback: actionCallback),
                s.NotificationPosition, s.NotificationDurationSeconds, Thumbnail);
        });
    }

    public void ShowExport(string path, bool copied = false)
    {
        if (Muted) return;
        var s = settings.Current;
        NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;
        dispatcher.Enqueue(async () =>
        {
            Library.ClipItem? item = null;
            try { item = new Library.ClipItem(path, s.SaveRootPath); }
            catch (Exception ex) { Logging.Log.Warn("Export", ex.Message); }
            var content = ExportContent(item?.SizeText ?? Path.GetFileName(path), copied);
            var window = Window();
            window.ShowToast(content, s.NotificationPosition, s.NotificationDurationSeconds, null);
            // Не подставляем кадр рабочего стола, даже если декодер файла недоступен.
            if (item != null && await Library.ClipThumbnails.LoadAsync(item) == Library.ClipThumbnails.ThumbResult.Ok
                && item.Thumbnail is { } image)
                window.SetThumbnail(content, image);
        });
    }

    internal static ToastContent ExportContent(string detail, bool copied)
    {
        var (icon, tint) = Look(NotificationKind.Saved);
        return new ToastContent(Loc.Text("Готово для отправки", "Ready to share"), copied ? detail + Loc.Text(" · скопировано в буфер", " · copied") : detail, icon, tint);
    }

    /// <summary>Отдельное окно до конца сжатия. Сохранение повтора не заменяет кнопку отмены.</summary>
    public ToastWindow? ShowCompression(string title, Action cancel)
    {
        var s = settings.Current;
        if (Muted || !s.ShowNotifications) return null;
        var (icon, tint) = Look(NotificationKind.Saved);
        var toast = new ToastWindow { CancelAction = cancel };
        toast.ShowToast(new ToastContent("", "", icon, tint, BusyTitle: title),
                        s.NotificationPosition, s.NotificationDurationSeconds, null);
        return toast;
    }

    public void ShowSaving(string busyTitle, double maxWaitSeconds = 10)
    {
        if (Muted) return;
        var s = settings.Current;
        if (!s.ShowNotifications) return;

        dispatcher.Enqueue(() =>
        {
            var (icon, tint) = Look(NotificationKind.Saved);
            Window().ShowToast(
                new ToastContent(Loc.Text("Готово", "Done"), "", icon, tint, BusyTitle: busyTitle, WantsThumbnail: true,
                                 Hint: string.IsNullOrWhiteSpace(s.HotkeySaveReplay) ? null : s.HotkeySaveReplay),
                s.NotificationPosition, s.NotificationDurationSeconds, Thumbnail, maxWaitSeconds);
        });
    }

    /// <summary>Второй этап: файл дописан — капсула разворачивается в карточку.</summary>
    public void CompleteSaving(string title, string? detail, string? actionLabel = null, Action? actionCallback = null)
    {
        if (Muted) return;
        var s = settings.Current;
        NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;
        dispatcher.Enqueue(() => _window?.CompleteToast(title, detail ?? "", actionLabel, actionCallback));
    }

    private ToastWindow Window() => _window ??= new ToastWindow();


    /// <summary>Иконка и цвет плитки под каждый повод.</summary>
    private static (Geometry? Icon, Brush Tint) Look(NotificationKind kind)
    {
        string icon = kind switch
        {
            NotificationKind.Saved      => "Ico.Save",
            NotificationKind.Screenshot => "Ico.Camera",
            NotificationKind.Recording  => "Ico.Rec",
            NotificationKind.Stopped    => "Ico.Stop",
            NotificationKind.Warning    => "Ico.Alert",
            NotificationKind.Info       => "Ico.External",
            _                           => "Ico.Play"
        };
        string tint = kind switch
        {
            NotificationKind.Warning    => "OrangeBrush",
            NotificationKind.Recording  => "RecBrush",
            NotificationKind.Screenshot => "AccentBrush",
            NotificationKind.Stopped    => "GrayBrush",
            _                           => "AccentBrush"
        };
        var app = Application.Current;
        return (app?.TryFindResource(icon) as Geometry,
                app?.TryFindResource(tint) as Brush ?? Brushes.Gray);
    }

    /// <summary>
    /// Кадр из работающего захвата → картинка для карточки. Пиксели уже BGRA,
    /// поэтому кодировать ничего не нужно: BitmapSource берёт их как есть.
    /// </summary>
    private ImageSource? Thumbnail()
    {
        var source = PreviewSource;
        if (source is null) return null;

        try
        {
            (byte[] Bgra, int W, int H)? frame = null;
            // Миниатюра иллюстрирует уже случившееся событие, поэтому последний
            // готовый кадр любого возраста тут подходит: своей сессии захвата ради
            // картинки 180 пикселей шириной поднимать незачем.
            source((device, context, texture) =>
                frame = Capture.ScreenshotService.ReadPixels(device, context, texture),
                   allowStale: true);
            if (frame is null) return null;

            var (pixels, w, h) = Downscale(frame.Value.Bgra, frame.Value.W, frame.Value.H, 180);
            var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }

    /// <summary>Уменьшение ближайшим соседом: для плитки 62 px этого более чем достаточно.</summary>
    private static (byte[] Pixels, int W, int H) Downscale(byte[] src, int srcW, int srcH, int maxWidth)
    {
        int w = Math.Min(maxWidth, srcW);
        int h = Math.Max(1, (int)Math.Round(srcH * (w / (double)srcW)));
        var dst = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * srcH / h * srcW * 4;
            int dstRow = y * w * 4;
            for (int x = 0; x < w; x++)
                Buffer.BlockCopy(src, srcRow + x * srcW / w * 4, dst, dstRow + x * 4, 4);
        }
        return (dst, w, h);
    }
}

/// <summary>Выполнение действия в потоке интерфейса (события конвейера приходят из фоновых).</summary>
public sealed class UiDispatcher(Dispatcher dispatcher)
{
    public void Enqueue(Action action)
    {
        dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }
}
