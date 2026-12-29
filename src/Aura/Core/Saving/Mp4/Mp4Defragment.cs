using System.Buffers.Binary;
using TextEncoding = System.Text.Encoding;

namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Превращение фрагментированного MP4 в обычный, не трогая данные кадров.
///
/// ЗАЧЕМ. Запись в файл идёт фрагментами: так файл переживает падение процесса.
/// Но Vegas (и часть старых редакторов) фрагментированный MP4 не открывает вовсе,
/// хотя DaVinci, Premiere и плееры открывают. Обычный MP4 открывают все.
///
/// КАК. В конец файла дописывается обычный moov с полными таблицами сэмплов, а
/// старый заголовок, moof и mfra переименовываются в «free». Данные остаются на
/// своих местах внутри mdat, поэтому на часовой записи это доли секунды. Новый
/// moov пишется раньше переименований: упади на середине — у файла останутся оба
/// оглавления, и фрагментированное по-прежнему читается.
/// </summary>
public static partial class Mp4Defragment
{
    /// <summary>Сэмплы одной дорожки для обычного оглавления.</summary>
    internal sealed class TrackIndex(bool recordVideoTables = true)
    {
        public readonly SampleColumn<int> Sizes = new();
        public readonly SampleColumn<uint> Durations = new();
        public readonly SampleColumn<int> Cts = new();
        public readonly List<int> Sync = [];                     // номера ключевых, с 1
        public readonly List<(long Offset, int Count)> Chunks = [];
        public long FirstDts = -1;
        public long MediaDuration;
        public long PresentationEnd;

        // Верхняя оценка только для строк таблиц. На кусок достаточно одной
        // записи stsc (12 байт) и одного 64-битного смещения co64.
        internal long TableBytesUpperBound =>
            (Sizes.IsConstant ? 0 : 4L * Sizes.Count) + 8L * Durations.RunCount +
            (Cts.Count == 0 || Cts.IsConstant && Cts[0] == 0 ? 0 : 8L * Cts.RunCount) +
            (Sync.Count == Sizes.Count ? 0 : 4L * Sync.Count) + 20L * Chunks.Count;

        public void Add(int size, uint duration, int cts, bool key)
        {
            Sizes.Add(size);
            Durations.Add(duration);
            // Упрощённый индекс допустим только при записи AAC: WriteTrak не
            // строит ctts/stss для звука. Разбор фрагментов для монтажа оставляем полным.
            if (recordVideoTables)
            {
                Cts.Add(cts);
                if (key) Sync.Add(Sizes.Count);
            }
            MediaDuration += duration;
            PresentationEnd = Math.Max(PresentationEnd, MediaDuration + cts);
        }
    }

    /// <summary>
    /// Всё о дорожке, что нужно для её trak. <paramref name="EditMovie"/> ≥ 0 задаёт
    /// список правок явно (вырезка фрагмента): пустой отрезок <paramref name="EmptyMovie"/>,
    /// затем EditMovie единиц фильма с <paramref name="MediaStart"/> — остальное скрыто.
    /// <paramref name="Edits"/> задаёт несколько таких отрезков подряд (склейка фрагментов).
    /// </summary>
    internal sealed record Edit(long EmptyMovie, long MediaStart, ulong Duration);

    internal sealed record Track(int Id, bool Audio, int Timescale, int Width, int Height, string Name,
                                 byte[] Stsd, long MediaStart, TrackIndex Index,
                                 long EmptyMovie = 0, long EditMovie = -1, IReadOnlyList<Edit>? Edits = null,
                                 byte[]? Display = null);

    /// <summary>Обычный moov по готовым индексам дорожек.</summary>
    internal static byte[] BuildMoov(IReadOnlyList<Track> tracks, bool co64) =>
        WriteMoov(tracks, co64).ToArray();

    internal static BoxWriter WriteMoov(IReadOnlyList<Track> tracks, bool co64)
    {
        var w = new BoxWriter();
        w.Begin("moov");
        long movie = 0;
        foreach (var t in tracks)
            movie = Math.Max(movie, MovieDuration(t));
        Mp4Boxes.Mvhd(w, (ulong)movie, tracks.Count == 0 ? 1 : tracks.Max(t => t.Id) + 1);
        foreach (var t in tracks) WriteTrak(w, t, co64);
        w.End();
        return w;
    }

    private static long MovieDuration(Track t)
    {
        if (t.Edits is { Count: > 0 }) return t.Edits.Sum(e => e.EmptyMovie + (long)e.Duration);
        var (delay, _, duration) = SingleEdit(t);
        return delay + (long)duration;
    }

    /// <summary>Дорожка начинается позже фильма (звук поднялся позже видео): пустой отрезок, мс.</summary>
    private static long DelayMovie(Track t) =>
        t.Audio && t.Index.FirstDts > 0 ? t.Index.FirstDts * Mp4Boxes.MovieTimescale / t.Timescale : 0;

    private static (long Delay, long Start, ulong Duration) SingleEdit(Track t)
    {
        bool explicitEdit = t.EditMovie >= 0;
        long mediaEnd = t.Audio ? t.Index.MediaDuration : t.Index.PresentationEnd;
        long mediaStart = Math.Clamp(t.MediaStart, 0, Math.Max(0, mediaEnd - 1));
        return explicitEdit
            ? (t.EmptyMovie, mediaStart, (ulong)t.EditMovie)
            : (DelayMovie(t), mediaStart, Mp4Boxes.ToMovie(mediaEnd - mediaStart, t.Timescale));
    }

    private static void WriteTrak(BoxWriter w, Track t, bool co64)
    {
        var index = t.Index;
        var (delay, mediaStart, mediaMovie) = SingleEdit(t);
        bool manyEdits = t.Edits is { Count: > 0 };
        long totalMovie = manyEdits ? t.Edits!.Sum(e => e.EmptyMovie + (long)e.Duration) : (long)(mediaMovie + (ulong)delay);

        w.Begin("trak");
        Mp4Boxes.Tkhd(w, t.Id, (ulong)Math.Max(0, totalMovie), t.Audio, t.Width, t.Height, t.Display);
        if (manyEdits) Mp4Boxes.Edts(w, t.Edits!, always: true);
        else Mp4Boxes.Edts(w, delay, mediaMovie, mediaStart,
                           always: t.EditMovie >= 0 || (!t.Audio && index.PresentationEnd != index.MediaDuration));
        w.Begin("mdia");
        Mp4Boxes.Mdhd(w, t.Timescale, (ulong)index.MediaDuration);
        Mp4Boxes.Hdlr(w, t.Audio, t.Name);
        w.Begin("minf");
        Mp4Boxes.MediaHeaderAndDinf(w, t.Audio);
        w.Begin("stbl");
        w.Bytes(t.Stsd);

        Mp4SampleTables.Timing(w, "stts", 0, index.Durations, w.U32);
        if (!t.Audio && index.Cts.Count > 0 && (!index.Cts.IsConstant || index.Cts[0] != 0))
            Mp4SampleTables.Timing(w, "ctts", 1, index.Cts, w.I32);

        if (!t.Audio && index.Sync.Count < index.Sizes.Count)
        {
            w.BeginFull("stss", 0, 0);
            w.U32((uint)index.Sync.Count);
            foreach (int s in index.Sync) w.U32((uint)s);
            w.End();
        }

        Mp4SampleTables.Chunks(w, index.Chunks);
        Mp4SampleTables.Sizes(w, index.Sizes);

        w.BeginFull(co64 ? "co64" : "stco", 0, 0);
        w.U32((uint)index.Chunks.Count);
        foreach (var (offset, _) in index.Chunks)
            if (co64) w.U64((ulong)offset); else w.U32((uint)offset);
        w.End();

        w.End(); w.End(); w.End(); w.End(); // stbl, minf, mdia, trak
    }

    /// <summary>
    /// Дописать обычный moov и спрятать фрагментную разметку. Поток должен стоять
    /// где угодно; после вызова позиция — в конце файла.
    /// </summary>
    /// <param name="placeholderOffset">
    /// Заглушка «free» на 16 байт перед старым moov (записи с 2.0.14), -1 — её нет.
    /// С ней файл закрывается как гибридный MP4 у OBS: заглушка становится
    /// заголовком ОДНОГО mdat, который накрывает всё от неё до нового moov, со
    /// старым оглавлением, moof и mfra внутри. Снаружи остаются только ftyp, mdat
    /// и moov: так выглядит самый обычный MP4, и строгие программы не спотыкаются
    /// о десятки блоков mdat и free подряд. Без заглушки (старые записи) moof и
    /// старый moov переименовываются в «free», как раньше.
    /// </param>
    internal static void Finalize(Stream file, IReadOnlyList<Track> tracks, long headerMoovOffset,
                                  IEnumerable<long> moofOffsets, long mfraOffset, long placeholderOffset = -1)
    {
        long end = file.Length;
        if (placeholderOffset < 0)
        {
            FinalizeCore(file, tracks, headerMoovOffset, moofOffsets, mfraOffset, placeholderOffset, end);
            return;
        }

        // Сохраняем исходную разметку до первой записи: короткая запись при замене
        // free на mdat может сделать недоступными сразу оба оглавления.
        Span<byte> stub = stackalloc byte[16];
        Span<byte> ftyp = stackalloc byte[32];
        file.Position = placeholderOffset;
        file.ReadExactly(stub);
        file.Position = 0;
        file.ReadExactly(ftyp);
        try { FinalizeCore(file, tracks, headerMoovOffset, moofOffsets, mfraOffset, placeholderOffset, end); }
        catch
        {
            try
            {
                // Если даже откат не записывается, вызывающий проверит файл и не
                // опубликует его как готовый. Первичную ошибку не подменяем.
                file.Position = 0;
                file.Write(ftyp);
                file.Position = placeholderOffset;
                file.Write(stub);
                file.SetLength(end);
                file.Position = end;
                file.Flush();
            }
            catch (Exception ex) { Aura.Core.Logging.Log.Warn("Recorder", $"Не восстановлена разметка MP4: {ex.Message}"); }
            throw;
        }
    }

    private static void FinalizeCore(Stream file, IReadOnlyList<Track> tracks, long headerMoovOffset,
                                     IEnumerable<long> moofOffsets, long mfraOffset, long placeholderOffset, long end)
    {
        bool co64 = end > uint.MaxValue - (1L << 26);
        var moov = WriteMoov(tracks, co64);
        file.Position = end;
        file.Write(moov.Span);
        file.Flush();

        // Только после того как новое оглавление целиком на диске. Упади здесь —
        // у файла будут оба оглавления, и фрагментированное по-прежнему читается.
        if (placeholderOffset >= 0)
        {
            long span = end - placeholderOffset;
            var header = new byte[16];
            if (span <= uint.MaxValue)
            {
                // Обычный 32-битный размер: его понимают все. Оставшиеся 8 байт
                // заглушки просто становятся данными внутри mdat.
                BinaryPrimitives.WriteUInt32BigEndian(header, (uint)span);
                "mdat"u8.CopyTo(header.AsSpan(4));
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(header, 1);
                "mdat"u8.CopyTo(header.AsSpan(4));
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), (ulong)span);
            }
            file.Position = placeholderOffset;
            file.Write(header);
        }
        else
        {
            Rename(file, headerMoovOffset);
            foreach (long moof in moofOffsets) Rename(file, moof);
            if (mfraOffset >= 0) Rename(file, mfraOffset);
        }
        // Совместимые марки «iso5/iso6» в ftyp обещают фрагменты; файл теперь обычный
        if (file.Length >= 32)
        {
            var ftyp = new byte[32];
            file.Position = 0;
            file.ReadExactly(ftyp);
            for (int pos = 16; pos + 4 <= Math.Min(32, (int)BinaryPrimitives.ReadUInt32BigEndian(ftyp)); pos += 4)
            {
                string brand = TextEncoding.ASCII.GetString(ftyp, pos, 4);
                if (brand is "iso5" or "iso6")
                {
                    file.Position = pos;
                    file.Write(brand == "iso5" ? "mp42"u8 : "mp41"u8);
                }
            }
        }
        file.Position = file.Length;
        file.Flush();
    }

    private static void Rename(Stream file, long boxOffset)
    {
        file.Position = boxOffset + 4;
        file.Write("free"u8);
    }

    // ---------------- Готовые файлы ----------------

    /// <summary>Фрагментированный ли это MP4 (в moov есть mvex).</summary>
    public static bool IsFragmented(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            foreach (var box in TopLevel(file))
            {
                if (box.Type != "moov") continue;
                return FindChild(file, box.Offset + box.Header, box.Offset + box.Size, "mvex") >= 0;
            }
        }
        catch (Exception ex)
        {
            Logging.Log.Info("Editor", $"Не определён формат {Path.GetFileName(path)}: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// Нужна ли записи переделка в обычный MP4: любая старая фрагментированная
    /// запись. С 2.0.14 закрытая запись всегда обычная (гибридный MP4), а старые
    /// с двумя дорожками раньше оставались фрагментированными, и часть программ
    /// их не понимает. Смотрит только заголовок в начале файла, поэтому быстрая.
    /// </summary>
    public static bool NeedsVegasFix(string path) => IsFragmented(path);

    /// <summary>Каждый сэмпл должен целиком помещаться в данных одного mdat.</summary>
    internal sealed class MediaRanges
    {
        private readonly long[] _starts;
        private readonly long[] _ends;
        private int _current = -1;

        internal MediaRanges(Stream file)
        {
            var media = TopLevel(file).Where(b => b.Type == "mdat" && b.Size <= file.Length - b.Offset).ToArray();
            _starts = media.Select(b => b.Offset + b.Header).ToArray();
            _ends = media.Select(b => b.Offset + b.Size).ToArray();
        }

        internal void Check(int trackId, int index, long offset, int size)
        {
            if (_current < 0 || offset < _starts[_current] || offset >= _ends[_current])
            {
                _current = Array.BinarySearch(_starts, offset);
                if (_current < 0) _current = ~_current - 1;
            }
            if (_current < 0 || size <= 0 || offset > _ends[_current] - size)
                throw new InvalidDataException($"Сэмпл {index + 1} дорожки {trackId} выходит за границы mdat.");
        }
    }

    /// <summary>Заменить файл только после успешной проверки отдельной копии.</summary>
    public static bool ConvertFile(string path)
    {
        using var source = File.OpenRead(path);
        return ConvertCopy(source, path, replace: true);
    }

    /// <summary>Создать обычный MP4 рядом с исходником. Существующий файл не заменяется.</summary>
    public static bool ConvertCopy(string path, string target)
    {
        using var source = File.OpenRead(path);
        return ConvertCopy(source, target, replace: false);
    }

    private static bool ConvertCopy(FileStream source, string target, bool replace, bool progressive = false)
    {
        var (end, fragments) = progressive ? (source.Length, 0) : CompletePrefix(source);
        if (!progressive && fragments == 0) return false;
        string work = Path.Combine(Path.GetDirectoryName(target) ?? "", $".aura-{Guid.NewGuid():N}.converting");
        bool created = false;
        try
        {
            using (var file = new FileStream(work, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                created = true;
                source.Position = 0;
                var buffer = new byte[128 * 1024];
                for (long left = end; left > 0;)
                {
                    int n = (int)Math.Min(left, buffer.Length);
                    source.ReadExactly(buffer, 0, n);
                    file.Write(buffer, 0, n);
                    left -= n;
                }
                if (!progressive && !ConvertWorkingFile(file)) return false;
                file.Flush(flushToDisk: true);
            }
            if (progressive && !IsCompleteProgressive(work)) return false;
            Mp4Trim.Verify(work);
            if (replace) source.Dispose(); // Windows не заменяет открытый файл.
            File.Move(work, target, overwrite: replace);
            created = false;
            return true;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(work); }
                catch (Exception ex) { Aura.Core.Logging.Log.Warn("Recorder", $"Не удалена временная копия: {ex.Message}"); }
            }
        }
    }

    private static bool ConvertWorkingFile(FileStream file)
    {
        var boxes = TopLevel(file).ToList();
        if (boxes.Count(b => b.Type == "moov") != 1) return false;
        var moovBox = boxes.First(b => b.Type == "moov");
        if (FindChild(file, moovBox.Offset + moovBox.Header, moovBox.Offset + moovBox.Size, "mvex") < 0) return false;

        var moofs = new List<long>();
        if (FragmentTracks(file, boxes, moovBox, moofs) is not { } tracks) return false;
        // Проверяем до объединения mdat, пока видны границы отдельных фрагментов.
        var media = new MediaRanges(file);
        foreach (var track in Mp4Trim.FragmentSamples(tracks))
        {
            int sample = 0;
            foreach (var s in track.Samples) media.Check(track.Header.Id, sample++, s.Offset, s.Size);
        }
        long mfra = boxes.FirstOrDefault(b => b.Type == "mfra") is { Type: not null } m ? m.Offset : -1;
        long placeholder = boxes.FirstOrDefault(b => b.Type == "free" && b.Size == 16 &&
                                                     b.Offset + b.Size == moovBox.Offset) is { Type: not null } f
            ? f.Offset : -1;
        Finalize(file, tracks, moovBox.Offset, moofs, mfra, placeholder);
        VerifyConversion(file, tracks);
        return true;
    }

    private static void VerifyConversion(Stream file, IReadOnlyList<Track> expected)
    {
        var moov = Mp4Keyframes.ReadTopLevel(file, "moov") ?? throw new InvalidDataException("Нет нового оглавления MP4.");
        var actual = Mp4Trim.ProgressiveSamples(moov).ToList();
        if (actual.Count != expected.Count) throw new InvalidDataException("Изменилось число дорожек MP4.");
        for (int i = 0; i < actual.Count; i++)
        {
            var a = actual[i].Header;
            var e = expected[i];
            if (a.Id != e.Id || a.Audio != e.Audio || a.Timescale != e.Timescale || a.MediaStart != e.MediaStart ||
                Math.Abs(a.EmptySeconds * Mp4Boxes.MovieTimescale - DelayMovie(e)) > 1e-6 ||
                !a.Stsd.SequenceEqual(e.Stsd) || !a.Display.AsSpan().SequenceEqual(e.Display) ||
                actual[i].Count != e.Index.Sizes.Count)
                throw new InvalidDataException("Изменилась дорожка MP4.");
            using var samples = actual[i].Samples.GetEnumerator();
            var original = Mp4Trim.FragmentSamples([e]).Single();
            foreach (var source in original.Samples)
            {
                if (!samples.MoveNext()) throw new InvalidDataException("Неполный индекс MP4.");
                var copy = samples.Current;
                // Отложенный старт звука в целевом MP4 перенесён из DTS в список правок.
                if (copy.Key != source.Key || copy.Offset != source.Offset || copy.Size != source.Size ||
                    copy.Duration != source.Duration || copy.Cts != source.Cts)
                    throw new InvalidDataException("Новый индекс MP4 изменил положение или время сэмпла.");
            }
            if (samples.MoveNext()) throw new InvalidDataException("Лишние сэмплы в индексе MP4.");
        }
    }

    /// <summary>
    /// Дорожки готового фрагментированного файла с полными таблицами сэмплов —
    /// для вырезки фрагмента (<see cref="Mp4Trim"/>). null — файл не фрагментированный
    /// или разобрать его не удалось.
    /// </summary>
    internal static List<Track>? ReadFragmented(Stream file, CancellationToken ct = default, bool audioOnly = false)
    {
        ct.ThrowIfCancellationRequested();
        var boxes = new List<Box>();
        foreach (var box in TopLevel(file))
        {
            ct.ThrowIfCancellationRequested();
            if (box.Size <= file.Length - box.Offset) boxes.Add(box);
        }
        var moovBox = boxes.FirstOrDefault(b => b.Type == "moov");
        if (moovBox.Type is null ||
            FindChild(file, moovBox.Offset + moovBox.Header, moovBox.Offset + moovBox.Size, "mvex") < 0) return null;
        return FragmentTracks(file, boxes, moovBox, null, ct, audioOnly);
    }

    /// <summary>
    /// Где кончается целая часть фрагментированного файла: заголовок и все
    /// фрагменты moof+mdat, дописанные полностью. Блок, чей объявленный размер
    /// выходит за конец файла, и всё после него — оборванный хвост.
    /// </summary>
    internal static (long End, int Fragments) CompletePrefix(Stream file)
    {
        long end = 0;
        int fragments = 0;
        bool moofOpen = false;
        foreach (var box in TopLevel(file))
        {
            if (box.Offset + box.Size > file.Length) break;
            switch (box.Type)
            {
                case "moof":
                    moofOpen = true;
                    break;
                case "mdat":
                    if (moofOpen) fragments++;
                    moofOpen = false;
                    end = box.Offset + box.Size;
                    break;
                default:
                    if (!moofOpen) end = box.Offset + box.Size;
                    break;
            }
        }
        return (end, fragments);
    }

    /// <summary>
    /// Спасти запись, которая осталась «.part» после падения или отключения
    /// питания: обрезать по последнему целому фрагменту, при одной звуковой
    /// дорожке сделать обычным MP4 (для Vegas) и переименовать в «… (восстановлено).mp4».
    /// Готовый обычный MP4 под именем «.part» (сбой между финализацией и
    /// переименованием) тоже публикуется, а не удаляется.
    /// null — ни целого фрагмента, ни готового файла.
    /// </summary>
    /// <summary>
    /// Файл начат записью Aura: сразу за ftyp стоит заглушка «free» на 16 байт
    /// (FragmentedMp4Writer). По ней недописанную запись отличают от чужого
    /// «.mp4.part» (недокачанный файл браузера) в папке, которую выбрал человек.
    /// </summary>
    public static bool HasRecordingStub(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> head = stackalloc byte[8];
            file.ReadExactly(head);
            uint ftypSize = BinaryPrimitives.ReadUInt32BigEndian(head);
            if (!head[4..].SequenceEqual("ftyp"u8) || ftypSize < 8) return false;
            file.Position = ftypSize;
            file.ReadExactly(head);
            return BinaryPrimitives.ReadUInt32BigEndian(head) == 16 && head[4..].SequenceEqual("free"u8);
        }
        catch (EndOfStreamException) { return false; } // Оборван заголовок.
        catch (Exception ex)
        {
            Logging.Log.Info("Editor", $"Не прочитан заголовок {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Признаки писателя Aura нужны только для подсказки, не для удаления исходника.</summary>
    internal static bool LooksLikeRecording(Stream file)
    {
        if (file.Length < 48) return false;
        var header = Read(file, 0, 48);
        int ftyp = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
        if (ftyp is not (32 or 40) || !header.AsSpan(4, 20).SequenceEqual("ftypisom\0\0\u0002\0isomiso2"u8)) return false;
        if (ftyp == 40 && !header.AsSpan(24, 8).SequenceEqual("iso5iso6"u8) &&
            !header.AsSpan(24, 8).SequenceEqual("mp42mp41"u8)) return false;
        var codec = header.AsSpan(ftyp - 8, 4);
        if (!codec.SequenceEqual("avc1"u8) && !codec.SequenceEqual("hvc1"u8) && !codec.SequenceEqual("av01"u8)) return false;
        if (!header.AsSpan(ftyp - 4, 4).SequenceEqual("mp41"u8)) return false;
        if (header.AsSpan(ftyp, 8).SequenceEqual("\0\0\0\u0010free"u8)) return true;
        // На стадии публикации free уже заменён. Читаем только заголовок
        // mvhd, без разворачивания потенциально очень большого индекса.
        foreach (var box in TopLevel(file))
        {
            if (box.Size > file.Length - box.Offset) return false;
            if (box.Type != "moov") continue;
            if (box.Size < box.Header + 32) return false;
            var mvhd = Read(file, box.Offset + box.Header, 32);
            return mvhd.AsSpan(4, 4).SequenceEqual("mvhd"u8) && mvhd[8] == 1 &&
                mvhd.AsSpan(9, 19).IndexOfAnyExcept((byte)0) < 0 &&
                BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(28)) == Mp4Boxes.MovieTimescale;
        }
        return false;
    }

    internal static string? RecoverCopy(string partPath, long expectedBytes, DateTime expectedUpdatedUtc)
    {
        if (!partPath.EndsWith(".mp4.part", StringComparison.OrdinalIgnoreCase)) return null;
        using var source = File.Open(partPath, FileMode.Open, FileAccess.Read, FileShare.None);
        if (source.Length != expectedBytes || File.GetLastWriteTimeUtc(partPath) != expectedUpdatedUtc)
            throw new IOException("Файл изменился. Проверьте незавершённые записи ещё раз.");
        var moov = TopLevel(source).FirstOrDefault(box => box.Type == "moov");
        if (moov.Size == 0 || moov.Size > source.Length - moov.Offset) return null;
        bool progressive = FindChild(source, moov.Offset + moov.Header, moov.Offset + moov.Size, "mvex") < 0;
        string target = RecoveryName(partPath);
        return ConvertCopy(source, target, replace: false, progressive: progressive) ? target : null;
    }

    private static string RecoveryName(string partPath)
    {
        string final = partPath[..^".part".Length];
        return Storage.FileNaming.NextAvailablePath(Path.ChangeExtension(final, ".mp4"), suffix: " (восстановлено)");
    }

    public static string? RecoverPart(string partPath)
    {
        if (!partPath.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) return null;
        string target = RecoveryName(partPath);
        if (!IsFragmented(partPath))
        {
            if (!IsCompleteProgressive(partPath)) return null;
            Mp4Trim.Verify(partPath);
            File.Move(partPath, target);
            return target;
        }

        // Ремонт не должен изменять единственную уцелевшую копию. Держим
        // исходник недоступным для записи до проверки и публикации результата.
        using (var original = File.Open(partPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (!ConvertCopy(original, target, replace: false)) return null;
        }
        try { File.Delete(partPath); }
        catch (Exception ex) { Aura.Core.Logging.Log.Warn("Recorder", $"Оригинал сохранён: {ex.Message}"); }
        return target;
    }

    /// <summary>
    /// Обычный MP4 целиком: есть ftyp, moov с ключевыми кадрами видео и mdat,
    /// и ни один верхний блок не выходит за конец файла.
    /// </summary>
    internal static bool IsCompleteProgressive(string path)
    {
        using (var file = File.OpenRead(path))
        {
            bool ftyp = false, moov = false, mdat = false;
            long end = 0;
            foreach (var box in TopLevel(file))
            {
                if (box.Type == "ftyp") ftyp = true;
                else if (box.Type == "moov") moov = true;
                else if (box.Type == "mdat") mdat = true;
                end = box.Offset + box.Size;
            }
            if (!ftyp || !moov || !mdat || end > file.Length) return false;
        }
        return Mp4Keyframes.Read(path).Count > 0;
    }

    /// <summary>
    /// Незавершённый файл точно пустой: ни целого фрагмента, ни готового MP4.
    /// Только такой можно удалить; ошибка чтения не доказывает бесполезность.
    /// </summary>
    public static bool IsUnrecoverablePart(string path)
    {
        if (IsFragmented(path))
        {
            using var file = File.OpenRead(path);
            return CompletePrefix(file).Fragments == 0;
        }
        return !IsCompleteProgressive(path);
    }

    private readonly record struct Box(string Type, long Offset, long Size, int Header);

    private static IEnumerable<Box> TopLevel(Stream file) => Children(file, 0, file.Length);

    private static IEnumerable<Box> Children(Stream file, long start, long end)
    {
        var header = new byte[16];
        long pos = start;
        while (pos + 8 <= end)
        {
            file.Position = pos;
            if (file.Read(header, 0, 8) < 8) yield break;
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = TextEncoding.ASCII.GetString(header, 4, 4);
            int headerSize = 8;
            if (size == 1)
            {
                if (file.Read(header, 8, 8) < 8) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < headerSize) yield break;
            yield return new Box(type, pos, size, headerSize);
            if (size > end - pos) yield break;
            pos += size;
        }
    }

    private static long FindChild(Stream file, long start, long end, string type) =>
        Children(file, start, end).FirstOrDefault(b => b.Type == type) is { Type: not null } box ? box.Offset : -1;

    private static byte[] Read(Stream file, long offset, int length)
    {
        var buffer = new byte[length];
        file.Position = offset;
        file.ReadExactly(buffer);
        return buffer;
    }

}
