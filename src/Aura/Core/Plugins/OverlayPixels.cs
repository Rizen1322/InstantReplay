namespace Aura.Core.Plugins;

/// <summary>
/// Пул одного слоя неизменного размера. Новый растр готовится отдельно.
/// Буфер снова доступен для записи лишь после последней загрузки в GPU.
/// </summary>
internal sealed class OverlayPixels(int size)
{
    private sealed class Slot(byte[] pixels)
    {
        internal readonly byte[] Pixels = pixels;
        internal int Readers;
    }

    private readonly object _producer = new();
    private readonly object _sync = new();
    private Slot? _visible, _spare;
    private long _version;

    internal OverlayPixels(byte[] pixels) : this(pixels.Length)
    {
        _visible = new Slot(pixels);
        _version = 1;
    }

    internal long Publish(Action<byte[]> copy)
    {
        lock (_producer)
        {
            Slot next;
            lock (_sync)
            {
                next = _spare ?? new Slot(new byte[size]);
                _spare = null;
            }
            // Если CopyPixels завершится ошибкой, видимая версия не изменится.
            copy(next.Pixels);
            lock (_sync)
            {
                if (_visible is { Readers: 0 } previous) _spare = previous;
                _visible = next;
                return ++_version;
            }
        }
    }

    internal sealed class Lease(byte[] pixels, long version, Action release) : IDisposable
    {
        internal readonly byte[] Pixels = pixels;
        internal readonly long Version = version;
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    internal Lease ReadLatest()
    {
        lock (_sync)
        {
            var current = _visible ?? throw new InvalidOperationException("Слой не опубликован.");
            current.Readers++;
            return new Lease(current.Pixels, _version, () =>
            {
                lock (_sync)
                    if (--current.Readers == 0 && current != _visible)
                        _spare ??= current;
            });
        }
    }
}
