namespace Aura.Core.Saving.Mp4;

public static partial class Mp4Trim
{
    private sealed record ConcatPart(FileStream File, SourceTrack Video, SourceTrack? Audio,
        double Duration, double EndSeconds, long EndMovie) : IDisposable
    {
        public void Dispose() => File.Dispose();

        public static ConcatPart Open(string path, double duration, double previousEnd, CancellationToken ct)
        {
            if (!double.IsFinite(duration) || duration <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
            double end = previousEnd + duration;
            long endMovie = checked((long)Math.Round(end * Mp4Boxes.MovieTimescale));
            if (endMovie <= Math.Round(previousEnd * Mp4Boxes.MovieTimescale))
                throw new ArgumentOutOfRangeException(nameof(duration));

            ct.ThrowIfCancellationRequested();
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                1, FileOptions.RandomAccess);
            try
            {
                var moov = Mp4Keyframes.ReadBox(file, "moov", ct) ?? throw new NotSupportedException("В фрагменте нет moov.");
                Mp4Keyframes.RequireSimpleEdits(moov);
                var tracks = ReadProgressiveTracks(moov, ct);
                var video = tracks.FirstOrDefault(t => !t.Audio && t.Sizes.Length > 0) ??
                    throw new NotSupportedException("В фрагменте нет видеодорожки.");
                return new(file, video, tracks.FirstOrDefault(t => t.Audio), duration, end, endMovie);
            }
            catch { file.Dispose(); throw; }
        }

        public void RequireCompatible(SourceTrack video, SourceTrack? audio)
        {
            if (Video.Timescale != video.Timescale || Video.Width != video.Width || Video.Height != video.Height ||
                !Video.Display.AsSpan().SequenceEqual(video.Display) || !Video.Stsd.AsSpan().SequenceEqual(video.Stsd))
                throw new NotSupportedException("Фрагменты закодированы по-разному.");
            if (Audio is not null && audio is not null &&
                (Audio.Timescale != audio.Timescale || !Audio.Stsd.AsSpan().SequenceEqual(audio.Stsd)))
                throw new NotSupportedException("Звук фрагментов закодирован по-разному.");
        }
    }

    /// <summary>
    /// Видео копируем без перекодирования. Если граница попала внутрь пакета AAC,
    /// звуковую дорожку строим непрерывно, иначе каждый стык добавляет остаток пакета.
    /// </summary>
    public static void Concat(IReadOnlyList<string> parts, IReadOnlyList<double> durations,
        string output, Action<double>? progress = null, CancellationToken ct = default, AudioJoiner? joinAudio = null)
    {
        if (parts.Count == 0 || parts.Count != durations.Count) throw new ArgumentException("нет фрагментов для склейки");
        var inputs = new List<ConcatPart>(parts.Count);
        try
        {
            SourceTrack? audioTemplate = null;
            for (int i = 0; i < parts.Count; i++)
            {
                var part = ConcatPart.Open(parts[i], durations[i], i == 0 ? 0 : inputs[^1].EndSeconds, ct);
                inputs.Add(part);
                audioTemplate ??= part.Audio;
                part.RequireCompatible(inputs[0].Video, audioTemplate);
            }
            SourceTrack? joined = audioTemplate is null ? null : JoinPartialAudio(inputs, joinAudio, ct);
            var layout = new SampleLayout(ct);
            var tracks = IndexConcat(layout, inputs, joined ?? audioTemplate, joined is not null, ct);
            layout.Write(output, DefaultFtyp(), tracks, progress);
        }
        finally
        {
            foreach (var part in inputs) part.Dispose();
        }
    }

    private static SourceTrack? JoinPartialAudio(IReadOnlyList<ConcatPart> inputs, AudioJoiner? joinAudio, CancellationToken ct)
    {
        if (inputs.All(part => AudioFillsPart(part.Audio, part.Duration))) return null;
        if (joinAudio is null) throw new NotSupportedException("Для точных стыков звука требуется перекодирование AAC.");

        // Сведение читает очередную часть по запросу. Не удерживаем AAC всех исходных файлов.
        IEnumerable<(AacClip? Clip, double EndSeconds)> AudioParts()
        {
            foreach (var part in inputs)
            {
                ct.ThrowIfCancellationRequested();
                yield return (part.Audio is { Sizes.Length: > 0 } t
                    ? Clip(part.File, t, 0, t.Sizes.Length - 1, ct) : null, part.EndSeconds);
            }
        }

        var joined = InMemory(joinAudio(AudioParts()));
        long totalSamples = checked((long)Math.Round(inputs[^1].EndSeconds * joined.Timescale));
        long last = totalSamples - joined.Dts[^1];
        if (last is <= 0 or > Mp4AudioFormat.FrameSamples)
            throw new InvalidDataException("Сведённый звук не совпадает с длительностью монтажа.");
        joined.LastDuration = (uint)last;
        return joined;
    }

    private static bool AudioFillsPart(SourceTrack? audio, double seconds)
    {
        if (audio is null || audio.MediaStart != 0 || audio.EmptySeconds != 0) return false;
        var (rate, _, _, _) = ParseMp4a(audio.Stsd);
        if (rate != audio.Timescale ||
            Math.Abs(seconds * rate - (long)audio.Sizes.Length * Mp4AudioFormat.FrameSamples) > 1e-6) return false;
        for (int i = 0; i < audio.Sizes.Length; i++)
            if (audio.Duration(i) != Mp4AudioFormat.FrameSamples) return false;
        return true;
    }

    private static List<Mp4Defragment.Track> IndexConcat(SampleLayout layout, IReadOnlyList<ConcatPart> inputs,
        SourceTrack? audioTemplate, bool joined, CancellationToken ct)
    {
        var videoIndex = new Mp4Defragment.TrackIndex();
        var audioIndex = new Mp4Defragment.TrackIndex(recordVideoTables: false);
        var edits = new List<Mp4Defragment.Edit>();
        long movieEnd = 0;
        for (int i = 0; i < inputs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var part = inputs[i];
            AddVideoEdit(edits, part.Video, videoIndex.MediaDuration, part.EndMovie - movieEnd, ct);
            movieEnd = part.EndMovie;
            layout.Add(part.File, part.Video, videoIndex, 0, part.Video.Sizes.Length);

            // Чередуем части видео с соответствующими пакетами уже сведённого
            // звука. Каждый пакет принадлежит ровно одному интервалу монтажа.
            var audio = joined ? audioTemplate : part.Audio;
            if (audio is null) continue;
            int first = joined ? audioIndex.Sizes.Count : 0;
            int stop = !joined || i == inputs.Count - 1 ? audio.Sizes.Length :
                checked((int)Math.Ceiling(part.EndSeconds * audio.Timescale / Mp4AudioFormat.FrameSamples));
            layout.Add(part.File, audio, audioIndex, first, stop);
        }

        var video = inputs[0].Video;
        var tracks = new List<Mp4Defragment.Track>
        {
            new(1, false, video.Timescale, video.Width, video.Height, video.Name,
                video.Stsd, 0, videoIndex, Edits: edits, Display: video.Display)
        };
        if (audioTemplate is not null)
            tracks.Add(new(2, true, audioTemplate.Timescale, 0, 0, audioTemplate.Name,
                audioTemplate.Stsd, 0, audioIndex, EditMovie: movieEnd));
        return tracks;
    }

    private static void AddVideoEdit(List<Mp4Defragment.Edit> edits, SourceTrack video, long mediaOffset,
        long durationMovie, CancellationToken ct)
    {
        long end = 0;
        for (int i = 0; i < video.Sizes.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            end = Math.Max(end, video.Dts[i] + video.Cts[i] + video.Duration(i));
        }
        long delay = Math.Clamp((long)Math.Round(video.EmptySeconds * Mp4Boxes.MovieTimescale), 0, durationMovie);
        long startMedia = mediaOffset + video.MediaStart;
        long visible = Math.Min(durationMovie - delay, AvailableMovie(end, video.MediaStart, video.Timescale));
        if (visible <= 0) throw new NotSupportedException("В фрагменте нет видимых кадров.");
        // Сравниваем с началом общей правки, чтобы округление фильма до
        // миллисекунд не накапливалось на дробной частоте кадров.
        if (delay == 0 && edits.Count > 0 && edits[^1] is { Duration: > 0 } previous &&
            Math.Abs((startMedia - previous.MediaStart) * (double)Mp4Boxes.MovieTimescale / video.Timescale
                     - previous.Duration) <= 0.500001)
            edits[^1] = previous with { Duration = previous.Duration + (ulong)visible };
        else edits.Add(new(delay, startMedia, (ulong)visible));
        if (delay + visible < durationMovie)
            edits.Add(new(durationMovie - delay - visible, 0, 0));
    }
}
