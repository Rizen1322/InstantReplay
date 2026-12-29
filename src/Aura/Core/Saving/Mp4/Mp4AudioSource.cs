using System.Buffers.Binary;

namespace Aura.Core.Saving.Mp4;

/// <summary>Один открытый файл и индекс выбранной дорожки. Пакеты читаются по запросу.</summary>
internal sealed class Mp4AudioSource : IDisposable
{
    private readonly FileStream _file;
    private readonly byte[] _moov;
    private readonly Mp4Keyframes.BoxRef[] _audio;
    private readonly List<Mp4Defragment.Track>? _fragmented;
    private readonly long _movieScale;

    public int TrackCount => _fragmented?.Count ?? _audio.Length;

    public Mp4AudioSource(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.RandomAccess);
        try
        {
            _moov = Mp4Keyframes.ReadBox(_file, "moov", ct) ?? throw new NotSupportedException("Нет индекса MP4.");
            ct.ThrowIfCancellationRequested();
            if (Mp4Keyframes.Find(_moov, 8, _moov.Length, "mvex") is not null)
            {
                _fragmented = Mp4Defragment.ReadFragmented(_file, ct, audioOnly: true)
                    ?? throw new NotSupportedException("Нет фрагментов MP4.");
                _audio = [];
                return;
            }
            _movieScale = Mp4Keyframes.Find(_moov, 8, _moov.Length, "mvhd") is { } mvhd
                ? BinaryPrimitives.ReadUInt32BigEndian(_moov.AsSpan(mvhd.Body + (_moov[mvhd.Body] == 1 ? 20 : 12)))
                : Mp4Boxes.MovieTimescale;
            if (_movieScale <= 0) throw new InvalidDataException("Неверная шкала времени MP4.");
            _audio = Mp4Keyframes.Children(_moov, 8, _moov.Length)
                .Where(t => t.Type == "trak" && Mp4Keyframes.FindPath(_moov, t, "mdia", "hdlr") is { } h &&
                            _moov.AsSpan(h.Body + 8, 4).SequenceEqual("soun"u8)).ToArray();
        }
        catch { _file.Dispose(); throw; }
    }

    public Track Select(int index, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((uint)index >= (uint)TrackCount) throw new InvalidDataException("Звуковая дорожка отсутствует.");
        if (_fragmented != null)
        {
            var selected = Mp4Trim.FragmentSamples([_fragmented[index]], ct).Single().Expand();
            return new Track(_file, selected, [], 1);
        }
        var source = Mp4Trim.ReadSampleTables(_moov, index, ct).SingleOrDefault()
            ?? throw new InvalidDataException("Неполная дорожка AAC.");
        return new Track(_file, source, Mp4Keyframes.ReadEdits(_moov, _audio[index]), _movieScale);
    }

    public void Dispose() => _file.Dispose();

    // Все времена в отсчётах звука. Origin связывает физические метки пакетов
    // со шкалой показа после elst. Пустые правки не требуют чтения.
    internal readonly record struct Window(long From, long To, long Origin, int First, int Stop);

    internal sealed class Track
    {
        private readonly FileStream _source;
        private readonly Mp4Trim.SourceTrack _track;
        private readonly List<(long From, long To, long Origin)> _edits = [];
        private byte[] _buffer = [];
        public int SampleRate { get; }
        public int Channels { get; }
        public byte[] Config { get; }
        public long DurationSamples { get; }

        internal Track(FileStream source, Mp4Trim.SourceTrack track, IReadOnlyList<(long Duration, long MediaTime)> edits,
            long movieScale)
        {
            _source = source;
            _track = track;
            (SampleRate, Channels, Config, _) = Mp4Trim.ParseMp4a(track.Stsd);
            if (SampleRate <= 0 || Channels is < 1 or > 2 || track.Sizes.Length == 0)
                throw new NotSupportedException("Неподдерживаемая дорожка AAC.");
            if (edits.Count == 0)
            {
                DurationSamples = MediaSample(track.Dts[^1] + track.LastDuration);
                _edits.Add((0, DurationSamples, 0));
                return;
            }
            long movie = 0;
            foreach (var (duration, mediaTime) in edits)
            {
                long from = DurationSamples;
                movie = checked(movie + duration);
                DurationSamples = checked((long)Math.Round(movie * (double)SampleRate / movieScale));
                if (mediaTime >= 0 && DurationSamples > from)
                    _edits.Add((from, DurationSamples, from - MediaSample(mediaTime)));
            }
        }

        public long SampleAt(TimeSpan time) => checked((long)Math.Round(time.TotalSeconds * SampleRate));
        private long MediaSample(long ticks) => checked((long)Math.Round(ticks * (double)SampleRate / _track.Timescale));
        public long PacketStart(int index) => MediaSample(_track.Dts[index]);

        private int LowerBound(long sample)
        {
            int low = 0, high = _track.Sizes.Length;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (PacketStart(mid) < sample) low = mid + 1;
                else high = mid;
            }
            return low;
        }

        public IEnumerable<Window> Windows(long start, long end)
        {
            foreach (var edit in _edits)
            {
                long from = Math.Max(start, edit.From), to = Math.Min(end, edit.To);
                if (to <= from) continue;
                // Один пакет может пересекать начало. Ещё два нужны декодеру
                // для восстановления состояния фильтра на произвольном стыке.
                int first = Math.Max(0, LowerBound(from - edit.Origin) - 3);
                int stop = LowerBound(to - edit.Origin);
                if (first < stop) yield return new(from, to, edit.Origin, first, stop);
            }
        }

        public ReadOnlySpan<byte> ReadPacket(int index)
        {
            int size = _track.Sizes[index];
            long offset = _track.Offsets[index];
            if (size <= 0 || offset < 0 || offset > _source.Length - size) throw new InvalidDataException("Неполный пакет AAC.");
            if (_buffer.Length < size) _buffer = new byte[Math.Max(size, 4096)];
            _source.Position = offset;
            _source.ReadExactly(_buffer.AsSpan(0, size));
            return _buffer.AsSpan(0, size);
        }
    }
}
