using System.Buffers.Binary;

namespace Aura.Core.Saving.Mp4;

public static partial class Mp4Trim
{
    /// <summary>
    /// Влезут ли смещения кусков в 32-битный stco: суммарный размер файла
    /// (ftyp + ИТОГОВЫЙ moov + заголовок mdat + данные) не должен превышать
    /// uint.MaxValue. <paramref name="moovLen"/> — длина moov, собранного с stco:
    /// с co64 он длиннее на 4 байта на каждый кусок, и по нему проверка — нижняя
    /// граница, а точную раскладку даёт повторная сборка.
    /// </summary>
    internal static bool NeedsCo64(long ftypLen, long dataLen, int mdatHeader, int moovLen) =>
        ftypLen + dataLen + mdatHeader + moovLen > uint.MaxValue;

    private static long AvailableMovie(long presentationEnd, long mediaStart, int timescale) =>
        checked((long)Math.Round(Math.Max(0, presentationEnd - mediaStart) *
            (double)Mp4Boxes.MovieTimescale / timescale));

    // Обрезка чередует дорожки каждые полсекунды, склейка — на границах частей.
    // Диапазон сэмплов в таблице и диапазон для записи mdat должны совпадать.
    private sealed class SampleLayout(CancellationToken ct)
    {
        private readonly record struct Chunk(Stream File, SourceTrack Track, int First, int Stop);
        private readonly List<Chunk> _chunks = [];
        private long _length;

        public void Add(Stream file, SourceTrack track, Mp4Defragment.TrackIndex index, int first, int stop)
        {
            if (first < 0 || first > stop || stop > track.Sizes.Length)
                throw new InvalidDataException("Границы фрагмента выходят за пределы дорожки.");
            if (first == stop) return;
            index.Chunks.Add((_length, stop - first)); // Пока относительно начала mdat.
            _chunks.Add(new(file, track, first, stop));
            for (int i = first; i < stop; i++)
            {
                if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                index.Add(track.Sizes[i], track.Duration(i), track.Audio ? 0 : track.Cts[i], track.Audio || track.Key[i]);
                _length = checked(_length + track.Sizes[i]);
            }
        }

        public void Write(string output, byte[] ftyp, IReadOnlyList<Mp4Defragment.Track> tracks, Action<double>? progress)
        {
            if (tracks.Count == 0 || _length <= 0) throw new InvalidDataException("В выделенном участке нет данных.");
            ct.ThrowIfCancellationRequested();
            var (moov, mdat) = BuildHeader(ftyp.Length, tracks);
            ct.ThrowIfCancellationRequested();
            using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1 << 20, FileOptions.SequentialScan);
            target.Write(ftyp);
            target.Write(moov);
            target.Write(mdat);
            long start = target.Position;
            long lastReport = Environment.TickCount64;
            void Report()
            {
                if (progress is null || Environment.TickCount64 - lastReport < 80) return;
                lastReport = Environment.TickCount64;
                progress((target.Position - start) / (double)_length);
            }
            var buffer = new byte[1 << 20];
            foreach (var chunk in _chunks)
            {
                ct.ThrowIfCancellationRequested();
                CopyChunk(chunk, target, buffer, Report);
            }
            ct.ThrowIfCancellationRequested();
            if (target.Position - start != _length)
                throw new InvalidDataException("Размер mdat не совпадает с размерами сэмплов.");
            target.Flush(flushToDisk: true);
            progress?.Invoke(1);
            ct.ThrowIfCancellationRequested();
        }

        private (byte[] Moov, byte[] Mdat) BuildHeader(int ftypLength, IReadOnlyList<Mp4Defragment.Track> tracks)
        {
            int mdatSize = _length + 8 > uint.MaxValue ? 16 : 8;
            // Размер итогового moov зависит от co64, но не от значений смещений.
            int moovSize = Mp4Defragment.WriteMoov(tracks, false).Length;
            bool co64 = NeedsCo64(ftypLength, _length, mdatSize, moovSize);
            if (co64) moovSize = Mp4Defragment.WriteMoov(tracks, true).Length;
            long start = (long)ftypLength + moovSize + mdatSize;
            foreach (var track in tracks)
            {
                var chunks = track.Index.Chunks;
                for (int c = 0; c < chunks.Count; c++)
                    chunks[c] = (checked(chunks[c].Offset + start), chunks[c].Count);
            }
            ct.ThrowIfCancellationRequested();
            var moov = Mp4Defragment.BuildMoov(tracks, co64);
            if (moov.Length != moovSize) throw new InvalidOperationException("Смещение mdat не совпало с оглавлением.");
            var header = new byte[mdatSize];
            BinaryPrimitives.WriteUInt32BigEndian(header, mdatSize == 16 ? 1u : checked((uint)(_length + 8)));
            "mdat"u8.CopyTo(header.AsSpan(4));
            if (mdatSize == 16) BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), checked((ulong)_length + 16));
            return (moov, header);
        }

        private void CopyChunk(Chunk chunk, Stream target, byte[] buffer, Action report)
        {
            var (file, track, first, stop) = chunk;
            if (track.Memory is { } frames)
            {
                for (int i = first; i < stop; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    target.Write(frames[i]);
                    if ((i & 255) == 0) report();
                }
                return;
            }

            // Соседние в исходнике сэмплы читаем одним проходом. Отмену проверяем
            // на каждом мегабайте, даже если исходный файл состоит из одного куска.
            for (int i = first; i < stop;)
            {
                long offset = track.Offsets[i];
                long length = track.Sizes[i++];
                while (i < stop && track.Offsets[i] == offset + length) length += track.Sizes[i++];
                file.Position = offset;
                while (length > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    int bytes = (int)Math.Min(buffer.Length, length);
                    file.ReadExactly(buffer, 0, bytes);
                    target.Write(buffer, 0, bytes);
                    length -= bytes;
                    report();
                }
            }
        }
    }

    private static void WriteSelection(Stream source, string output,
        List<(SourceTrack Track, int First, int Last)> picked, double start, double end, double anchor,
        byte[]? ftyp, Action<double>? progress, CancellationToken ct)
    {
        // Порядок данных в mdat: куски по полсекунды от каждой дорожки по очереди
        var layout = new SampleLayout(ct);
        var indexes = picked.Select(p => new Mp4Defragment.TrackIndex(recordVideoTables: !p.Track.Audio)).ToArray();
        var cursor = picked.Select(p => p.First).ToArray();
        for (double window = anchor + InterleaveSeconds; cursor.Where((c, n) => c <= picked[n].Last).Any(); window += InterleaveSeconds)
        {
            ct.ThrowIfCancellationRequested();
            for (int n = 0; n < picked.Count; n++)
            {
                var (track, _, last) = picked[n];
                int from = cursor[n];
                while (cursor[n] <= last && track.DtsTime(cursor[n]) < window) cursor[n]++;
                layout.Add(source, track, indexes[n], from, cursor[n]);
            }
        }

        var outTracks = new List<Mp4Defragment.Track>();
        long fragmentMovie = (long)Math.Round((end - start) * Mp4Boxes.MovieTimescale);
        for (int n = 0; n < picked.Count; n++)
        {
            var (t, first, _) = picked[n];
            var index = indexes[n];
            // С какого места новой шкалы дорожки показывать, чтобы ноль фрагмента был ровно start
            double delay = start >= 0 ? Math.Max(0, t.EmptySeconds - start) : 0;
            long media = (long)Math.Round((start + delay - t.EmptySeconds) * t.Timescale) + t.MediaStart - t.Dts[first];
            long empty = (long)Math.Round(delay * Mp4Boxes.MovieTimescale);
            if (media < 0)
            {
                empty += (long)Math.Round(-media * (double)Mp4Boxes.MovieTimescale / t.Timescale);
                media = 0;
            }
            // B-frames can finish presenting after the last decode timestamp.
            long available = AvailableMovie(index.PresentationEnd, media, t.Timescale);
            long edit = Math.Min(fragmentMovie - empty, available);
            if (edit <= 0) continue;
            outTracks.Add(new Mp4Defragment.Track(outTracks.Count + 1, t.Audio, t.Timescale, t.Width, t.Height, t.Name,
                t.Stsd, media, index, empty, edit, Display: t.Display));
        }
        layout.Write(output, ftyp ?? DefaultFtyp(), outTracks, progress);
    }
}
