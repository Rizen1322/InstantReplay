namespace Aura.Core.Engine;

/// <summary>История смены активной игры в шкале времени видео.</summary>
internal sealed class ClipGameHistory
{
    private readonly LinkedList<(long Ticks, string Game)> _changes = new();
    private long End { get; init; } = long.MaxValue;

    public void Observe(long ticks, string game, long durationTicks)
    {
        lock (_changes)
        {
            if (_changes.Last is { } last && last.Value.Ticks > ticks) return;
            if (!string.Equals(_changes.Last?.Value.Game, game, StringComparison.OrdinalIgnoreCase))
                _changes.AddLast((ticks, game));

            // Оставляем одну отметку перед началом буфера. Её интервал
            // продолжается до следующей смены, а снимок может захватывать GOP.
            long oldest = ticks - Math.Max(0, durationTicks) - 4 * TimeSpan.TicksPerSecond;
            while (_changes.First?.Next is { } next && next.Value.Ticks <= oldest)
                _changes.RemoveFirst();
        }
    }

    // У предыдущего формата собственная история. Новый старт очищает живую
    // историю, а сохранение может запросить только последние секунды старой.
    internal ClipGameHistory Snapshot(long start, long end)
    {
        var copy = new ClipGameHistory { End = Math.Min(End, end) };
        if (start >= copy.End) return copy;
        lock (_changes)
        {
            for (var node = _changes.Last; node is not null; node = node.Previous)
            {
                var (ticks, game) = node.Value;
                if (ticks >= copy.End) continue;
                copy._changes.AddFirst((Math.Max(start, ticks), game));
                if (ticks <= start) break;
            }
        }
        return copy;
    }

    public string? ForClip(long start, long end)
    {
        end = Math.Min(End, end);
        lock (_changes)
        {
            // От конца к началу. При одинаковой длительности побеждает
            // последняя игра. Рабочий стол учитывается наравне с играми.
            var durations = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            for (var node = _changes.Last; node is not null && end > start; node = node.Previous)
            {
                var (ticks, game) = node.Value;
                if (ticks >= end) continue;
                durations[game] = durations.GetValueOrDefault(game) + end - Math.Max(start, ticks);
                end = ticks;
            }
            return durations.Count == 0 ? null : durations.MaxBy(p => p.Value).Key;
        }
    }

    public void Clear()
    {
        lock (_changes) _changes.Clear();
    }
}
