namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Столбец растущего индекса. Для постоянных значений (обычно длительность
/// кадра и нулевой CTS) достаточно одного числа на страницу. При смене значения
/// разворачивается только эта страница. Произвольный доступ остаётся O(1).
/// </summary>
internal sealed class SampleColumn<T> : IReadOnlyList<T> where T : unmanaged, IEquatable<T>
{
    private const int PageSize = 1024;
    private readonly List<Page> _pages = [];
    private sealed class Page(T first)
    {
        internal readonly T First = first;
        internal T[]? Values;
    }

    public int Count { get; private set; }
    private T _last;
    internal int RunCount { get; private set; }
    internal bool IsConstant => RunCount <= 1;
    internal int DensePages => _pages.Count(p => p.Values != null);

    internal void Add(T value)
    {
        int at = Count % PageSize;
        if (at == 0) _pages.Add(new Page(value));
        var page = _pages[^1];
        if (Count == 0 || !value.Equals(_last)) RunCount++;
        _last = value;
        if (page.Values == null)
        {
            if (value.Equals(page.First))
            {
                Count++;
                return;
            }
            page.Values = new T[PageSize];
            page.Values.AsSpan(0, at).Fill(page.First);
        }
        page.Values[at] = value;
        Count++;
    }

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            var page = _pages[index / PageSize];
            return page.Values == null ? page.First : page.Values[index % PageSize];
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Общие таблицы готового MP4 для повтора, записи и монтажа. Пишем серии
/// прямо в бокс, затем подставляем их количество без второго списка в памяти.
/// </summary>
internal static class Mp4SampleTables
{
    internal static void Timing<T>(BoxWriter w, string type, byte version, IReadOnlyList<T> column, Action<T> write)
        where T : unmanaged, IEquatable<T>
    {
        w.BeginFull(type, version, 0);
        int countAt = w.Length;
        w.U32(0);
        uint runs = 0;
        for (int start = 0; start < column.Count;)
        {
            T value = column[start];
            int end = column is SampleColumn<T> { IsConstant: true } ? column.Count : start + 1;
            while (end < column.Count && value.Equals(column[end])) end++;
            w.U32((uint)(end - start));
            write(value);
            runs++;
            start = end;
        }
        w.PatchU32(countAt, runs);
        w.End();
    }

    internal static void Chunks<T>(BoxWriter w, IReadOnlyList<(T, int Count)> chunks)
    {
        w.BeginFull("stsc", 0, 0);
        int countAt = w.Length;
        w.U32(0);
        uint runs = 0;
        for (int c = 0; c < chunks.Count; c++)
        {
            int per = chunks[c].Count;
            if (c > 0 && chunks[c - 1].Count == per) continue;
            w.U32((uint)c + 1);
            w.U32((uint)per);
            w.U32(1);
            runs++;
        }
        w.PatchU32(countAt, runs);
        w.End();
    }

    internal static void Sizes(BoxWriter w, IReadOnlyList<int> sizes)
    {
        w.BeginFull("stsz", 0, 0);
        int fixedSize = sizes.Count > 0 && sizes is SampleColumn<int> { IsConstant: true } ? sizes[0] : 0;
        w.U32((uint)fixedSize);
        w.U32((uint)sizes.Count);
        if (fixedSize == 0)
            for (int i = 0; i < sizes.Count; i++) w.U32((uint)sizes[i]);
        w.End();
    }
}
