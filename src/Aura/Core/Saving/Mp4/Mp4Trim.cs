using System.Buffers.Binary;
using TextEncoding = System.Text.Encoding;

namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Вырезка фрагмента из обычного MP4 без перекодирования и без кодеков.
///
/// ЗАЧЕМ. Точный экспорт через Windows Media декодирует видео, а HEVC и AV1 Windows
/// без платного расширения из Store не декодирует вовсе: редактор не мог сохранить
/// ни одного фрагмента клипа Aura (HEVC по умолчанию), если рядом нет ffmpeg.
///
/// КАК — так же, как ffmpeg с -ss перед -i и -c copy (на нём построен LosslessCut).
/// Кадры копируются байт в байт, начиная с ключевого кадра не позже точки старта:
/// раньше декодер начать не может. Лишнее начало и хвост прячет список правок
/// (elst): одна правка «с такого-то места медиа, столько-то» — тот базовый случай,
/// который обязаны понимать и браузеры (MSE), и VLC, и Media Foundation, и QuickTime.
///
/// Звук берётся с того же ключевого кадра, что и видео, а не ровно с точки старта.
/// Плеер, который elst честно выполняет, покажет фрагмент кадр в кадр; плеер, который
/// его игнорирует, покажет на секунду-другую больше, но звук не разъедется с картинкой.
///
/// moov пишется перед данными (как -movflags +faststart), дорожки чередуются
/// кусками по полсекунды: фрагмент сразу начинает играть в браузере и Discord.
/// </summary>
public static partial class Mp4Trim
{
    private const double InterleaveSeconds = 0.5;

    /// <summary>
    /// Звуковая дорожка AAC для сведения: кадры подряд и время первого из них на
    /// шкале исходного файла, секунды. При разрывах внутри дорожки
    /// <see cref="SampleOffsets"/> задаёт позицию каждого кадра в сэмплах от первого.
    /// </summary>
    public sealed record AacClip(int SampleRate, int Channels, byte[] Config, int Bitrate,
                                 IReadOnlyList<byte[]> Frames, double StartSeconds,
                                 long[]? SampleOffsets = null)
    {
        // Для микшера обрезки номер в файле важнее индекса в списке. Дорожка
        // с отложенным стартом может целиком отсутствовать в выбранном интервале.
        internal int SourceTrackIndex { get; init; }
    }

    internal sealed record TrackTiming(bool Audio, double EmptySeconds, double MediaStartSeconds,
        double MediaDurationSeconds, bool HasGaps, bool HiddenVideoLeadIn);

    internal static IReadOnlyList<TrackTiming> ReadTrackTimings(string input) => InspectTimings(input, default);

    internal static IReadOnlyList<TrackTiming> InspectTimings(string input, CancellationToken ct)
    {
        try
        {
            using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (Mp4Keyframes.ReadBox(source, "moov", ct) is not byte[] moov) return [];
            Mp4Keyframes.RequireSimpleEdits(moov);
            if (Mp4Keyframes.Find(moov, 8, moov.Length, "mvex") is null) return ProgressiveTimings(moov, ct);
            var timings = new List<FragmentTiming>();
            Mp4Defragment.VisitFragments(source, moov, header =>
            {
                var timing = new FragmentTiming(header);
                timings.Add(timing);
                return timing.Add;
            }, ct);
            return timings.Where(t => t.Start.HasValue).Select(t => t.Finish()).ToArray();
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            Logging.Log.Info("Editor", "Не удалось прочитать время дорожек MP4: " + ex.Message);
            return [];
        }
    }

    private sealed class FragmentTiming(SourceTrack t)
    {
        private readonly long _gap = Math.Max(1L, (long)Math.Round(t.Timescale * .032));
        private long _end, _lastDts;
        private bool _hidden, _hasGap;
        public long? Start { get; private set; }

        public void Add(Sample sample)
        {
            long pts = checked(sample.Dts + sample.Cts);
            if (!Start.HasValue)
            {
                Start = sample.Dts;
                _hidden = !t.Audio && t.Time(pts) < -1e-6;
            }
            else if (t.Audio && sample.Dts - _lastDts > _gap) _hasGap = true;
            _end = Math.Max(_end, checked(pts + sample.Duration));
            _lastDts = sample.Dts;
        }

        public TrackTiming Finish()
        {
            long delay = t.Audio && t.EmptySeconds == 0 ? Start.GetValueOrDefault() : 0;
            long origin = delay > 0 ? delay : t.MediaStart;
            double scale = t.Timescale;
            return new(t.Audio, delay > 0 ? delay / scale : t.EmptySeconds, t.MediaStart / scale,
                Math.Max(0, _end - origin) / scale, _hasGap, _hidden);
        }
    }

    // Для монтажа достаточно пройти сжатые ряды stts/ctts. Не разворачиваем
    // отдельные таблицы каждого кадра, размера и адреса всех дорожек длинной записи.
    private static IReadOnlyList<TrackTiming> ProgressiveTimings(byte[] moov, CancellationToken ct)
    {
        long movieScale = Mp4Keyframes.Find(moov, 8, moov.Length, "mvhd") is { } mvhd
            ? U32(moov, mvhd.Body + (moov[mvhd.Body] == 1 ? 20 : 12)) : Mp4Boxes.MovieTimescale;
        if (movieScale <= 0) throw new InvalidDataException("Неверная шкала времени MP4.");
        var result = new List<TrackTiming>();
        foreach (var trak in Mp4Keyframes.Children(moov, 8, moov.Length).Where(b => b.Type == "trak"))
        {
            ct.ThrowIfCancellationRequested();
            if (Mp4Keyframes.FindPath(moov, trak, "mdia", "mdhd") is not { } mdhd ||
                Mp4Keyframes.FindPath(moov, trak, "mdia", "hdlr") is not { } hdlr ||
                Mp4Keyframes.FindPath(moov, trak, "mdia", "minf", "stbl") is not { } stbl) continue;
            string kind = TextEncoding.ASCII.GetString(moov, hdlr.Body + 8, 4);
            if (kind is not ("soun" or "vide")) continue;
            bool audio = kind == "soun";
            long scale = U32(moov, mdhd.Body + (moov[mdhd.Body] == 1 ? 20 : 12));
            if (scale <= 0) continue;
            var (gap, origin) = Mp4Keyframes.EditList(moov, trak);
            double empty = (double)gap / movieScale;
            var stts = Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "stts");
            var ctts = audio ? null : Mp4Keyframes.Find(moov, stbl.Body, stbl.End, "ctts");
            using var offsets = Mp4Keyframes.EnumerateRuns(moov, ctts, signed: true).GetEnumerator();
            long dts = 0, end = 0, left = 0, cts = 0, previousStep = 0;
            bool gaps = false, hidden = false;
            long threshold = Math.Max(1, (long)Math.Round(scale * .032));
            foreach (var (count, delta) in Mp4Keyframes.EnumerateRuns(moov, stts, signed: false))
            {
                if (audio && (previousStep > threshold || count > 1 && delta > threshold)) gaps = true;
                previousStep = delta;
                for (long remaining = count; remaining > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    if (left == 0)
                        (left, cts) = offsets.MoveNext() ? ((long)offsets.Current.Count, offsets.Current.Value) : (long.MaxValue, 0L);
                    if (!audio && dts == 0) hidden = empty + (double)(cts - origin) / scale < -1e-6;
                    long step = Math.Min(remaining, left);
                    dts = checked(dts + delta * step);
                    end = Math.Max(end, checked(dts + cts));
                    remaining -= step;
                    left -= step;
                }
            }
            if (end > 0) result.Add(new(audio, empty, (double)origin / scale, (double)Math.Max(0, end - origin) / scale, gaps, hidden));
        }
        return result;
    }

    public static IReadOnlyList<AacClip> ReadAudio(string input, CancellationToken ct = default)
    {
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var tracks = ReadSourceTracks(source, ct, out _);
        var result = new List<AacClip>();
        foreach (var track in tracks.Where(t => t.Audio && t.Sizes.Length > 0))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(Clip(source, track, 0, track.Sizes.Length - 1, ct));
        }
        return result;
    }

    /// <summary>Свести несколько дорожек в одну (декодирование, сумма, кодирование).</summary>
    public delegate AacClip AudioMixer(IReadOnlyList<AacClip> tracks);

    public static void Remux(string input, string output, IReadOnlyList<int> audioTracks,
        AudioMixer mix, Action<double>? progress, CancellationToken ct)
    {
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var tracks = ReadSourceTracks(source, ct, out bool fragmented);
        var video = tracks.FirstOrDefault(t => !t.Audio && t.Sizes.Length > 0) ?? throw new NotSupportedException("В файле нет видео.");
        var audios = tracks.Where(t => t.Audio).ToArray();
        foreach (int index in audioTracks) RequireAudioTrack(audios, index);
        var selected = new List<(SourceTrack, int, int)> { (video, 0, video.Sizes.Length - 1) };
        if (audioTracks.Count == 1) selected.Add((audios[audioTracks[0]], 0, audios[audioTracks[0]].Sizes.Length - 1));
        else if (audioTracks.Count > 1)
        {
            var audio = InMemory(mix(audioTracks.Select(t => Clip(source, audios[t], 0, audios[t].Sizes.Length - 1, ct)).ToArray()));
            selected.Add((audio, 0, audio.Sizes.Length - 1));
        }
        double end = Enumerable.Range(0, video.Sizes.Length).Max(i => video.Pts(i) + (double)video.Duration(i) / video.Timescale);
        WriteSelection(source, output, selected, 0, end, 0, fragmented ? null : Mp4Keyframes.ReadBox(source, "ftyp", ct), progress, ct);
    }

    // Без ожиданий проверяется структура, в том числе границы фактического mdat.
    internal static void Verify(string path, double? seconds = null, int? audioCount = null) =>
        Mp4Recording.Inspect(path).Require(seconds, audioCount);

    internal sealed class SourceTrack
    {
        public int Id;
        public bool Audio;
        public int Timescale;
        public int Width, Height;
        public string Name = "";
        public byte[] Stsd = [];
        public byte[]? Display;
        public double? EditEndSeconds;
        public double EmptySeconds;    // пустой отрезок перед дорожкой в исходном файле
        public long MediaStart;        // откуда дорожка начинает показ, в её единицах
        public long[] Offsets = [];
        public int[] Sizes = [];
        public long[] Dts = [];
        public int[] Cts = [];
        public bool[] Key = [];
        public uint LastDuration;
        public byte[][]? Memory;       // сэмплы не из файла, а готовые (сведённый звук)

        /// <summary>Время на шкале исходного фильма, секунды.</summary>
        public double Time(long mediaTicks) => EmptySeconds + (double)(mediaTicks - MediaStart) / Timescale;
        public double Pts(int i) => Time(Dts[i] + Cts[i]);
        public double DtsTime(int i) => Time(Dts[i]);
        public uint Duration(int i) => i + 1 < Dts.Length ? (uint)Math.Max(1, Dts[i + 1] - Dts[i]) : Math.Max(1, LastDuration);
    }

    /// <summary>
    /// Вырезать [<paramref name="start"/>, <paramref name="end"/>) секунд в <paramref name="output"/>.
    /// <paramref name="audioTrack"/> — номер звуковой дорожки по порядку в файле, -1 — все,
    /// -2 — без звука. Для всех дорожек <paramref name="mix"/> сводит их в одну, без него они остаются отдельными.
    /// Отсутствующая явно выбранная дорожка вызывает InvalidDataException.
    /// Файлы без видео не поддерживаются (NotSupportedException).
    /// </summary>
    public static void Cut(string input, string output, double start, double end, int audioTrack,
                           Action<double>? progress = null, CancellationToken ct = default,
                           AudioMixer? mix = null) =>
        CutCore(input, output, start, end, audioTrack, progress, ct, mix, out _);

    internal static void CutForExport(string input, string output, double start, double end, int audioTrack,
        Action<double>? progress, CancellationToken ct, AudioMixer? mix, bool allowHidden) =>
        CutCore(input, output, start, end, audioTrack, progress, ct, mix, out _, allowHidden);

    /// <summary>Рабочий файл для декодера. Начало GOP оставляем видимым и возвращаем его PTS.</summary>
    internal static double CutWithAnchor(string input, string output, double start, double end, int audioTrack,
                                         CancellationToken ct = default)
    {
        CutCore(input, output, start, end, audioTrack, progress: null, ct, mix: null, out double anchor,
            exposeLeadIn: true);
        return anchor;
    }

    private static SourceTrack RequireAudioTrack(IReadOnlyList<SourceTrack> tracks, int index)
    {
        if (index < 0 || index >= tracks.Count || tracks[index].Sizes.Length == 0)
            throw new InvalidDataException("Выбранная звуковая дорожка отсутствует.");
        return tracks[index];
    }

    private static void CutCore(string input, string output, double start, double end, int audioTrack,
                                Action<double>? progress, CancellationToken ct, AudioMixer? mix, out double anchor,
                                bool allowHidden = true, bool exposeLeadIn = false)
    {
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                                          1, FileOptions.RandomAccess);
        var tracks = ReadSourceTracks(source, ct, out bool fragmented);
        // Марки «iso5/iso6» обещают фрагменты, а на выходе здесь обычный MP4.
        byte[]? ftyp = fragmented ? null : Mp4Keyframes.ReadBox(source, "ftyp", ct);

        var video = tracks.FirstOrDefault(t => !t.Audio && t.Sizes.Length > 0)
                    ?? throw new NotSupportedException("в файле нет видеодорожки");
        // Пустая дорожка по-прежнему занимает свой номер в контейнере.
        var sourceAudio = tracks.Where(t => t.Audio).ToList();
        IEnumerable<SourceTrack> audios = audioTrack switch
        {
            >= 0 => [RequireAudioTrack(sourceAudio, audioTrack)],
            -1 => sourceAudio.Where(t => t.Sizes.Length > 0),
            -2 => [],
            _ => throw new ArgumentOutOfRangeException(nameof(audioTrack))
        };

        // Ключевой кадр, с которого начнётся копия: последний не позже старта.
        int key = -1;
        for (int i = 0; i < video.Sizes.Length; i++)
            if (video.Key[i] && video.Pts(i) <= start + 1e-6 && (key < 0 || video.Pts(i) >= video.Pts(key))) key = i;
        if (key < 0)
        {
            key = Array.IndexOf(video.Key, true);
            if (key < 0) throw new NotSupportedException("в видео нет ключевых кадров");
            if (video.Pts(key) >= end)
                throw new NotSupportedException("В выделенном интервале только звук. Нужен рендер с чёрным кадром.");
        }
        if (end - start < 0.05) throw new ArgumentOutOfRangeException(nameof(end), "фрагмент пуст");
        anchor = video.Pts(key);

        var picked = new List<(SourceTrack Track, int First, int Last)>();
        picked.Add((video, key, LastBefore(video, key, end)));
        foreach (var a in audios)
        {
            int first = 0;
            double audioStart = Math.Min(start, anchor);
            for (int j = 0; j < a.Sizes.Length && a.DtsTime(j) <= audioStart + 1e-6; j++) first = j;
            if (a.DtsTime(first) >= end) continue;
            picked.Add((a, first, LastBefore(a, first, end)));
        }

        // Даже у целого по длительности файла предыдущий монтаж мог скрыть
        // часть GOP через elst. В «Авто» не переносим такие кадры в новую копию.
        if (!allowHidden)
        {
            foreach (var (track, first, last) in picked)
            {
                double visibleEnd = Math.Min(end, track.EditEndSeconds ?? end);
                for (int i = first; i <= last; i++)
                {
                    double time = track.Pts(i);
                    if (time < start - 1e-6 || time >= visibleEnd)
                        throw new NotSupportedException("Для исключения скрытых данных требуется точный экспорт.");
                }
            }
        }

        if (mix is not null && picked.Count > 1)
        {
            var clips = picked.Skip(1).Select(p => Clip(source, p.Track, p.First, p.Last, ct)
                with { SourceTrackIndex = sourceAudio.IndexOf(p.Track) }).ToList();
            ct.ThrowIfCancellationRequested();
            var mixed = mix(clips);
            picked.RemoveRange(1, picked.Count - 1);
            var memory = InMemory(mixed);
            picked.Add((memory, 0, memory.Sizes.Length - 1));
        }

        WriteSelection(source, output, picked, exposeLeadIn ? anchor : start, end, anchor, ftyp, progress, ct);
    }

    /// <summary>Конец каждой части задан от начала фильма, включая немые участки.</summary>
    public delegate AacClip AudioJoiner(IEnumerable<(AacClip? Clip, double EndSeconds)> parts);


    /// <summary>Свести звук в отдельный M4A для предпросмотра тем же микшером, что и при экспорте.</summary>
    public static void MixAudio(string input, string output, AudioMixer mix, CancellationToken ct = default)
    {
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var tracks = ReadSourceTracks(source, ct, out _);
        var clips = tracks.Where(t => t.Audio && t.Sizes.Length > 0)
            .Select(t => Clip(source, t, 0, t.Sizes.Length - 1, ct)).ToList();
        ct.ThrowIfCancellationRequested();
        var mixed = InMemory(mix(clips));
        double end = mixed.DtsTime(mixed.Sizes.Length - 1) + (double)mixed.LastDuration / mixed.Timescale;
        WriteSelection(source, output, [(mixed, 0, mixed.Sizes.Length - 1)], 0, end, 0, null, null, ct);
    }

    /// <summary>Кадры звуковой дорожки [first, last] из файла — для сведения.</summary>
    private static AacClip Clip(Stream source, SourceTrack t, int first, int last, CancellationToken ct)
    {
        var (rate, channels, config, bitrate) = ParseMp4a(t.Stsd);
        var frames = new byte[last - first + 1][];
        long expectedStep = Math.Max(1, (long)Math.Round(Mp4AudioFormat.FrameSamples * (double)t.Timescale / rate));
        bool hasGaps = false;
        for (int i = first; i <= last; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = new byte[t.Sizes[i]];
            source.Position = t.Offsets[i];
            source.ReadExactly(frame);
            frames[i - first] = frame;
            if (!hasGaps && i < last && Math.Abs((t.Dts[i + 1] - t.Dts[i]) - expectedStep) > expectedStep / 2)
                hasGaps = true;
        }
        long[]? sampleOffsets = null;
        if (hasGaps)
        {
            sampleOffsets = new long[frames.Length];
            for (int i = first; i <= last; i++)
                sampleOffsets[i - first] = (long)Math.Round((t.Dts[i] - t.Dts[first]) * (double)rate / t.Timescale);
        }
        return new AacClip(rate, channels, config, bitrate, frames, t.DtsTime(first), sampleOffsets);
    }

    /// <summary>Сведённая дорожка как дорожка-источник: кадры в памяти, шкала — частота.</summary>
    private static SourceTrack InMemory(AacClip clip)
    {
        int n = clip.Frames.Count;
        if (n == 0) throw new InvalidOperationException("сведение не дало ни одного кадра");
        var format = new Mp4AudioFormat(clip.SampleRate, clip.Channels, clip.Config, clip.Bitrate, "Mixed audio");
        var w = new BoxWriter();
        w.BeginFull("stsd", 0, 0);
        w.U32(1);
        format.WriteSampleEntry(w);
        w.End();
        var t = new SourceTrack
        {
            Audio = true, Timescale = clip.SampleRate, Name = format.Name, Stsd = w.ToArray(),
            EmptySeconds = clip.StartSeconds, Memory = clip.Frames.ToArray(),
            Sizes = clip.Frames.Select(f => f.Length).ToArray(),
            Dts = Enumerable.Range(0, n).Select(i => (long)i * Mp4AudioFormat.FrameSamples).ToArray(),
            Cts = new int[n], Key = Enumerable.Repeat(true, n).ToArray(), Offsets = new long[n],
            LastDuration = Mp4AudioFormat.FrameSamples,
        };
        return t;
    }

    /// <summary>Частота, каналы, AudioSpecificConfig и битрейт из stsd с одной записью mp4a.</summary>
    internal static (int Rate, int Channels, byte[] Config, int Bitrate) ParseMp4a(byte[] stsd)
    {
        const int entry = 16;   // заголовок stsd (8) + версия и флаги (4) + число записей (4)
        if (stsd.Length < entry + 36 || TextEncoding.ASCII.GetString(stsd, entry + 4, 4) != "mp4a")
            throw new NotSupportedException("звук не AAC");
        int channels = BinaryPrimitives.ReadUInt16BigEndian(stsd.AsSpan(entry + 24));
        int rate = (int)(U32(stsd, entry + 32) >> 16);
        int esds = stsd.AsSpan(entry + 36).IndexOf("esds"u8);
        if (esds < 0) throw new NotSupportedException("нет esds");
        int pos = entry + 36 + esds + 8;   // после типа и версии с флагами
        int end = (int)Math.Min(stsd.Length, entry + 36 + esds - 4 + U32(stsd, entry + 36 + esds - 4));
        int bitrate = 0;
        byte[]? config = null;
        while (pos + 2 <= end && config is null)
        {
            byte tag = stsd[pos++];
            int length = 0;
            for (int k = 0; k < 4 && pos < end; k++)
            {
                byte b = stsd[pos++];
                length = (length << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) break;
            }
            switch (tag)
            {
                case 0x03:   // ES_Descriptor: ES_ID, флаги и необязательные поля перед вложенными
                    byte flags = stsd[pos + 2];
                    pos += 3;
                    if ((flags & 0x80) != 0) pos += 2;
                    if ((flags & 0x40) != 0) pos += 1 + stsd[pos];
                    if ((flags & 0x20) != 0) pos += 2;
                    break;
                case 0x04:   // DecoderConfigDescriptor: 13 байт, дальше вложенные
                    bitrate = (int)U32(stsd, pos + 9);
                    pos += 13;
                    break;
                case 0x05:
                    config = stsd.AsSpan(pos, length).ToArray();
                    break;
                default:
                    pos += length;
                    break;
            }
        }
        return (rate, channels, config ?? throw new NotSupportedException("нет AudioSpecificConfig"), bitrate);
    }

    /// <summary>Последний сэмпл (по порядку декодирования), который ещё нужен до конца фрагмента.</summary>
    private static int LastBefore(SourceTrack t, int first, double end)
    {
        int last = first;
        // DTS ≤ PTS: всё, что показывается раньше конца, декодируется раньше него
        while (last + 1 < t.Sizes.Length && t.DtsTime(last + 1) < end) last++;
        return last;
    }

    private static byte[] DefaultFtyp()
    {
        var w = new BoxWriter();
        w.Begin("ftyp");
        w.FourCc("isom"); w.U32(0x200); w.FourCc("isom"); w.FourCc("iso2"); w.FourCc("mp41");
        w.End();
        return w.ToArray();
    }

    internal static List<SourceTrack> FromFragments(List<Mp4Defragment.Track> tracks, CancellationToken ct = default) =>
        FragmentSamples(tracks, ct).Select(t => t.Expand()).ToList();

    internal static List<SourceTrack> ReadSourceTracks(Stream file, CancellationToken ct, out bool fragmented)
    {
        var moov = Mp4Keyframes.ReadBox(file, "moov", ct) ?? throw new NotSupportedException("В файле нет индекса MP4.");
        Mp4Keyframes.RequireSimpleEdits(moov);
        fragmented = Mp4Keyframes.Find(moov, 8, moov.Length, "mvex") is not null;
        if (!fragmented) return ReadSampleTables(moov, ct: ct);
        var fragments = Mp4Defragment.ReadFragmented(file, ct) ?? throw new NotSupportedException("Не удалось прочитать фрагменты.");
        return FromFragments(fragments, ct);
    }

    internal static List<SourceTrack> ReadTracks(byte[] moov) => ReadProgressiveTracks(moov, default);

    private static List<SourceTrack> ReadProgressiveTracks(byte[] moov, CancellationToken ct)
    {
        if (Mp4Keyframes.Find(moov, 8, moov.Length, "mvex") is not null)
            throw new NotSupportedException("фрагментированный MP4");
        return ReadSampleTables(moov, ct: ct);
    }

    // В гибридном MP4 первые сэмплы описаны здесь, остальные находятся во фрагментах.
    internal static List<SourceTrack> ReadSampleTables(byte[] moov, int? audioTrackIndex = null, CancellationToken ct = default) =>
        ProgressiveSamples(moov, audioTrackIndex, ct, allowVideoEndSample: true).Select(t => t.Expand()).ToList();

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
