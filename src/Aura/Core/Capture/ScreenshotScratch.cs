namespace Aura.Core.Capture;

/// <summary>Буфер соседних выделений. Не препятствует сборке мусора даже во время серии снимков.</summary>
internal sealed class ScreenshotScratch
{
    internal const int MaximumBytes = 16 * 1024 * 1024;
    internal const long ReuseMilliseconds = 5_000;
    private WeakReference<byte[]>? _pixels;
    private long _savedAt;

    public void Return(byte[] pixels, long now)
    {
        _pixels = pixels.Length <= MaximumBytes ? new WeakReference<byte[]>(pixels) : null;
        _savedAt = now;
    }

    public byte[]? Take(long now)
    {
        var saved = _pixels;
        _pixels = null;
        return saved is not null && now - _savedAt <= ReuseMilliseconds && saved.TryGetTarget(out var bytes)
            ? bytes : null;
    }
}
