using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Aura.Core.Tools;

/// <summary>Обе стороны истории делят один бюджет. Ближайшие состояния важнее дальних.</summary>
internal sealed class EditHistory<T> where T : class
{
    private readonly record struct Entry(T State, long Bytes);
    private readonly LinkedList<Entry> _undo = new(), _redo = new();
    private readonly Func<T, long> _estimate;
    private readonly int _limit;
    private readonly long _budget;
    private readonly bool _allowRedo;

    public EditHistory(Func<T, long> estimate, int limit = 128, long budget = 32 * 1024 * 1024, bool allowRedo = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        _estimate = estimate;
        _limit = limit;
        _budget = budget;
        _allowRedo = allowRedo;
    }

    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public long EstimatedBytes { get; private set; }
    public T? Nearest => _undo.Last?.Value.State ?? _redo.Last?.Value.State;

    public void Remember(T state)
    {
        Clear(_redo);
        if (_undo.Last is { } recent && EqualityComparer<T>.Default.Equals(recent.Value.State, state)) return;
        Push(_undo, state);
    }

    public bool TryUndo(T current, [NotNullWhen(true)] out T? previous) =>
        Move(_undo, _allowRedo ? _redo : null, current, out previous);

    public bool TryRedo(T current, [NotNullWhen(true)] out T? next) =>
        Move(_redo, _undo, current, out next);

    private bool Move(LinkedList<Entry> from, LinkedList<Entry>? to, T current, [NotNullWhen(true)] out T? state)
    {
        if (from.Last is not { } last) { state = null; return false; }
        state = last.Value.State;
        EstimatedBytes -= last.Value.Bytes;
        from.RemoveLast();
        if (to is not null) Push(to, current);
        return true;
    }

    private void Push(LinkedList<Entry> destination, T state)
    {
        long bytes = _estimate(state);
        if (bytes > _budget)
        {
            // Через несохранённое состояние переходить нельзя: иначе одна отмена
            // неожиданно убрала бы сразу несколько правок.
            Clear(destination);
            return;
        }
        destination.AddLast(new Entry(state, bytes));
        EstimatedBytes += bytes;
        while (_undo.Count + _redo.Count > _limit || EstimatedBytes > _budget)
        {
            var farthest = _undo.Count > _redo.Count || (_undo.Count == _redo.Count && destination == _redo)
                ? _undo : _redo;
            EstimatedBytes -= farthest.First!.Value.Bytes;
            farthest.RemoveFirst();
        }
    }

    private void Clear(LinkedList<Entry> branch)
    {
        foreach (var entry in branch) EstimatedBytes -= entry.Bytes;
        branch.Clear();
    }

    public void Clear()
    {
        Clear(_undo);
        Clear(_redo);
    }
}

internal static class EditSnapshot
{
    // Сегменты и дорожки — неизменяемые записи. Снимки разделяют неизменённые
    // ветви дерева. При вставке или удалении сдвиг хвоста не копирует весь список.
    public static ImmutableList<T> Capture<T>(IReadOnlyList<T> items, ImmutableList<T>? previous) where T : class
    {
        if (previous is null) return items.ToImmutableList();
        if (items.Count == previous.Count)
        {
            ImmutableList<T>.Builder? changed = null;
            int i = 0;
            foreach (var item in previous)
            {
                if (!ReferenceEquals(items[i], item)) (changed ??= previous.ToBuilder())[i] = items[i];
                i++;
            }
            return changed?.ToImmutable() ?? previous;
        }

        int first = 0, tail = 0, common = Math.Min(items.Count, previous.Count);
        while (first < common && ReferenceEquals(items[first], previous[first])) first++;
        while (tail < common - first && ReferenceEquals(items[^(tail + 1)], previous[^(tail + 1)])) tail++;
        int inserted = items.Count - first - tail;
        var result = previous.RemoveRange(first, previous.Count - first - tail);
        return inserted == 0 ? result : result.InsertRange(first, Enumerable.Range(first, inserted).Select(i => items[i]));
    }

    // Консервативная оценка x64 с запасом на узлы дерева, записи и строки.
    // Повторные ссылки оплачиваются целиком, медиаданные в снимки не входят.
    public static long EstimateBytes(ImmutableList<VideoSegment> parts, int tracks = 0)
    {
        long bytes = 256L + 96L * tracks;
        foreach (var part in parts)
        {
            bytes += 224L + 2L * part.Path.Length;
            foreach (var sound in part.AudioEvents)
                bytes += 176L + 2L * (sound.SourcePath?.Length ?? 0);
        }
        return bytes;
    }
}
