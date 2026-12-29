using System.Buffers.Binary;
using Aura.Core.Saving.Mp4;
using LibVLCSharp.Shared;

namespace Aura.Core.Tools;

/// <summary>
/// Один MP4 для LibVLC: оглавление в памяти, затем данные исходного файла и M4A.
/// У внешней дорожки AddSlave перемотка сбрасывает видео на предыдущий ключевой
/// кадр. Общая таблица сэмплов сохраняет точную перемотку и один аудиовыход.
/// </summary>
internal sealed class PreviewMixInput : MediaInput
{
    private readonly string _videoPath, _audioPath;
    private readonly byte[] _header;
    private readonly record struct Extent(long Start, long Offset, bool Mix);
    private readonly Extent[] _extents;
    private int _extent;
    private readonly long _length;
    private FileStream? _video, _audio;
    private long _position;
    private bool _readFailureReported;

    private PreviewMixInput(string videoPath, string audioPath, byte[] header, Extent[] extents, long length)
    {
        CanSeek = true;
        _videoPath = videoPath;
        _audioPath = audioPath;
        _header = header;
        _extents = extents;
        _length = length;
    }

    public static PreviewMixInput Create(string videoPath, string audioPath, CancellationToken ct)
    {
        using var video = OpenFile(videoPath);
        using var mix = OpenFile(audioPath);
        var tracks = Mp4Trim.ReadSourceTracks(video, ct, out _);
        ct.ThrowIfCancellationRequested();
        var mixed = Mp4Trim.ReadSourceTracks(mix, ct, out _).Single(t => t.Audio);
        mixed.Id = checked(tracks.Max(t => t.Id) + 1);
        tracks.Add(mixed);

        var indexed = new List<Mp4Defragment.Track>();
        foreach (var t in tracks)
        {
            ct.ThrowIfCancellationRequested();
            var index = new Mp4Defragment.TrackIndex(recordVideoTables: !t.Audio);
            long fileLength = t == mixed ? mix.Length : video.Length;
            for (int i = 0; i < t.Sizes.Length; i++)
            {
                if (t.Offsets[i] < 0 || t.Sizes[i] < 0 || t.Offsets[i] > fileLength - t.Sizes[i])
                    throw new InvalidDataException("Сэмпл за пределами файла.");
                index.Add(t.Sizes[i], t.Duration(i), t.Cts[i], t.Key[i] || t.Audio);
            }
            long delay = (long)Math.Round(t.EmptySeconds * Mp4Boxes.MovieTimescale);
            long duration = (long)Mp4Boxes.ToMovie(index.PresentationEnd - t.MediaStart, t.Timescale);
            indexed.Add(new(t.Id, t.Audio, t.Timescale, t.Width, t.Height, t.Name,
                t.Stsd, t.MediaStart, index, delay, duration, Display: t.Display));
        }

        // VLC читает потоки по времени. Данные разных дорожек должны идти рядом,
        // иначе при каждом переходе он ищет аудио за концом всего видео.
        var samples = new PriorityQueue<(int Track, int Sample), (double Time, int Track)>();
        for (int n = 0; n < tracks.Count; n++)
            if (tracks[n].Sizes.Length > 0) samples.Enqueue((n, 0), (tracks[n].DtsTime(0), n));
        var spans = new List<Extent>();
        long cursor = 0;
        while (samples.TryDequeue(out var sample, out _))
        {
            var (n, i) = sample;
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            var t = tracks[n];
            if (i + 1 < t.Sizes.Length) samples.Enqueue((n, i + 1), (t.DtsTime(i + 1), n));
            indexed[n].Index.Chunks.Add((cursor, 1));
            if (t.Sizes[i] == 0) continue;
            bool audio = t == mixed;
            long source = t.Offsets[i];
            if (spans.Count == 0 || spans[^1].Mix != audio || spans[^1].Offset + cursor - spans[^1].Start != source)
                spans.Add(new(cursor, source, audio));
            cursor = checked(cursor + t.Sizes[i]);
        }
        if (spans.Count == 0) throw new InvalidDataException("Пустая запись.");

        // co64 не меняет размер при смещении данных за заголовок, даже для файлов > 4 ГБ.
        var ftyp = Mp4Keyframes.ReadTopLevel(video, "ftyp") ?? throw new InvalidDataException("Нет ftyp.");
        int prefix = checked(ftyp.Length + Mp4Defragment.BuildMoov(indexed, true).Length + 16);
        foreach (var t in indexed)
            for (int i = 0; i < t.Index.Chunks.Count; i++)
                t.Index.Chunks[i] = (checked(t.Index.Chunks[i].Offset + prefix), 1);
        var header = new byte[prefix];
        ftyp.CopyTo(header, 0);
        Mp4Defragment.BuildMoov(indexed, true).CopyTo(header, ftyp.Length);
        var mdat = header.AsSpan(prefix - 16);
        BinaryPrimitives.WriteUInt32BigEndian(mdat, 1);
        "mdat"u8.CopyTo(mdat[4..]);
        BinaryPrimitives.WriteUInt64BigEndian(mdat[8..], checked((ulong)cursor + 16));
        return new PreviewMixInput(videoPath, audioPath, header, spans.ToArray(), checked(prefix + cursor));
    }

    private static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public override bool Open(out ulong size)
    {
        size = (ulong)_length;
        try
        {
            Close();
            _video = OpenFile(_videoPath);
            _audio = OpenFile(_audioPath);
            _extent = 0;
            _position = 0;
            _readFailureReported = false;
            return true;
        }
        catch (Exception ex)
        {
            Logging.Log.Warn("Editor", $"Не удалось открыть потоки для предпросмотра: {ex.Message}");
            Close();
            return false;
        }
    }

    public override bool Seek(ulong offset)
    {
        if (offset > (ulong)_length) return false;
        _position = (long)offset;
        long pos = _position - _header.Length;
        int lo = 0, hi = _extents.Length;
        while (lo + 1 < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_extents[mid].Start <= pos) lo = mid;
            else hi = mid;
        }
        _extent = lo;
        return true;
    }

    public override unsafe int Read(IntPtr buffer, uint length)
    {
        try
        {
            if (_position >= _length) return 0;
            var dest = new Span<byte>((void*)buffer, checked((int)length));
            int total = 0;
            while (!dest.IsEmpty && _position < _length)
            {
                int count;
                if (_position < _header.Length)
                {
                    count = Math.Min(dest.Length, _header.Length - (int)_position);
                    _header.AsSpan((int)_position, count).CopyTo(dest);
                }
                else
                {
                    long pos = _position - _header.Length;
                    var extent = _extents[_extent];
                    var file = extent.Mix ? _audio : _video;
                    if (file == null) return -1;
                    long end = _extent + 1 == _extents.Length ? _length - _header.Length : _extents[_extent + 1].Start;
                    file.Position = extent.Offset + (pos - extent.Start);
                    count = file.Read(dest[..(int)Math.Min(end - pos, dest.Length)]);
                    if (count == 0) throw new EndOfStreamException("Файл закончился раньше ожидаемого.");
                    if (pos + count == end) _extent++;
                }
                _position += count;
                total += count;
                dest = dest[count..];
            }
            return total;
        }
        catch (Exception ex)
        {
            // LibVLC повторяет запросы, а исключение нельзя передавать через нативную границу.
            if (!_readFailureReported)
                Logging.Log.Warn("Editor", $"Ошибка чтения предпросмотра на позиции {_position}: {ex.Message}");
            _readFailureReported = true;
            return -1;
        }
    }

    public override void Close()
    {
        _video?.Dispose();
        _audio?.Dispose();
        _video = _audio = null;
    }
}
