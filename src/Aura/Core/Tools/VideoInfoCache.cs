namespace Aura.Core.Tools;

public sealed record VideoFileInfo(TimeSpan Duration, int Width, int Height, double Fps, int AudioTracks, bool Transformed = false)
{
    /// <summary>FourCC видеокодека по данным VLC ("av01", "hevc", "h264"…); null — неизвестен.</summary>
    public string? VideoCodec { get; init; }
    public bool Anamorphic { get; init; }
}

/// <summary>Недавние исходники редактора. Не держим пути всех клипов и временных файлов до выхода из Aura.</summary>
internal sealed class VideoInfoCache
{
    private sealed record Entry(string Path, long Length, DateTime WriteUtc, VideoFileInfo Info);

    private readonly int _capacity;
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _byPath = new(StringComparer.OrdinalIgnoreCase);

    internal VideoInfoCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    // Под замком только работа со списком. Файл и VLC читаются снаружи.
    internal VideoFileInfo? Get(string path, long length, DateTime writeUtc)
    {
        lock (_byPath)
        {
            if (!_byPath.TryGetValue(path, out var node)) return null;
            _recent.Remove(node);
            if (node.Value.Length != length || node.Value.WriteUtc != writeUtc)
            {
                _byPath.Remove(path);
                return null;
            }
            _recent.AddFirst(node);
            return node.Value.Info;
        }
    }

    internal void Store(string path, long length, DateTime writeUtc, VideoFileInfo info)
    {
        lock (_byPath)
        {
            if (_byPath.Remove(path, out var previous)) _recent.Remove(previous);
            if (_byPath.Count == _capacity)
            {
                _byPath.Remove(_recent.Last!.Value.Path);
                _recent.RemoveLast();
            }
            _byPath.Add(path, _recent.AddFirst(new Entry(path, length, writeUtc, info)));
        }
    }
}
