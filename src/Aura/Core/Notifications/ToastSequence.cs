using System.Windows.Media;
using Aura.Notifications;

namespace Aura.Core.Notifications;

/// <summary>Состояние единственного окна на UI-потоке. Результат чужой записи
/// ждёт освобождения карточки, не подменяя её заголовок, действие или картинку.</summary>
internal sealed class ToastSequence
{
    private readonly Queue<ToastContent> _results = new();
    private long _latest;
    public ToastContent? Current { get; private set; }

    public ToastContent Show(ToastContent content) => Current = content;

    public ToastContent? Begin(ToastContent content)
    {
        if (content.SaveId is not long id || id <= _latest) return null;
        _latest = id;
        return Show(content);
    }

    public ToastContent? Complete(ToastContent content)
    {
        if (content.SaveId is not long id) throw new ArgumentException(nameof(content));
        _latest = Math.Max(_latest, id);
        if (Current is null || Current.SaveId == id) return Show(content);
        _results.Enqueue(content);
        return null;
    }

    public ToastContent? Dismiss(ToastContent content)
    {
        if (!ReferenceEquals(Current, content)) return null;
        return Current = _results.TryDequeue(out var result) ? result : null;
    }

    public async Task LoadThumbnailAsync(ToastContent content, Func<string, Task<ImageSource?>> read,
        Action<ImageSource> apply)
    {
        if (!ReferenceEquals(Current, content) || string.IsNullOrWhiteSpace(content.ThumbnailPath)) return;
        var image = await read(content.ThumbnailPath);
        if (image is not null && ReferenceEquals(Current, content)) apply(image);
    }
}
