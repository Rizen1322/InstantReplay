namespace Aura.Core.Saving.Mp4;

/// <summary>Интервал показа в секундах от начала фильма, после применения списка правок.</summary>
internal readonly record struct PresentationInterval(double Start, double End);

/// <summary>Проверка записанного контейнера. Структурные ошибки не позволяют
/// публиковать файл. Несовпадение с планом записи отличает неполный, но пригодный
/// к воспроизведению файл от полного.</summary>
internal sealed record Mp4Recording(PresentationInterval Video, int Frames, bool StartsWithKeyframe,
    IReadOnlyList<PresentationInterval> Audio, bool AudioGaps)
{
    // Время правок квантуется по 1 мс. По краям звука возможен неполный кадр AAC.
    private const double MovieTolerance = 0.002;
    private const double AudioTolerance = Mp4AudioFormat.FrameSamples / 48000d + MovieTolerance;

    internal static Mp4Recording Inspect(string path)
    {
        using var source = File.OpenRead(path);
        var moov = Mp4Keyframes.ReadTopLevel(source, "moov") ?? throw new InvalidDataException("Нет moov");
        bool fragmented = Mp4Keyframes.Find(moov, 8, moov.Length, "mvex") is not null;
        var media = new Mp4Defragment.MediaRanges(source);
        var tracks = new List<TrackCheck>();
        Action<Mp4Trim.Sample> BeginTrack(Mp4Trim.SourceTrack header)
        {
            var check = new TrackCheck(header, media);
            tracks.Add(check);
            return check.Add;
        }

        if (fragmented)
            Mp4Defragment.VisitFragments(source, moov, BeginTrack);
        else
            foreach (var table in Mp4Trim.ProgressiveSamples(moov))
            {
                var append = BeginTrack(table.Header);
                foreach (var sample in table.Samples) append(sample);
            }

        var video = tracks.FirstOrDefault(t => !t.Audio && t.Count > 0)
            ?? throw new InvalidDataException("Нет видеокадров");
        if (!video.HasKey) throw new InvalidDataException("Нет ключевых кадров");
        var sound = tracks.Where(t => t.Audio && t.Count > 0).ToArray();
        return new(video.Interval(fragmented), video.Count, video.StartsWithKeyframe,
            sound.Select(t => t.Interval(fragmented)).ToArray(), sound.Any(t => t.Gaps));
    }

    private sealed class TrackCheck(Mp4Trim.SourceTrack t, Mp4Defragment.MediaRanges media)
    {
        private double _start = double.MaxValue, _end;
        private long _nextDts = -1;
        public bool Audio => t.Audio;
        public int Count { get; private set; }
        public bool HasKey { get; private set; }
        public bool StartsWithKeyframe { get; private set; }
        public bool Gaps { get; private set; }

        public void Add(Mp4Trim.Sample s)
        {
            media.Check(t.Id, Count, s.Offset, s.Size);
            if (s.Duration == 0 || s.Dts < _nextDts) throw new InvalidDataException("Нарушен порядок DTS");
            if (Count == 0) StartsWithKeyframe = s.Key;
            if (Audio && (s.Duration > Mp4AudioFormat.FrameSamples + 1 || (Count > 0 && s.Dts > _nextDts + 1)))
                Gaps = true;
            _nextDts = checked(s.Dts + s.Duration);
            double pts = t.Time(checked(s.Dts + s.Cts));
            _start = Math.Min(_start, pts);
            _end = Math.Max(_end, pts + s.Duration / (double)t.Timescale);
            HasKey |= s.Key;
            Count = checked(Count + 1);
        }

        public PresentationInterval Interval(bool fragmented)
        {
            double end = !fragmented && t.EditEndSeconds is { } stop ? Math.Min(_end, stop) : _end;
            return new(Math.Max(t.EmptySeconds, _start), end);
        }
    }

    internal void Require(double? seconds, int? audioCount, int? videoFrames = null,
        IReadOnlyList<PresentationInterval>? expectedAudio = null)
    {
        if (audioCount.HasValue && Audio.Count != audioCount.Value)
            throw new InvalidDataException($"Ожидалось аудиодорожек {audioCount}, получено {Audio.Count}");
        if (videoFrames.HasValue && Frames != videoFrames.Value)
            throw new InvalidDataException($"Ожидалось кадров {videoFrames}, получено {Frames}");
        if (seconds is not { } expected) return;
        if (!StartsWithKeyframe || Video.Start > MovieTolerance || Math.Abs(Video.End - expected) > MovieTolerance)
            throw new InvalidDataException($"Ожидалось {expected:F3} с видео, получено {Video.Start:F3}–{Video.End:F3} с");
        if (AudioGaps) throw new InvalidDataException("Разрыв между пакетами AAC");
        for (int i = 0; i < Audio.Count; i++)
        {
            var plan = expectedAudio?[i] ?? new PresentationInterval(0, expected);
            var actual = Audio[i];
            if (actual.End <= actual.Start || Math.Abs(actual.Start - plan.Start) > AudioTolerance ||
                Math.Abs(actual.End - plan.End) > AudioTolerance)
                throw new InvalidDataException($"Дорожка {i + 1}: ожидался звук {plan.Start:F3}–{plan.End:F3} с, " +
                                               $"получено {actual.Start:F3}–{actual.End:F3} с");
        }
    }
}
