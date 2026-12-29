using System.Buffers.Binary;
using BoxRef = Aura.Core.Saving.Mp4.Mp4Keyframes.BoxRef;
using TextEncoding = System.Text.Encoding;

namespace Aura.Core.Saving.Mp4;

public static partial class Mp4Trim
{
    internal readonly record struct Sample(long Offset, int Size, long Dts, int Cts, uint Duration, bool Key);

    /// <summary>
    /// Проверка и конвертация читают таблицы последовательно. Только операции
    /// монтажа с произвольным доступом разворачивают их в массивы.
    /// </summary>
    internal sealed record TrackSamples(SourceTrack Header, int Count, IEnumerable<Sample> Samples)
    {
        internal SourceTrack Expand()
        {
            var t = Header;
            t.Sizes = new int[Count];
            t.Offsets = new long[Count];
            t.Dts = new long[Count];
            t.Cts = new int[Count];
            t.Key = new bool[Count];
            int i = 0;
            foreach (var s in Samples)
            {
                t.Sizes[i] = s.Size;
                t.Offsets[i] = s.Offset;
                t.Dts[i] = s.Dts;
                t.Cts[i] = s.Cts;
                t.Key[i] = s.Key;
                t.LastDuration = s.Duration;
                i++;
            }
            return t;
        }
    }

    internal static IEnumerable<TrackSamples> FragmentSamples(IEnumerable<Mp4Defragment.Track> tracks, CancellationToken ct = default)
    {
        foreach (var f in tracks)
        {
            ct.ThrowIfCancellationRequested();
            var header = new SourceTrack
            {
                Id = f.Id, Audio = f.Audio, Timescale = f.Timescale, Width = f.Width, Height = f.Height,
                Name = f.Name, Stsd = f.Stsd, MediaStart = f.MediaStart, Display = f.Display,
            };
            // Во фрагментах отложенный старт AAC находится в tfdt, в обычном MP4 — в edts.
            long dts = f.Audio ? Math.Max(0, f.Index.FirstDts) : 0;
            yield return new TrackSamples(header, f.Index.Sizes.Count, ReadFragments(f.Index, dts, f.Audio, ct));
        }
    }

    private static IEnumerable<Sample> ReadFragments(Mp4Defragment.TrackIndex index, long dts, bool audio, CancellationToken ct)
    {
        int i = 0, sync = 0;
        foreach (var (offset, count) in index.Chunks)
        {
            if (count < 0 || count > index.Sizes.Count - i)
                throw new InvalidDataException("Неверное число сэмплов фрагмента MP4.");
            long at = offset;
            for (int k = 0; k < count; k++, i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                bool key = sync < index.Sync.Count && index.Sync[sync] == i + 1;
                if (key) sync++;
                int size = index.Sizes[i];
                uint duration = index.Durations[i];
                int cts = index.Cts.Count == 0 ? 0 : index.Cts[i];
                yield return new Sample(at, size, dts, cts, duration, key || audio);
                at = checked(at + size);
                dts = checked(dts + duration);
            }
        }
        if (i != index.Sizes.Count) throw new InvalidDataException("Фрагменты описывают не все сэмплы.");
    }

    internal static IEnumerable<TrackSamples> ProgressiveSamples(byte[] moov, int? audioTrackIndex = null,
        CancellationToken ct = default, bool allowVideoEndSample = false)
    {
        long movieTimescale = 1000;
        if (Mp4Keyframes.Find(moov, 8, moov.Length, "mvhd") is { } mvhd)
            movieTimescale = U32(moov, mvhd.Body + 4 + (moov[mvhd.Body] == 1 ? 16 : 8));
        if (movieTimescale <= 0) throw new NotSupportedException("нулевая шкала фильма");

        int nextAudioTrack = 0;
        foreach (var trak in Mp4Keyframes.Children(moov, 8, moov.Length).Where(b => b.Type == "trak"))
        {
            ct.ThrowIfCancellationRequested();
            if (Mp4Keyframes.Find(moov, trak.Body, trak.End, "mdia") is not { } mdia ||
                Mp4Keyframes.Find(moov, mdia.Body, mdia.End, "hdlr") is not { } hdlr ||
                Mp4Keyframes.Find(moov, mdia.Body, mdia.End, "mdhd") is not { } mdhd ||
                Mp4Keyframes.Find(moov, trak.Body, trak.End, "tkhd") is not { } tkhd ||
                Mp4Keyframes.FindPath(moov, mdia, "minf", "stbl") is not { } stbl) continue;
            string handler = TextEncoding.ASCII.GetString(moov, hdlr.Body + 8, 4);
            if (handler is not ("vide" or "soun")) continue;
            if (audioTrackIndex.HasValue && (handler != "soun" || nextAudioTrack++ != audioTrackIndex.Value)) continue;
            if (tkhd.End - tkhd.Body < (moov[tkhd.Body] == 1 ? 96 : 84))
                throw new InvalidDataException("Обрезан заголовок tkhd.");

            var t = new SourceTrack
            {
                Audio = handler == "soun",
                Id = (int)U32(moov, tkhd.Body + 4 + (moov[tkhd.Body] == 1 ? 16 : 8)),
                Width = (int)(U32(moov, tkhd.End - 8) >> 16),
                Height = (int)(U32(moov, tkhd.End - 4) >> 16),
                Display = handler == "vide" ? moov.AsSpan(tkhd.End - 44, 44).ToArray() : null,
                Timescale = (int)U32(moov, mdhd.Body + 4 + (moov[mdhd.Body] == 1 ? 16 : 8)),
            };
            if (t.Timescale <= 0) continue;
            int nameStart = hdlr.Body + 24;
            int nameEnd = nameStart < hdlr.End ? Array.IndexOf(moov, (byte)0, nameStart, hdlr.End - nameStart) : -1;
            t.Name = nameStart < hdlr.End ? TextEncoding.UTF8.GetString(moov, nameStart, (nameEnd < 0 ? hdlr.End : nameEnd) - nameStart) : "";
            var (emptyMovie, mediaStart) = Mp4Keyframes.EditList(moov, trak, out var endMovie);
            t.EditEndSeconds = endMovie / (double)movieTimescale;
            t.EmptySeconds = (double)emptyMovie / movieTimescale;
            t.MediaStart = mediaStart;

            if (Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stsd") is not { } stsd ||
                Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stsz") is not { } stsz ||
                Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stsc") is not { } stsc ||
                Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stts") is not { } stts)
                throw new NotSupportedException("неполная таблица сэмплов");
            t.Stsd = moov.AsSpan(stsd.Start, stsd.End - stsd.Start).ToArray();

            var (fixedSize, count) = Mp4Keyframes.SampleSizes(moov, stsz);
            // При фиксированном размере stsz занимает всего 20 байт независимо
            // от числа пакетов. Проверяем число до выделения массивов для монтажа.
            if (fixedSize > 0)
            {
                long remaining = count;
                foreach (var (_, per) in Chunks(moov, stbl, stsc))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((remaining -= per) < 0) break;
                }
                if (remaining != 0) throw new InvalidDataException("Таблицы stsc и stsz не согласованы.");
            }
            var samples = ReadProgressiveSamples(moov, stbl, stsc, stts, stsz, fixedSize, count, ct,
                allowVideoEndSample && !t.Audio);
            yield return new TrackSamples(t, count, samples);
        }
    }

    private static IEnumerable<Sample> ReadProgressiveSamples(byte[] moov, BoxRef stbl, BoxRef stsc,
        BoxRef stts, BoxRef stsz, int fixedSize, int count, CancellationToken ct, bool allowEndSample)
    {
        var ctts = Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "ctts");
        var stss = Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stss");
        using var durations = new Mp4Keyframes.TimingCursor(moov, stts, signed: false);
        using var offsets = ctts is { } c ? new Mp4Keyframes.TimingCursor(moov, c, signed: moov[c.Body] == 1) : null;
        var sync = new Mp4Keyframes.SyncCursor(moov, stss);
        int i = 0;
        long dts = 0;
        foreach (var (at, per) in Chunks(moov, stbl, stsc))
        {
            if (per > count - i) throw new InvalidDataException("В stsc больше сэмплов, чем в stsz.");
            long position = at;
            for (int k = 0; k < per; k++, i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                int size = fixedSize != 0 ? fixedSize : (int)U32(moov, stsz.Body + 12 + i * 4);
                uint duration = (uint)durations.Next();
                int cts = checked((int)(offsets?.Next() ?? 0));
                // MediaComposition иногда добавляет кадр ровно на границе конца видео
                // с нулевой дельтой stts. Принимаем его только при чтении входа редактора.
                if (size <= 0 || duration == 0 && !(allowEndSample && i > 0 && i == count - 1))
                    throw new InvalidDataException("Пустой сэмпл MP4.");
                yield return new Sample(position, size, dts, cts, duration, sync.IsKey(i + 1));
                dts = checked(dts + duration);
                position = checked(position + size);
            }
        }
        if (i != count) throw new InvalidDataException("Таблицы stsc и stsz не согласованы.");
        sync.RequireEnd();
        durations.RequireEnd();
        offsets?.RequireEnd();
    }

    private static IEnumerable<(long Offset, int Count)> Chunks(byte[] moov, BoxRef stbl, BoxRef stsc)
    {
        var chunks = Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stco") ??
                     Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "co64") ??
                     throw new NotSupportedException("Нет таблицы кусков MP4.");
        int width = chunks.Type == "co64" ? 8 : 4;
        int total = Mp4Keyframes.Rows(moov, chunks, width), entries = Mp4Keyframes.Rows(moov, stsc, 12);
        if ((entries == 0) != (total == 0)) throw new InvalidDataException("Не совпадают stsc и таблица кусков.");
        for (int e = 0; e < entries; e++)
        {
            int p = stsc.Body + 8 + e * 12;
            int first = (int)U32(moov, p);
            int per = (int)U32(moov, p + 4);
            int next = e + 1 < entries ? (int)U32(moov, p + 12) : total + 1;
            if (first < 1 || (e == 0 && first != 1) || next <= first || next > total + 1 || per <= 0)
                throw new InvalidDataException("Неверный диапазон кусков stsc.");
            for (int c = first; c < next; c++)
            {
                int pos = chunks.Body + 8 + (c - 1) * width;
                long offset = width == 8 ? BinaryPrimitives.ReadInt64BigEndian(moov.AsSpan(pos)) : U32(moov, pos);
                if (offset < 0) throw new InvalidDataException("Неверное смещение в co64.");
                yield return (offset, per);
            }
        }
    }
}
