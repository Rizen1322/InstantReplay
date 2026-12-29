using System.Buffers.Binary;
using Sample = Aura.Core.Saving.Mp4.Mp4Trim.Sample;
using SourceTrack = Aura.Core.Saving.Mp4.Mp4Trim.SourceTrack;

namespace Aura.Core.Saving.Mp4;

public static partial class Mp4Defragment
{
    // Один обход и для проверки только что закрытой записи, и для монтажа.
    // Оглавление с произвольным доступом нужно только во втором случае.
    internal static void VisitFragments(Stream file, byte[] moov,
        Func<SourceTrack, Action<Sample>> visitor, CancellationToken ct = default)
    {
        if (!ReadFragments(file, TopLevel(file), moov, visitor, null, ct))
            throw new InvalidDataException("Нет полных фрагментов MP4.");
    }

    private static List<Track>? FragmentTracks(Stream file, List<Box> boxes, Box moovBox,
        List<long>? moofs, CancellationToken ct = default, bool audioOnly = false)
    {
        if (moovBox.Header != 8 || moovBox.Size > Mp4Keyframes.MaxMoovBytes)
            throw new NotSupportedException("Неподдерживаемый размер оглавления MP4.");
        var moov = Read(file, moovBox.Offset, (int)moovBox.Size);
        var tracks = new List<Track>();

        Action<Sample> BuildIndex(SourceTrack t)
        {
            if (audioOnly && !t.Audio) return static _ => { };
            var index = new TrackIndex(recordVideoTables: !t.Audio);
            tracks.Add(new(t.Id, t.Audio, t.Timescale, t.Width, t.Height, t.Name, t.Stsd, t.MediaStart, index,
                Display: t.Display));
            long nextOffset = -1;
            return s =>
            {
                if (index.FirstDts < 0) index.FirstDts = s.Dts;
                if (s.Dts != index.FirstDts + index.MediaDuration || (t.Audio && s.Cts != 0))
                    throw new NotSupportedException("Исходное время фрагментов не помещается в непрерывную таблицу MP4.");
                if (nextOffset == s.Offset && index.Chunks.Count > 0)
                {
                    var (start, count) = index.Chunks[^1];
                    index.Chunks[^1] = (start, checked(count + 1));
                }
                else index.Chunks.Add((s.Offset, 1));
                index.Add(s.Size, s.Duration, s.Cts, s.Key);
                nextOffset = checked(s.Offset + s.Size);
            };
        }

        if (!ReadFragments(file, boxes, moov, BuildIndex, moofs, ct)) return null;
        return tracks.Where(t => t.Index.Sizes.Count > 0).ToList();
    }

    private sealed class FragmentTrack(bool audio, Action<Sample> consume)
    {
        public readonly bool Audio = audio;
        public long Dts;
        public bool HasSamples { get; private set; }

        public void Add(long offset, int size, int cts, uint duration, bool key)
        {
            consume(new Sample(offset, size, Dts, cts, duration, key || Audio));
            Dts = checked(Dts + duration);
            HasSamples = true;
        }
    }

    private static bool ReadFragments(Stream file, IEnumerable<Box> boxes, byte[] moov,
        Func<SourceTrack, Action<Sample>> visitor, List<long>? moofs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Mp4Keyframes.RequireSimpleEdits(moov);
        var initial = Mp4Trim.ProgressiveSamples(moov, ct: ct).OrderBy(t => t.Header.Id).ToList();
        if (initial.Count != Mp4Keyframes.Children(moov, 8, moov.Length).Count(b => b.Type == "trak"))
            throw new NotSupportedException("В MP4 есть неподдерживаемые дорожки.");
        var tracks = new Dictionary<int, FragmentTrack>();
        foreach (var table in initial)
        {
            var t = table.Header;
            if (t.Stsd.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(t.Stsd.AsSpan(12)) != 1)
                throw new NotSupportedException("Во время записи менялся формат дорожки.");
            if (t.EmptySeconds > 0)
                throw new NotSupportedException("В начальном индексе фрагментированного файла есть пауза.");
            var track = new FragmentTrack(t.Audio, visitor(t));
            if (!tracks.TryAdd(t.Id, track)) throw new InvalidDataException("Повторяется номер дорожки MP4.");
            // У части MP4 первая группа кадров записана обычным способом, до первого moof.
            foreach (var s in table.Samples)
                track.Add(s.Offset, s.Size, s.Cts, s.Duration, s.Key);
        }

        byte[] buffer = [];
        foreach (var box in boxes)
        {
            ct.ThrowIfCancellationRequested();
            if (box.Type != "moof") continue;
            if (box.Size > file.Length - box.Offset || box.Size > Mp4Keyframes.MaxMoovBytes) return false;
            moofs?.Add(box.Offset);
            int length = (int)box.Size - box.Header;
            if (buffer.Length < length) buffer = new byte[length];
            file.Position = box.Offset + box.Header;
            file.ReadExactly(buffer.AsSpan(0, length));
            if (!ReadMoof(buffer.AsSpan(0, length), box.Offset, tracks, ct)) return false;
        }
        return tracks.Values.Any(t => t.HasSamples);
    }

    private static bool ReadMoof(ReadOnlySpan<byte> data, long offset,
        Dictionary<int, FragmentTrack> tracks, CancellationToken ct)
    {
        bool parsed = false;
        while (data.Length >= 8)
        {
            int size = BinaryPrimitives.ReadInt32BigEndian(data);
            if (size < 8 || size > data.Length) return false;
            if (data.Slice(4, 4).SequenceEqual("traf"u8))
            {
                if (!ReadTraf(data[8..size], offset, tracks, ct)) return false;
                parsed = true;
            }
            data = data[size..];
        }
        return parsed && data.IsEmpty;
    }

    private readonly record struct RunDefaults(long Base, uint Duration, uint Size, uint Flags);

    private static bool ReadTraf(ReadOnlySpan<byte> data, long offset,
        Dictionary<int, FragmentTrack> tracks, CancellationToken ct)
    {
        FragmentTrack? track = null;
        RunDefaults defaults = default;
        long next = offset;
        bool started = false, timed = false;
        while (data.Length >= 12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data);
            if (length < 12 || length > data.Length) return false;
            var type = data.Slice(4, 4);
            byte version = data[8];
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(data[8..]) & 0xFFFFFF;
            var body = data[12..length];
            if (type.SequenceEqual("tfhd"u8))
            {
                if (track != null || !tracks.TryGetValue((int)Take32(ref body), out track)) return false;
                next = (flags & 1) != 0 ? Take64(ref body) : offset;
                if ((flags & 2) != 0 && Take32(ref body) != 1) return false;
                defaults = new(next,
                    (flags & 8) != 0 ? Take32(ref body) : 0,
                    (flags & 16) != 0 ? Take32(ref body) : 0,
                    (flags & 32) != 0 ? Take32(ref body) : 0);
            }
            else if (type.SequenceEqual("tfdt"u8))
            {
                if (track == null || version > 1 || started || timed) return false;
                track.Dts = version == 1 ? Take64(ref body) : Take32(ref body);
                timed = true;
            }
            else if (type.SequenceEqual("trun"u8))
            {
                if (track == null || version > 1 ||
                    !ReadRun(body, version, flags, defaults, track, ref next, ct)) return false;
                started = true;
            }
            data = data[length..];
        }
        return track != null && data.IsEmpty;
    }

    private static bool ReadRun(ReadOnlySpan<byte> data, byte version, uint flags, RunDefaults defaults,
        FragmentTrack track, ref long offset, CancellationToken ct)
    {
        int count = (int)Take32(ref data);
        if (count < 0) return false;
        if ((flags & 1) != 0) offset = checked(defaults.Base + unchecked((int)Take32(ref data)));
        uint firstFlags = (flags & 4) != 0 ? Take32(ref data) : defaults.Flags;
        int perSample = 4 * System.Numerics.BitOperations.PopCount((flags >> 8) & 15u);
        if ((long)count * perSample != data.Length || offset < 0) return false;

        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            uint duration = (flags & 0x100) != 0 ? Take32(ref data) : defaults.Duration;
            uint size = (flags & 0x200) != 0 ? Take32(ref data) : defaults.Size;
            uint sampleFlags = (flags & 0x400) != 0 ? Take32(ref data) : i == 0 ? firstFlags : defaults.Flags;
            uint cts = (flags & 0x800) != 0 ? Take32(ref data) : 0;
            if (size is 0 or > int.MaxValue || duration == 0 || (version == 0 && cts > int.MaxValue)) return false;
            track.Add(offset, (int)size, unchecked((int)cts), duration, (sampleFlags & 0x00010000) == 0);
            offset = checked(offset + size);
        }
        return true;
    }

    private static uint Take32(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new InvalidDataException("Обрезан заголовок фрагмента MP4.");
        uint value = BinaryPrimitives.ReadUInt32BigEndian(data);
        data = data[4..];
        return value;
    }

    private static long Take64(ref ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) throw new InvalidDataException("Обрезан заголовок фрагмента MP4.");
        long value = checked((long)BinaryPrimitives.ReadUInt64BigEndian(data));
        data = data[8..];
        return value;
    }
}
