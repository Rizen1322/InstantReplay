using Aura.Core.Settings;
using System.Collections.Immutable;
namespace Aura.Core.Tools;

public sealed record VideoSegment(string Path, TimeSpan Start, TimeSpan End, int AudioTrack = -1)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public IReadOnlyList<AudioEvent> AudioEvents { get; init; } = [];
    public bool AudioLinked { get; init; } = true;
    public bool AudioDetached { get; init; }
    /// <summary>Пустой чёрный участок перед клипом: видео можно сдвинуть, оставив звук на месте.</summary>
    public TimeSpan Gap { get; init; }
    public TimeSpan Duration => End - Start;
    public string Name => System.IO.Path.GetFileName(Path);
    public string Range => $"{Start:hh\\:mm\\:ss\\.fff} — {End:hh\\:mm\\:ss\\.fff}";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Path)) throw new ArgumentException(Loc.Text("Не указан видеофайл.", "No video file specified."));
        if (Start < TimeSpan.Zero || Duration < TimeSpan.FromMilliseconds(50))
            throw new ArgumentException(Loc.Text("Фрагмент должен быть не короче 0,05 секунды.", "A segment must be at least 0.05 seconds long."));
        if (Gap < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Gap));
        if (AudioTrack < -1) throw new ArgumentOutOfRangeException(nameof(AudioTrack));
        foreach (var audio in AudioEvents)
            if (audio.Track < 0 || audio.Start < TimeSpan.Zero || audio.End <= audio.Start ||
                audio.Position < TimeSpan.Zero || audio.SourcePath is not null && string.IsNullOrWhiteSpace(audio.SourcePath) ||
                !double.IsFinite(audio.Volume) || audio.Volume is < 0 or > 1)
                throw new ArgumentException(Loc.Text("Недопустимый звуковой фрагмент.", "Invalid audio segment."));
        foreach (var track in AudioEvents.Where(a => a.Position is null).GroupBy(a => a.Track))
        {
            TimeSpan end = TimeSpan.Zero;
            foreach (var audio in track.OrderBy(a => a.Start))
            {
                if (audio.Start < end) throw new ArgumentException(Loc.Text("Звуковые фрагменты одной дорожки перекрываются.", "Audio segments overlap on the same track."));
                end = audio.End;
            }
        }
    }

    public static IReadOnlyList<VideoSegment> Remove(
        IReadOnlyList<VideoSegment> segments, TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero || end <= start) throw new ArgumentOutOfRangeException(nameof(end));
        var kept = new List<VideoSegment>();
        foreach (var segment in segments)
        {
            if (end <= segment.Start || start >= segment.End) { kept.Add(segment); continue; }
            bool keptLeft = start - segment.Start >= TimeSpan.FromMilliseconds(50);
            if (keptLeft) kept.Add(segment with { End = start });
            if (segment.End - end >= TimeSpan.FromMilliseconds(50))
                kept.Add(keptLeft ? segment with { Id = Guid.NewGuid(), Start = end, Gap = TimeSpan.Zero } : segment with { Start = end });
        }
        if (kept.Count == 0) throw new InvalidOperationException(Loc.Text("Нельзя удалить весь ролик. Оставьте хотя бы один фрагмент.", "Keep at least one segment in the video."));
        return kept;
    }
}

/// <summary>Оставшиеся фрагменты и история монтажа, отдельно от границ выделения.</summary>
internal sealed class VideoMontage
{
    private readonly ImmutableList<VideoSegment> _source;
    private readonly EditHistory<ImmutableList<VideoSegment>> _history =
        new(parts => EditSnapshot.EstimateBytes(parts), allowRedo: false);

    public VideoMontage(VideoSegment source) => Segments = _source = ImmutableList.Create(source);

    public ImmutableList<VideoSegment> Segments { get; private set; }
    public bool HasCuts => !ReferenceEquals(Segments, _source);
    public bool CanUndo => _history.UndoCount > 0;
    public void ClearHistory() => _history.Clear();

    public bool Remove(TimeSpan start, TimeSpan end)
    {
        var kept = VideoSegment.Remove(Segments, start, end);
        if (kept.SequenceEqual(Segments)) return false;
        Apply(EditSnapshot.Capture(kept, Segments));
        return true;
    }

    public bool Reset()
    {
        if (!HasCuts) return false;
        Apply(_source);
        return true;
    }

    public bool Undo()
    {
        if (!_history.TryUndo(Segments, out var previous)) return false;
        Segments = previous;
        return true;
    }

    private void Apply(ImmutableList<VideoSegment> segments)
    {
        _history.Remember(Segments);
        Segments = segments;
    }
}

public static class VideoFiles
{
    public static string Filter => Loc.Text("Видео|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.wmv;*.ts;*.mts;*.m2ts|Все файлы|*.*", "Video|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v;*.wmv;*.ts;*.mts;*.m2ts|All files|*.*");
    public static bool IsVideo(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() is
        ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi" or ".m4v" or ".wmv" or ".ts" or ".mts" or ".m2ts";
}
