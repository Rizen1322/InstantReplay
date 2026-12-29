using System.Buffers;

namespace Aura.Core.Saving.Mp4;

/// <summary>Кадр видео на входе писателя (Annex B, время в 100-нс тиках от начала клипа).</summary>
public interface IMp4VideoSource
{
    int Count { get; }
    ReadOnlySpan<byte> Data(int index);
    long Pts(int index);
    /// <summary>Время декодирования; без B-кадров совпадает с <see cref="Pts"/>.</summary>
    long Dts(int index);
    bool IsKeyframe(int index);
    /// <summary>Длительность последнего кадра (у остальных её задаёт следующий кадр).</summary>
    long LastDuration { get; }
}

/// <summary>Дорожка AAC на входе писателя: кадры подряд, начало — со сдвигом от видео.</summary>
public sealed record Mp4AudioInput(Mp4AudioFormat Format, IReadOnlyList<byte[]> Frames, long StartTicks);

/// <summary>
/// Обычный MP4 с оглавлением (moov) В НАЧАЛЕ файла — для сохранения повтора, когда
/// все кадры известны заранее.
///
/// ЗАЧЕМ СВОЙ. Раньше клип собирал IMFSinkWriter Media Foundation, и от него шла
/// целая серия бед из docs/: утечки сэмплов и буферов, закрепление арены на время
/// записи, обратное давление через недокументированный слот таблицы методов,
/// финализация, время которой растёт с ЧИСЛОМ сэмплов, и перекодирование звука в
/// AAC прямо в момент сохранения — под игрой. Видео при этом шло «как есть», то есть
/// писатель делал ровно то, что умеет любой мультиплексор: раскладывал готовые байты.
/// Здесь он и есть такой мультиплексор: только копирование, никаких кодеков.
///
/// Плюсы по сравнению с прошлым файлом:
/// • moov в начале (faststart): Telegram, Discord и браузеры показывают превью и
///   начинают играть, не дочитав файл;
/// • обычный, не фрагментированный MP4: редакторы (Premiere, DaVinci, Vegas)
///   открывают его без оговорок;
/// • 64-битные смещения (co64), когда файл больше 4 ГБ;
/// • дорожки перемежаются кусками по полсекунды — плеер читает файл подряд.
/// </summary>
public static class Mp4ProgressiveWriter
{
    private const long ChunkTicks = 5_000_000; // 0.5 с

    internal sealed class Track
    {
        public required bool Audio;
        public required int Timescale;
        public int[] Sizes = [];
        public uint[] Durations = [];
        public int[] CtsOffsets = [];
        public bool HasCts;
        public List<int> SyncSamples = [];         // 1-based
        public List<(int First, int Count)> Chunks = [];
        public long[] ChunkOffsets = [];
        public long MediaDuration;
        public long PresentationEnd;
        public long StartTicks;                    // сдвиг начала от видео, 100 нс
        public Mp4VideoFormat? Video;
        public Mp4AudioFormat? AudioFormat;
        public IReadOnlyList<byte[]>? AudioFrames;
    }

    /// <summary>Заранее собранные таблицы контейнера и точный размер файла до начала записи.</summary>
    public sealed class Prepared
    {
        private readonly Mp4VideoFormat _video;
        private readonly IMp4VideoSource _frames;
        private readonly List<Track> _tracks;
        private readonly List<(int Track, int Chunk)> _order;
        private readonly byte[] _ftyp;
        private readonly byte[] _moov;
        private readonly bool _mdat64;
        private readonly long _dataBytes;

        internal Prepared(
            Mp4VideoFormat video,
            IMp4VideoSource frames,
            List<Track> tracks,
            List<(int Track, int Chunk)> order,
            byte[] ftyp,
            byte[] moov,
            bool mdat64,
            long dataBytes)
        {
            _video = video;
            _frames = frames;
            _tracks = tracks;
            _order = order;
            _ftyp = ftyp;
            _moov = moov;
            _mdat64 = mdat64;
            _dataBytes = dataBytes;
            long mdatHeader = mdat64 ? 16 : 8;
            TotalBytes = ftyp.Length + moov.Length + mdatHeader + dataBytes;
        }

        /// <summary>Точный итоговый размер MP4 в байтах — для предварительного выделения места на диске.</summary>
        public long TotalBytes { get; }

        /// <summary>Записать подготовленный MP4 в поток. Возвращает число записанных байт.</summary>
        public long WriteTo(Stream output, Action<double>? progress = null)
        {
            output.Write(_ftyp);
            output.Write(_moov);
            var header = new BoxWriter();
            if (_mdat64)
            {
                header.U32(1);
                header.FourCc("mdat");
                header.U64((ulong)(_dataBytes + 16));
            }
            else
            {
                header.U32((uint)(_dataBytes + 8));
                header.FourCc("mdat");
            }
            output.Write(header.Span);

            byte[] scratch = ArrayPool<byte>.Shared.Rent(1 << 20);
            long written = 0;
            long lastReport = 0;
            try
            {
                foreach (var (t, c) in _order)
                {
                    var track = _tracks[t];
                    var (first, count) = track.Chunks[c];
                    for (int i = first; i < first + count; i++)
                    {
                        if (!track.Audio)
                        {
                            var data = _frames.Data(i);
                            int required = checked(track.Sizes[i] + 64);
                            if (scratch.Length < required)
                            {
                                // Сначала берём новый массив. Если Rent не удался, finally
                                // вернёт старый ровно один раз.
                                var larger = ArrayPool<byte>.Shared.Rent(required);
                                ArrayPool<byte>.Shared.Return(scratch);
                                scratch = larger;
                            }
                            int size = VideoSamples.Write(_video.Codec, data, scratch);
                            if (size != track.Sizes[i])
                                throw new InvalidOperationException("Размер кадра изменился между проходами");
                            output.Write(scratch, 0, size);
                        }
                        else
                        {
                            output.Write(track.AudioFrames![i]);
                        }
                        written += track.Sizes[i];
                    }
                    if (progress is not null && written - lastReport > 4 << 20)
                    {
                        lastReport = written;
                        progress(Math.Clamp(written / (double)Math.Max(1, _dataBytes), 0, 1));
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch); }

            if (written != _dataBytes) throw new InvalidOperationException("Записано не столько, сколько объявлено");
            progress?.Invoke(1);
            return TotalBytes;
        }
    }

    /// <summary>Подготовить таблицы MP4 и узнать точный итоговый размер файла до открытия потока.</summary>
    public static Prepared Prepare(Mp4VideoFormat video, IMp4VideoSource frames,
                                   IReadOnlyList<Mp4AudioInput> audio)
    {
        if (frames.Count == 0) throw new InvalidOperationException("Нет кадров");

        var tracks = BuildTracks(video, frames, audio, out long dataBytes);
        var order = InterleaveChunks(tracks);

        bool mdat64 = dataBytes > uint.MaxValue - 16;
        var ftyp = new BoxWriter();
        Mp4Boxes.Ftyp(ftyp, fragmented: false, video.Codec);

        long mdatHeader = mdat64 ? 16 : 8;
        // 32-битные смещения кусков годятся, пока весь файл меньше 4 ГБ.
        byte[] moov = BuildMoov(tracks, co64: false);
        bool co64 = ftyp.Length + moov.Length + mdatHeader + dataBytes > uint.MaxValue;
        if (co64) moov = BuildMoov(tracks, co64: true);
        long offset = ftyp.Length + moov.Length + mdatHeader;
        foreach (var (t, c) in order)
        {
            var track = tracks[t];
            track.ChunkOffsets[c] = offset;
            var (first, count) = track.Chunks[c];
            for (int i = first; i < first + count; i++) offset += track.Sizes[i];
        }
        moov = BuildMoov(tracks, co64);   // размер тот же — ширина полей не зависит от значений

        return new Prepared(video, frames, tracks, order, ftyp.ToArray(), moov, mdat64, dataBytes);
    }

    private static List<Track> BuildTracks(Mp4VideoFormat video, IMp4VideoSource frames,
        IReadOnlyList<Mp4AudioInput> audio, out long dataBytes)
    {
        var vt = new Track { Audio = false, Timescale = video.Timescale, Video = video };
        int n = frames.Count;
        vt.Sizes = new int[n];
        vt.Durations = new uint[n];
        vt.CtsOffsets = new int[n];
        dataBytes = 0;
        for (int i = 0; i < n; i++)
        {
            vt.Sizes[i] = VideoSamples.Size(video.Codec, frames.Data(i));
            dataBytes += vt.Sizes[i];
            long dur = i + 1 < n ? frames.Dts(i + 1) - frames.Dts(i) : frames.LastDuration;
            vt.Durations[i] = (uint)video.ToUnits(dur);
            vt.MediaDuration += vt.Durations[i];
            int cts = video.CtsUnits(frames.Pts(i) - frames.Dts(i));
            vt.CtsOffsets[i] = cts;
            vt.PresentationEnd = Math.Max(vt.PresentationEnd, vt.MediaDuration + cts);
            if (cts != 0) vt.HasCts = true;
            if (frames.IsKeyframe(i)) vt.SyncSamples.Add(i + 1);
        }

        var tracks = new List<Track> { vt };
        foreach (var input in audio)
        {
            if (input.Frames.Count == 0) continue;
            var at = new Track
            {
                Audio = true,
                Timescale = input.Format.SampleRate,
                AudioFormat = input.Format,
                AudioFrames = input.Frames,
                StartTicks = input.StartTicks,
                Sizes = new int[input.Frames.Count],
                Durations = new uint[input.Frames.Count],
            };
            for (int i = 0; i < input.Frames.Count; i++)
            {
                at.Sizes[i] = input.Frames[i].Length;
                at.Durations[i] = Mp4AudioFormat.FrameSamples;
                dataBytes += at.Sizes[i];
            }
            at.MediaDuration = (long)input.Frames.Count * Mp4AudioFormat.FrameSamples;
            tracks.Add(at);
        }
        return tracks;
    }

    private static List<(int Track, int Chunk)> InterleaveChunks(List<Track> tracks)
    {
        var order = new List<(int Track, int Chunk)>();
        var cursor = new int[tracks.Count];
        var mediaTime = new long[tracks.Count];   // в 100-нс тиках от начала видео
        var mediaUnits = new long[tracks.Count];
        for (int t = 0; t < tracks.Count; t++) mediaTime[t] = tracks[t].StartTicks;
        long window = ChunkTicks;
        while (true)
        {
            long nextStart = long.MaxValue;
            for (int t = 0; t < tracks.Count; t++)
            {
                var track = tracks[t];
                int first = cursor[t];
                int i = first;
                while (i < track.Sizes.Length && mediaTime[t] < window)
                {
                    mediaUnits[t] += track.Durations[i];
                    mediaTime[t] = checked(track.StartTicks + mediaUnits[t] * TimeSpan.TicksPerSecond / track.Timescale);
                    i++;
                }
                if (i > first)
                {
                    track.Chunks.Add((first, i - first));
                    order.Add((t, track.Chunks.Count - 1));
                    cursor[t] = i;
                }
                if (cursor[t] < track.Sizes.Length) nextStart = Math.Min(nextStart, mediaTime[t]);
            }
            if (nextStart == long.MaxValue) break;
            // После длинного отсутствия источника пропускаем пустые интервалы за один шаг.
            window = checked((nextStart / ChunkTicks + 1) * ChunkTicks);
        }
        foreach (var track in tracks) track.ChunkOffsets = new long[track.Chunks.Count];
        return order;
    }

    /// <summary>Записать клип в поток. Возвращает число записанных байт.</summary>
    public static long Write(Stream output, Mp4VideoFormat video, IMp4VideoSource frames,
                             IReadOnlyList<Mp4AudioInput> audio, Action<double>? progress = null) =>
        Prepare(video, frames, audio).WriteTo(output, progress);

    private static byte[] BuildMoov(List<Track> tracks, bool co64)
    {
        var w = new BoxWriter();
        w.Begin("moov");

        ulong movieDuration = 0;
        foreach (var t in tracks)
        {
            var (delay, _, duration) = TrackEdit(t);
            movieDuration = Math.Max(movieDuration, (ulong)delay + duration);
        }
        Mp4Boxes.Mvhd(w, movieDuration, tracks.Count + 1);

        for (int i = 0; i < tracks.Count; i++)
            WriteTrak(w, tracks[i], i + 1, co64);

        w.End();
        return w.ToArray();
    }

    private static (long Delay, long Start, ulong Duration) TrackEdit(Track t)
    {
        long delayMovie = t.StartTicks > 0 ? t.StartTicks / 10_000 : 0;
        // Звук начался позже видео (устройство поднялось с опозданием): пустой
        // отрезок в начале, иначе звук уехал бы вперёд на эту разницу. Видео с
        // B-кадрами: первый кадр показывается на свой сдвиг позже, чем декодируется, —
        // показ начинаем с него, иначе картинка отстала бы от звука.
        // Звук, начавшийся чуть раньше видео (снимок берёт кадр AAC, который
        // начинается до первого кадра меньше чем на половину своей длины), тоже
        // срезаем по началу видео — иначе звук опередил бы картинку на эти миллисекунды.
        long mediaStart = !t.Audio ? t.CtsOffsets[0]
                        : t.StartTicks < 0 ? -t.StartTicks * t.Timescale / 10_000_000 : 0;
        long mediaEnd = t.Audio ? t.MediaDuration : t.PresentationEnd;
        mediaStart = Math.Clamp(mediaStart, 0, Math.Max(0, mediaEnd - 1));
        return (delayMovie, mediaStart, Mp4Boxes.ToMovie(mediaEnd - mediaStart, t.Timescale));
    }

    private static void WriteTrak(BoxWriter w, Track t, int trackId, bool co64)
    {
        var (delayMovie, mediaStart, mediaMovie) = TrackEdit(t);
        w.Begin("trak");
        Mp4Boxes.Tkhd(w, trackId, mediaMovie + (ulong)delayMovie, t.Audio,
                      t.Video?.Width ?? 0, t.Video?.Height ?? 0);
        Mp4Boxes.Edts(w, delayMovie, mediaMovie, mediaStart,
                      always: !t.Audio && t.PresentationEnd != t.MediaDuration);

        w.Begin("mdia");
        Mp4Boxes.Mdhd(w, t.Timescale, (ulong)t.MediaDuration);
        Mp4Boxes.Hdlr(w, t.Audio, t.Audio ? t.AudioFormat!.Name : "Video");
        w.Begin("minf");
        Mp4Boxes.MediaHeaderAndDinf(w, t.Audio);
        w.Begin("stbl");

        w.BeginFull("stsd", 0, 0);
        w.U32(1);
        if (t.Audio) t.AudioFormat!.WriteSampleEntry(w); else t.Video!.WriteSampleEntry(w);
        w.End();

        Mp4SampleTables.Timing(w, "stts", 0, t.Durations, w.U32);
        if (t.HasCts) Mp4SampleTables.Timing(w, "ctts", 1, t.CtsOffsets, w.I32);

        if (!t.Audio && t.SyncSamples.Count < t.Sizes.Length)
        {
            w.BeginFull("stss", 0, 0);
            w.U32((uint)t.SyncSamples.Count);
            foreach (int s in t.SyncSamples) w.U32((uint)s);
            w.End();
        }

        Mp4SampleTables.Chunks(w, t.Chunks);
        Mp4SampleTables.Sizes(w, t.Sizes);

        if (co64)
        {
            w.BeginFull("co64", 0, 0);
            w.U32((uint)t.ChunkOffsets.Length);
            foreach (long o in t.ChunkOffsets) w.U64((ulong)o);
        }
        else
        {
            w.BeginFull("stco", 0, 0);
            w.U32((uint)t.ChunkOffsets.Length);
            foreach (long o in t.ChunkOffsets) w.U32((uint)o);
        }
        w.End();

        w.End(); // stbl
        w.End(); // minf
        w.End(); // mdia
        w.End(); // trak
    }
}
