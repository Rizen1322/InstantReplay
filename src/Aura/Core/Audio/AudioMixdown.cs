using Aura.Core.Saving.Mp4;

namespace Aura.Core.Audio;

/// <summary>Игра и микрофон в одну AAC-дорожку штатными кодеками Windows, без ffmpeg.</summary>
public static class AudioMixdown
{
    private const int BlockFrames = 480;

    public static Mp4Trim.AacClip Mix(IReadOnlyList<Mp4Trim.AacClip> tracks) => Mix(tracks, CancellationToken.None);

    public static Mp4Trim.AacClip Mix(IReadOnlyList<Mp4Trim.AacClip> tracks, CancellationToken ct, Func<int, double, float>? gainAt = null)
    {
        ct.ThrowIfCancellationRequested();
        const int rate = AacEncoder.SampleRate;
        if (tracks.Count == 0) throw new ArgumentException("нечего сводить");
        if (tracks.Any(t => t.SampleRate != rate || t.Channels is < 1 or > 2))
            throw new NotSupportedException("сведение умеет только 48 кГц моно и стерео");

        double start = tracks.Min(t => t.StartSeconds);
        var readers = new List<TrackReader>();
        try
        {
            foreach (var track in tracks) readers.Add(new TrackReader(track, start));
            long total = readers.Max(r => r.End);
            int bitrate = AudioMixerEngine.GameBitrate;
            var frames = new List<byte[]>();
            using var encoder = new AacEncoder(2, bitrate);
            encoder.FrameReady += (frame, _) => frames.Add(frame.ToArray());
            var limiter = new Limiter(2);
            var block = new float[BlockFrames * 2];
            int skip = Limiter.LookaheadFrames;
            long emitted = 0;

            // Decode only the current block: full-length PCM would consume gigabytes on long recordings.
            for (long at = 0; at < checked(total + Limiter.LookaheadFrames); at = checked(at + BlockFrames))
            {
                ct.ThrowIfCancellationRequested();
                Array.Clear(block);
                double timeSeconds = start + (at + BlockFrames * 0.5) / rate;
                for (int t = 0; t < readers.Count; t++)
                {
                    float gain = gainAt is null ? 1f : gainAt(t, timeSeconds);
                    readers[t].AddTo(block, at, gain);
                }
                limiter.Process(block, BlockFrames);
                int first = Math.Min(skip, BlockFrames);
                skip -= first;
                int have = (int)Math.Min(BlockFrames - first, total - emitted);
                if (have <= 0) continue;
                encoder.Encode(block.AsSpan(first * 2, have * 2), have, emitted * TimeSpan.TicksPerSecond / rate);
                emitted += have;
            }
            int expected = checked((int)((total + Mp4AudioFormat.FrameSamples - 1) / Mp4AudioFormat.FrameSamples));
            ct.ThrowIfCancellationRequested();
            encoder.Complete();
            if (frames.Count < expected) throw new InvalidOperationException("AAC-энкодер не выдал весь сведённый звук");
            if (frames.Count > expected) frames.RemoveRange(expected, frames.Count - expected);
            return new Mp4Trim.AacClip(rate, 2, encoder.AudioSpecificConfig, bitrate, frames, start);
        }
        finally { foreach (var reader in readers) reader.Dispose(); }
    }

    private sealed class TrackReader : IDisposable
    {
        private readonly Mp4Trim.AacClip _clip;
        private readonly AacDecoder _decoder;
        private readonly List<float> _pcm = [];
        private readonly long[]? _sampleOffsets;
        private readonly long _offset;
        private int _input, _packet, _pcmOffset;
        private const int Samples = Mp4AudioFormat.FrameSamples;
        public long End { get; }

        public TrackReader(Mp4Trim.AacClip clip, double start)
        {
            _clip = clip;
            _offset = checked((long)Math.Round((clip.StartSeconds - start) * clip.SampleRate));
            _sampleOffsets = clip.SampleOffsets is { Length: > 0 } offsets && offsets.Length == clip.Frames.Count
                ? offsets : null;
            End = clip.Frames.Count == 0 ? _offset : checked(Position(clip.Frames.Count - 1) + Samples);
            _decoder = new AacDecoder(clip.SampleRate, clip.Channels, clip.Config);
        }

        private long Position(int packet) => checked(_offset + (_sampleOffsets?[packet] ?? (long)packet * Samples));

        private void EnsureDecoded()
        {
            if (_pcmOffset < _pcm.Count) return;
            _pcm.Clear();
            _pcmOffset = 0;
            while (_pcm.Count == 0 && _input < _clip.Frames.Count)
            {
                _decoder.Decode(_clip.Frames[_input], (long)_input * Samples * TimeSpan.TicksPerSecond / _clip.SampleRate, _pcm);
                if (++_input == _clip.Frames.Count) _decoder.Complete(_pcm);
            }
            if (_pcm.Count == 0 || _pcm.Count % (Samples * _clip.Channels) != 0)
                throw new InvalidDataException("Декодер вернул неполный звуковой кадр");
        }

        public void AddTo(float[] block, long at, float gain = 1f)
        {
            long until = at + BlockFrames;
            while (_packet < _clip.Frames.Count)
            {
                long start = Position(_packet);
                if (start >= until) return;
                EnsureDecoded();
                long first = Math.Max(at, start), last = Math.Min(until, start + Samples);
                int source = _pcmOffset + (int)(first - start) * _clip.Channels;
                for (long sample = first; sample < last; sample++)
                {
                    float left = _pcm[source++] * gain;
                    float right = _clip.Channels == 1 ? left : _pcm[source++] * gain;
                    int target = (int)(sample - at) * 2;
                    block[target] += left;
                    block[target + 1] += right;
                }
                if (last < start + Samples) return;
                _packet++;
                _pcmOffset += Samples * _clip.Channels;
            }
        }

        public void Dispose() => _decoder.Dispose();
    }

    internal delegate void PcmBlock(long offset, ReadOnlySpan<float> samples);

    /// <summary>Передавать PCM только из выбранного интервала. Паузы задаёт смещение блока.</summary>
    internal static void ReadPcm(Mp4AudioSource.Track track, long start, long end, PcmBlock write, CancellationToken ct)
    {
        const int block = Mp4AudioFormat.FrameSamples;
        int channels = track.Channels;
        var pcm = new List<float>(block * channels);
        long cursor = start;
        foreach (var window in track.Windows(start, end))
        {
            ct.ThrowIfCancellationRequested();
            using var decoder = new AacDecoder(track.SampleRate, channels, track.Config);
            int decoded = window.First;
            for (int i = window.First; i <= window.Stop; i++)
            {
                ct.ThrowIfCancellationRequested();
                pcm.Clear();
                if (i == window.Stop) decoder.Complete(pcm);
                else decoder.Decode(track.ReadPacket(i), (long)(i - window.First) * block *
                    TimeSpan.TicksPerSecond / track.SampleRate, pcm);
                if (pcm.Count % (block * channels) != 0)
                    throw new NotSupportedException("Нестандартная длина пакета AAC.");
                for (int p = 0; p < pcm.Count; p += block * channels, decoded++)
                {
                    if (decoded >= window.Stop) throw new InvalidDataException("Лишний кадр AAC.");
                    long at = window.Origin + track.PacketStart(decoded);
                    long from = Math.Max(cursor, Math.Max(window.From, at));
                    long to = Math.Min(window.To, at + block);
                    if (from >= to) continue;
                    int first = p + (int)(from - at) * channels;
                    write(from - start, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pcm)
                        .Slice(first, (int)(to - from) * channels));
                    cursor = to;
                }
            }
            if (decoded != window.Stop) throw new InvalidDataException("Декодирован не весь фрагмент AAC.");
        }
    }

    /// <summary>Точный интервал в PCM16. Начальная и внутренняя паузы записываются тишиной.</summary>
    internal static void WriteGapFilledWav(Mp4AudioSource.Track track, TimeSpan start, TimeSpan end,
        string wavPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long first = track.SampleAt(start), stop = track.SampleAt(end);
        int rate = track.SampleRate, channels = track.Channels;
        int bytesPerSampleFrame = channels * sizeof(short);
        long length = checked((stop - first) * bytesPerSampleFrame);
        if (length <= 0 || length > uint.MaxValue - 36L)
            throw new InvalidDataException("Размер звукового фрагмента выходит за пределы WAV.");
        var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(wavPath))!);
        if (drive.AvailableFreeSpace < length + 44)
            throw new IOException("Недостаточно места для временного звукового фрагмента.");

        using var stream = new FileStream(wavPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write((uint)(length + 36));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * bytesPerSampleFrame);
        writer.Write((short)bytesPerSampleFrame);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write((uint)length);

        byte[] zeros = new byte[16384];
        short[] converted = new short[Mp4AudioFormat.FrameSamples * channels];
        void PadTo(long bytes)
        {
            long remaining = 44 + bytes - stream.Position;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, zeros.Length);
                stream.Write(zeros, 0, count);
                remaining -= count;
            }
        }

        ReadPcm(track, first, stop, (offset, samples) =>
        {
            PadTo(offset * bytesPerSampleFrame);
            for (int i = 0; i < samples.Length; i++)
                converted[i] = (short)Math.Round(Math.Clamp(samples[i], -1f, 1f) * short.MaxValue);
            stream.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(converted.AsSpan(0, samples.Length)));
        }, ct);
        PadTo(length);
        if (stream.Position != 44 + length) throw new InvalidDataException("Неверная длина звукового фрагмента.");
    }
}
