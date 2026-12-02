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
            int total = readers.Max(r => r.End);
            int bitrate = AudioMixerEngine.GameBitrate;
            var frames = new List<byte[]>();
            using var encoder = new AacEncoder(2, bitrate);
            encoder.FrameReady += (frame, _) => frames.Add(frame.ToArray());
            var limiter = new Limiter(2);
            var block = new float[BlockFrames * 2];
            int skip = Limiter.LookaheadFrames, emitted = 0;

            // Decode only the current block: full-length PCM would consume gigabytes on long recordings.
            for (int at = 0; at < checked(total + Limiter.LookaheadFrames); at = checked(at + BlockFrames))
            {
                ct.ThrowIfCancellationRequested();
                Array.Clear(block);
                double timeSeconds = start + (at + BlockFrames * 0.5) / rate;
                for (int t = 0; t < readers.Count; t++)
                {
                    float gain = gainAt is null ? 1f : gainAt(t, timeSeconds);
                    readers[t].AddTo(block, at, gain);
                }
                if (readers.All(r => r.Ended)) total = readers.Max(r => r.ActualEnd);
                limiter.Process(block, BlockFrames);
                int first = Math.Min(skip, BlockFrames);
                skip -= first;
                int have = Math.Min(BlockFrames - first, total - emitted);
                if (have <= 0) continue;
                encoder.Encode(block.AsSpan(first * 2, have * 2), have, (long)emitted * 10_000_000 / rate);
                emitted += have;
            }
            int expected = checked((total + Mp4AudioFormat.FrameSamples - 1) / Mp4AudioFormat.FrameSamples);
            Array.Clear(block);
            for (int tail = 0; frames.Count < expected && tail < 4 * Mp4AudioFormat.FrameSamples; tail += BlockFrames)
            {
                ct.ThrowIfCancellationRequested();
                encoder.Encode(block, BlockFrames, (long)(emitted + tail) * 10_000_000 / rate);
            }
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
        private readonly int _offset;
        private int _frame, _sample;
        private long _timelineSample, _silenceRemaining;
        public int End { get; }
        public int ActualEnd => checked(_offset + (int)_timelineSample + (_pcm.Count - _sample) / _clip.Channels);
        public bool Ended => _frame >= _clip.Frames.Count && _sample >= _pcm.Count && _silenceRemaining <= 0;

        public TrackReader(Mp4Trim.AacClip clip, double start)
        {
            _clip = clip;
            _offset = checked((int)Math.Round((clip.StartSeconds - start) * clip.SampleRate));
            _sampleOffsets = clip.SampleOffsets is { Length: > 0 } offsets && offsets.Length == clip.Frames.Count
                ? offsets : null;
            End = _sampleOffsets is not null
                ? checked(_offset + (int)_sampleOffsets[^1] + Mp4AudioFormat.FrameSamples)
                : checked(_offset + clip.Frames.Count * Mp4AudioFormat.FrameSamples);
            _decoder = new AacDecoder(clip.SampleRate, clip.Channels, clip.Config);
        }

        public void AddTo(float[] block, int at, float gain = 1f)
        {
            int first = Math.Clamp(_offset - at, 0, BlockFrames);
            int last = Math.Clamp(End - at, 0, BlockFrames);
            while (first < last)
            {
                if (_silenceRemaining > 0)
                {
                    int skip = (int)Math.Min(last - first, _silenceRemaining);
                    _silenceRemaining -= skip;
                    _timelineSample += skip;
                    first += skip;
                    continue;
                }
                if (_sample >= _pcm.Count)
                {
                    if (_frame >= _clip.Frames.Count) return;
                    if (_sampleOffsets is not null && _sampleOffsets[_frame] > _timelineSample)
                    {
                        _silenceRemaining = _sampleOffsets[_frame] - _timelineSample;
                        continue;
                    }
                    _pcm.Clear();
                    _sample = 0;
                    long ptsTicks = (_sampleOffsets is not null ? _sampleOffsets[_frame] : (long)_frame * Mp4AudioFormat.FrameSamples)
                        * 10_000_000 / _clip.SampleRate;
                    _decoder.Decode(_clip.Frames[_frame], ptsTicks, _pcm);
                    _frame++;
                    if (_pcm.Count % _clip.Channels != 0) throw new InvalidDataException("Декодер вернул неполный звуковой кадр");
                    continue;
                }
                int have = Math.Min(last - first, (_pcm.Count - _sample) / _clip.Channels);
                for (int i = 0; i < have; i++)
                {
                    float left = _pcm[_sample++] * gain;
                    float right = _clip.Channels == 1 ? left : _pcm[_sample++] * gain;
                    block[(first + i) * 2] += left;
                    block[(first + i) * 2 + 1] += right;
                }
                _timelineSample += have;
                first += have;
            }
        }

        public void Dispose() => _decoder.Dispose();
    }

    /// <summary>
    /// Декодировать AAC-дорожку в 16-битный WAV от нуля шкалы фильма: стартовая пауза
    /// (<see cref="Mp4Trim.AacClip.StartSeconds"/> &gt; 0) и разрывы между кадрами
    /// (<see cref="Mp4Trim.AacClip.SampleOffsets"/>) заполняются тишиной.
    /// </summary>
    internal static void WriteGapFilledWav(Mp4Trim.AacClip clip, string wavPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int rate = clip.SampleRate;
        int channels = clip.Channels;
        int bytesPerSampleFrame = channels * 2;
        long offsetSamples = (long)Math.Round(clip.StartSeconds * rate);

        using var stream = new FileStream(wavPath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(0); // заглушка размера файла
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(rate);
        writer.Write(rate * bytesPerSampleFrame);
        writer.Write((short)bytesPerSampleFrame);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(0); // заглушка размера данных

        byte[] zeroBuf = new byte[16384];
        void WriteSilence(long sampleFrames)
        {
            long bytesLeft = sampleFrames * bytesPerSampleFrame;
            while (bytesLeft > 0)
            {
                ct.ThrowIfCancellationRequested();
                int chunk = (int)Math.Min(zeroBuf.Length, bytesLeft);
                stream.Write(zeroBuf, 0, chunk);
                bytesLeft -= chunk;
            }
        }

        long movieSample = 0;
        if (offsetSamples > 0)
        {
            WriteSilence(offsetSamples);
            movieSample = offsetSamples;
        }
        long skipSamples = offsetSamples < 0 ? -offsetSamples : 0;

        using var decoder = new AacDecoder(rate, channels, clip.Config);
        var pcm = new List<float>(Mp4AudioFormat.FrameSamples * channels * 2);
        byte[] pcmBytes = new byte[Mp4AudioFormat.FrameSamples * channels * 4];
        for (int f = 0; f < clip.Frames.Count; f++)
        {
            ct.ThrowIfCancellationRequested();
            if (clip.SampleOffsets is { } offsets)
            {
                long targetSample = offsetSamples + offsets[f];
                if (targetSample > movieSample)
                {
                    long gap = targetSample - movieSample;
                    if (skipSamples > 0)
                    {
                        long eaten = Math.Min(skipSamples, gap);
                        skipSamples -= eaten;
                        gap -= eaten;
                    }
                    if (gap > 0)
                    {
                        WriteSilence(gap);
                        movieSample += gap;
                    }
                }
            }
            pcm.Clear();
            long ptsTicks = (clip.SampleOffsets is { } off ? off[f] : (long)f * Mp4AudioFormat.FrameSamples)
                * 10_000_000 / rate;
            decoder.Decode(clip.Frames[f], ptsTicks, pcm);
            int decodedFrames = pcm.Count / channels;
            int startFrame = 0;
            if (skipSamples > 0)
            {
                int eaten = (int)Math.Min(skipSamples, decodedFrames);
                skipSamples -= eaten;
                startFrame = eaten;
            }
            int keepFrames = decodedFrames - startFrame;
            if (keepFrames <= 0) continue;
            int needBytes = keepFrames * bytesPerSampleFrame;
            if (pcmBytes.Length < needBytes) pcmBytes = new byte[needBytes];
            int outPos = 0;
            for (int i = startFrame * channels; i < decodedFrames * channels; i++)
            {
                float clamped = Math.Clamp(pcm[i], -1f, 1f);
                short sample = (short)Math.Round(clamped * short.MaxValue);
                pcmBytes[outPos++] = (byte)(sample & 0xFF);
                pcmBytes[outPos++] = (byte)((sample >> 8) & 0xFF);
            }
            stream.Write(pcmBytes, 0, needBytes);
            movieSample += keepFrames;
        }

        long totalLen = stream.Length;
        stream.Position = 4;
        writer.Write((uint)(totalLen - 8));
        stream.Position = 40;
        writer.Write((uint)(totalLen - 44));
        stream.Flush();
    }
}
