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

    private readonly ToastSequence _sequence = new();

    /// <summary>
    /// Без окон и звуков: самопроверки отладочной копии идут, пока человек может
    /// быть в игре, и уведомления с их звуками ему там не нужны.
    /// </summary>
    public bool Muted { get; set; }

    /// <summary>Разовое уведомление: заголовок, необязательная вторая строка и кнопка быстрого действия.</summary>
    public void Show(NotificationKind kind, string message, string? detail = null,
        string? actionLabel = null, Action? actionCallback = null, string? thumbnailPath = null)
    {
        if (Muted) return;
        var s = settings.Current;
        if (kind == NotificationKind.Saved) NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;
        dispatcher.Enqueue(() =>
        {
            if (kind == NotificationKind.Info && actionCallback is null && _window?.HasActiveAction == true) return;
            var (icon, tint) = Look(kind);
            Present(_sequence.Show(new ToastContent(message, detail ?? "", icon, tint,
                ActionLabel: actionLabel, ActionCallback: actionCallback, ThumbnailPath: thumbnailPath)));
        });
    }

    public void ShowExport(string path, bool copied = false)
    {
        if (Muted) return;
        var s = settings.Current;
        NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;
        dispatcher.Enqueue(() => Present(_sequence.Show(ExportContent(Path.GetFileName(path), copied) with
        { ThumbnailPath = path }), exportCopied: copied));
    }

    internal static ToastContent ExportContent(string detail, bool copied)
    {
        var (icon, tint) = Look(NotificationKind.Saved);
        return new ToastContent(Loc.Text("Готово для отправки", "Ready to share"), ExportDetail(detail, copied), icon, tint);
    }

    private static string ExportDetail(string detail, bool copied) =>
        copied ? detail + Loc.Text(" · скопировано в буфер", " · copied") : detail;

    /// <summary>Отдельное окно до конца сжатия. Сохранение повтора не заменяет кнопку отмены.</summary>
    public ToastWindow? ShowCompression(string title, Action cancel)
    {
        var s = settings.Current;
        if (Muted || !s.ShowNotifications) return null;
        var (icon, tint) = Look(NotificationKind.Saved);
        var toast = new ToastWindow { CancelAction = cancel };
        toast.ShowToast(new ToastContent("", "", icon, tint, BusyTitle: title),
            s.NotificationPosition, s.NotificationDurationSeconds);
        return toast;
    }

    public void ShowSaving(long id, string busyTitle, double maxWaitSeconds = 10)
    {
        if (Muted || !settings.Current.ShowNotifications) return;
        dispatcher.Enqueue(() => Present(_sequence.Begin(SavingContent(id, busyTitle)), maxWaitSeconds));
    }

    internal static ToastContent SavingContent(long id, string busyTitle)
    {
        var (icon, tint) = Look(NotificationKind.Saved);
        return new ToastContent(Loc.Text("Сохранение продолжается", "Still saving"), "",
            icon, tint, BusyTitle: busyTitle, SaveId: id);
    }

    public void CompleteSaving(long id, string path, string title, string? detail, string? actionLabel = null,
        Action? actionCallback = null)
    {
        if (Muted) return;
        var s = settings.Current;
        NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
        if (!s.ShowNotifications) return;
        dispatcher.Enqueue(() =>
        {
            var (icon, tint) = Look(NotificationKind.Saved);
            Present(_sequence.Complete(new ToastContent(title, detail ?? "", icon, tint,
                Hint: string.IsNullOrWhiteSpace(s.HotkeySaveReplay) ? null : s.HotkeySaveReplay,
                ActionLabel: actionLabel, ActionCallback: actionCallback, ThumbnailPath: path, SaveId: id)));
        });
    }

    public void FailSaving(long id, string reason)
    {
        if (Muted || !settings.Current.ShowNotifications) return;
        dispatcher.Enqueue(() =>
        {
            var (icon, tint) = Look(NotificationKind.Warning);
            Present(_sequence.Complete(new ToastContent(Loc.Text("Не удалось сохранить", "Could not save"),
                reason, icon, tint, SaveId: id)));
        });
    }

    private void Present(ToastContent? content, double maxWaitSeconds = 10, bool? exportCopied = null)
    {
        if (content is null) return;
        var s = settings.Current;
        if (_window is null)
        {
            _window = new ToastWindow();
            _window.Dismissed += old => Present(_sequence.Dismiss(old));
        }
        _window.ShowToast(content, s.NotificationPosition, s.NotificationDurationSeconds, maxWaitSeconds);
        if (content.ThumbnailPath is not null) _ = LoadImageAsync(content, _window, s.SaveRootPath, exportCopied);
    }

    private async Task LoadImageAsync(ToastContent content, ToastWindow window, string root, bool? exportCopied)
    {
        try
        {
            Action<string>? describe = exportCopied is bool copied
                ? size => dispatcher.Enqueue(() => window.SetSubtitle(content, ExportDetail(size, copied)))
                : null;
            await _sequence.LoadThumbnailAsync(content, path => ReadThumbnailAsync(path, root, describe),
                image => window.SetThumbnail(content, image));
        }
        catch (Exception ex) { Logging.Log.Warn("Notification", "Миниатюра сохранённого файла: " + ex.Message); }
    }

    internal static Task<ImageSource?> ReadThumbnailAsync(string path, string root, Action<string>? describe = null) => Task.Run(async () =>
    {
        var item = new Library.ClipItem(path, root);
        describe?.Invoke(item.SizeText);
        if (item.IsScreenshot)
        {
            // Снимок области читаем непосредственно из сохранённого файла.
            // Включая случай, когда у Windows ещё нет миниатюры в кэше.
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 180;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        return await Library.ClipThumbnails.LoadAsync(item).ConfigureAwait(false) == Library.ClipThumbnails.ThumbResult.Ok
            ? (ImageSource?)item.Thumbnail : null;
    });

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

}

/// <summary>Выполнение действия в потоке интерфейса (события конвейера приходят из фоновых).</summary>
public sealed class UiDispatcher(Dispatcher dispatcher)
{
    public void Enqueue(Action action)
    {
        dispatcher.BeginInvoke(action, DispatcherPriority.Background);
    }
}
