using System.Buffers.Binary;
using TextEncoding = System.Text.Encoding;

namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Время ключевых кадров видео в готовом MP4: по таблицам moov, без декодирования.
///
/// ЗАЧЕМ. Быстрый экспорт фрагмента копирует видео без перекодирования, и
/// начаться оно может только с ключевого кадра. ffmpeg с <c>-ss</c> перед входом
/// берёт видео с ключевого кадра ДО точки старта, а звук режет ровно по точке:
/// в начале фрагмента до двух секунд картинки без звука. Зная ключевые кадры,
/// старт ставим точно на кадр, и звук идёт с того же места.
///
/// Время считается так же, как его видит ffmpeg: DTS + CTS, минус начало медиа
/// в списке правок (elst) плюс пустой отрезок перед ним.
/// </summary>
public static class Mp4Keyframes
{
    internal const int MaxMoovBytes = 256 << 20;

    /// <summary>Времена ключевых кадров первой видеодорожки по возрастанию; пусто, если прочитать не вышло.</summary>
    public static IReadOnlyList<double> Read(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            byte[]? moov = ReadTopLevel(file, "moov");
            return moov is null ? [] : FromMoov(moov);
        }
        catch (Exception ex)
        {
            Logging.Log.Info("Editor", $"Не прочитаны ключевые кадры {Path.GetFileName(path)}: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Ключевой кадр, с которого начать фрагмент: последний не позже
    /// <paramref name="start"/>. Видео и раньше начиналось с него, только без
    /// звука; брать следующий значило бы отрезать часть выбранного момента.
    /// Если такого нет, первый кадр раньше <paramref name="end"/>; null — кадров нет.
    /// </summary>
    public static double? StartFor(IReadOnlyList<double> keyframes, double start, double end)
    {
        double? before = null;
        foreach (double k in keyframes)
        {
            if (k <= start + 1e-6) before = k;
            else return before ?? (k < end - 0.05 ? k : null);
        }
        return before;
    }

    internal static IReadOnlyList<double> FromMoov(byte[] moov)
    {
        long movieTimescale = 1000;
        if (Find(moov, 8, moov.Length, "mvhd") is { } mvhd)
            movieTimescale = moov[mvhd.Body] == 1
                ? BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(mvhd.Body + 4 + 16))
                : BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(mvhd.Body + 4 + 8));

        foreach (var trak in Children(moov, 8, moov.Length).Where(b => b.Type == "trak"))
        {
            var mdia = Find(moov, trak.Body, trak.End, "mdia");
            if (mdia is not { } m) continue;
            var hdlr = Find(moov, m.Body, m.End, "hdlr");
            if (hdlr is not { } h || TextEncoding.ASCII.GetString(moov, h.Body + 8, 4) != "vide") continue;

            var mdhd = Find(moov, m.Body, m.End, "mdhd");
            if (mdhd is not { } md) continue;
            long timescale = moov[md.Body] == 1
                ? BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(md.Body + 4 + 16))
                : BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(md.Body + 4 + 8));
            if (timescale <= 0 || movieTimescale <= 0) return [];

            var (emptyMovie, mediaStart) = EditList(moov, trak);
            var stbl = FindPath(moov, m, "minf", "stbl");
            if (stbl is not { } st) return [];

            var deltas = EnumerateRuns(moov, Find(moov, st.Body, st.End, "stts"), signed: false);
            var ctts = Find(moov, st.Body, st.End, "ctts");
            using var offsets = ctts is { } c ? new TimingCursor(moov, c, signed: moov[c.Body] == 1) : null;
            var sync = new SyncCursor(moov, Find(moov, st.Body, st.End, "stss"));
            int? total = Find(moov, st.Body, st.End, "stsz") is { } sizes ? SampleSizes(moov, sizes).Count : null;
            var result = new List<double>();
            long dts = 0;
            int sample = 0;
            foreach (var (count, delta) in deltas)
            {
                if (count > (total ?? int.MaxValue) - sample)
                    throw new InvalidDataException("Слишком много сэмплов в stts.");
                for (uint i = 0; i < count; i++)
                {
                    sample++;
                    long cts = offsets?.Next() ?? 0;
                    if (sync.IsKey(sample))
                        result.Add((double)emptyMovie / movieTimescale + (double)checked(dts + cts - mediaStart) / timescale);
                    dts = checked(dts + delta);
                }
            }
            offsets?.RequireEnd();
            sync.RequireEnd();
            if (total.HasValue && sample != total.Value) throw new InvalidDataException("Неполная таблица stts.");
            result.Sort();
            return result;
        }
        return [];
    }

    /// <summary>Пустой отрезок перед медиа (в единицах фильма) и начало медиа (в единицах дорожки).</summary>
    internal static void RequireSimpleEdits(byte[] moov)
    {
        foreach (var track in Children(moov, 8, moov.Length).Where(b => b.Type == "trak"))
            EditList(moov, track, requireSimple: true);
    }

    internal static (long EmptyMovie, long MediaStart) EditList(byte[] moov, BoxRef trak, bool requireSimple = false) =>
        EditList(moov, trak, out _, requireSimple);

    internal static (long EmptyMovie, long MediaStart) EditList(byte[] moov, BoxRef trak, out long? editEnd,
        bool requireSimple = false)
    {
        editEnd = null;
        var edits = ReadEdits(moov, trak);
        long empty = 0;
        for (int i = 0; i < edits.Count; i++)
        {
            var (duration, mediaTime) = edits[i];
            if (mediaTime == -1) { empty = checked(empty + duration); continue; }
            if (requireSimple && i + 1 < edits.Count)
                throw new NotSupportedException("Сложный список правок MP4 требует перекодирования.");
            if (i + 1 == edits.Count && duration > 0) editEnd = checked(empty + duration);
            return (empty, mediaTime);
        }
        return (empty, 0);
    }

    internal static IReadOnlyList<(long Duration, long MediaTime)> ReadEdits(byte[] moov, BoxRef trak)
    {
        var edts = Find(moov, trak.Body, trak.End, "edts");
        if (edts is not { } e || Find(moov, e.Body, e.End, "elst") is not { } elst) return [];
        if (elst.End - elst.Body < 8) throw new InvalidDataException("Неполный список правок MP4.");
        int version = moov[elst.Body];
        int count = (int)BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(elst.Body + 4));
        int pos = elst.Body + 8;
        if (version > 1 || count < 0 || count > (elst.End - pos) / (version == 1 ? 20 : 12))
            throw new InvalidDataException("Повреждённый список правок MP4.");
        var edits = new (long, long)[count];
        for (int i = 0; i < count; i++)
        {
            long duration, mediaTime;
            if (version == 1)
            {
                duration = (long)BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(pos));
                mediaTime = BinaryPrimitives.ReadInt64BigEndian(moov.AsSpan(pos + 8));
                pos += 20;
            }
            else
            {
                duration = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(pos));
                mediaTime = BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(pos + 4));
                pos += 12;
            }
            if (duration < 0 || mediaTime < -1) throw new InvalidDataException("Неверное время правки MP4.");
            if (BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(pos - 4)) != 0x00010000)
                throw new NotSupportedException("Изменение скорости в списке правок MP4 не поддерживается.");
            edits[i] = (duration, mediaTime);
        }
        return edits;
    }

    internal static int Rows(byte[] moov, BoxRef box, int rowSize)
    {
        if (box.End - box.Body < 8) throw new InvalidDataException($"Обрезана таблица {box.Type}.");
        int n = BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(box.Body + 4));
        if (n < 0 || n > (box.End - box.Body - 8) / rowSize)
            throw new InvalidDataException($"Неверная длина таблицы {box.Type}.");
        return n;
    }

    internal static (int FixedSize, int Count) SampleSizes(byte[] moov, BoxRef box)
    {
        if (box.End - box.Body < 12) throw new InvalidDataException("Обрезана таблица stsz.");
        int size = BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(box.Body + 4));
        int count = BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(box.Body + 8));
        if (count < 0 || size < 0 || (size == 0 && count > (box.End - box.Body - 12) / 4))
            throw new InvalidDataException("Неверное число сэмплов в stsz.");
        return (size, count);
    }

    internal sealed class SyncCursor(byte[] moov, BoxRef? box)
    {
        private readonly int _keys = box is { } table ? Rows(moov, table, 4) : 0;
        private int _next;

        internal bool IsKey(int oneBased)
        {
            if (box is not { } ss) return true;
            if (_next == _keys) return false;
            int key = BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(ss.Body + 8 + _next * 4));
            if (key < oneBased) throw new InvalidDataException("Нарушена нумерация ключевых кадров в stss.");
            if (key != oneBased) return false;
            _next++;
            return true;
        }

        internal void RequireEnd()
        {
            if (_next != _keys) throw new InvalidDataException("Неверные номера ключевых кадров в stss.");
        }
    }

    internal sealed class TimingCursor(byte[] moov, BoxRef box, bool signed) : IDisposable
    {
        private readonly IEnumerator<(uint Count, long Value)> _runs = Mp4Keyframes.EnumerateRuns(moov, box, signed).GetEnumerator();
        private uint _remaining;

        internal long Next()
        {
            if (_remaining == 0)
            {
                if (!_runs.MoveNext()) throw new InvalidDataException($"{box.Type} короче stsz.");
                _remaining = _runs.Current.Count;
            }
            _remaining--;
            return _runs.Current.Value;
        }

        internal void RequireEnd()
        {
            if (_remaining != 0 || _runs.MoveNext()) throw new InvalidDataException($"{box.Type} длиннее stsz.");
        }

        public void Dispose() => _runs.Dispose();
    }

    internal static IEnumerable<(uint Count, long Value)> EnumerateRuns(byte[] moov, BoxRef? box, bool signed)
    {
        if (box is not { } b) yield break;
        int n = Rows(moov, b, 8);
        for (int i = 0; i < n; i++)
        {
            int at = b.Body + 8 + i * 8;
            uint count = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(at));
            long value = signed
                ? BinaryPrimitives.ReadInt32BigEndian(moov.AsSpan(at + 4))
                : BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(at + 4));
            if (count > 0) yield return (count, value);
        }
    }

    internal readonly record struct BoxRef(string Type, int Start, int Body, int End);

    internal static IEnumerable<BoxRef> Children(byte[] data, int start, int end)
    {
        int pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            int header = 8;
            if (size == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < header || pos + size > end) yield break;
            yield return new BoxRef(TextEncoding.ASCII.GetString(data, pos + 4, 4), pos, pos + header, pos + (int)size);
            pos += (int)size;
        }
    }

    internal static BoxRef? Find(byte[] data, int start, int end, string type)
    {
        foreach (var b in Children(data, start, end))
            if (b.Type == type) return b;
        return null;
    }

    internal static BoxRef? FindPath(byte[] data, BoxRef parent, params string[] path)
    {
        BoxRef current = parent;
        foreach (string part in path)
        {
            if (Find(data, current.Body, current.End, part) is not { } next) return null;
            current = next;
        }
        return current;
    }

    internal static byte[]? ReadTopLevel(Stream file, string type) => ReadBox(file, type, default);

    internal static byte[]? ReadBox(Stream file, string type, CancellationToken ct)
    {
        var header = new byte[16];
        long pos = 0;
        while (pos + 8 <= file.Length)
        {
            ct.ThrowIfCancellationRequested();
            file.Position = pos;
            if (file.Read(header, 0, 8) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = 8;
            if (size == 1)
            {
                if (file.Read(header, 8, 8) < 8) return null;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0) size = file.Length - pos;
            if (size < headerSize || size > file.Length - pos) return null;
            if (TextEncoding.ASCII.GetString(header, 4, 4) == type)
            {
                if (size > MaxMoovBytes) return null;
                var box = new byte[size];
                file.Position = pos;
                for (int offset = 0; offset < box.Length; offset += 1 << 20)
                {
                    ct.ThrowIfCancellationRequested();
                    file.ReadExactly(box, offset, Math.Min(box.Length - offset, 1 << 20));
                }
                return box;
            }
            pos += size;
        }
        return null;
    }
}
