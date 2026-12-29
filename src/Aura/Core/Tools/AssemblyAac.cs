using Aura.Core.Audio;
using Aura.Core.Saving.Mp4;

namespace Aura.Core.Tools;

/// <summary>Один кодер на весь монтаж. На стыках режем PCM с точностью до отсчёта.</summary>
internal static class AssemblyAac
{
    public static Mp4Trim.AacClip Join(IEnumerable<(Mp4Trim.AacClip? Clip, double EndSeconds)> parts,
        CancellationToken ct)
    {
        const int rate = AacEncoder.SampleRate, block = AacEncoder.FrameSamples;
        using var encoder = new AacEncoder(2, AudioMixerEngine.GameBitrate);
        var frames = new List<byte[]>();
        encoder.FrameReady += (data, _) => frames.Add(data.ToArray());
        var pcm = new List<float>(block * 2);
        var stereo = new float[block * 2];
        var silence = new float[block * 2];
        long cursor = 0;

        void Write(float[] data, int count)
        {
            ct.ThrowIfCancellationRequested();
            encoder.Encode(data, count, cursor * TimeSpan.TicksPerSecond / rate);
            cursor += count;
        }

        void PadTo(long end)
        {
            while (cursor < end) Write(silence, (int)Math.Min(end - cursor, block));
        }

        foreach (var (clip, endSeconds) in parts)
        {
            ct.ThrowIfCancellationRequested();
            long end = checked((long)Math.Round(endSeconds * rate));
            if (clip is not null)
            {
                if (clip.SampleRate != rate || clip.Channels is < 1 or > 2)
                    throw new NotSupportedException("Для склейки звука нужен AAC 48 кГц, моно или стерео.");
                long origin = cursor + checked((long)Math.Round(clip.StartSeconds * rate));
                using var decoder = new AacDecoder(rate, clip.Channels, clip.Config);
                int decoded = 0;
                for (int i = 0; i <= clip.Frames.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    pcm.Clear();
                    if (i == clip.Frames.Count) decoder.Complete(pcm);
                    else decoder.Decode(clip.Frames[i], (long)i * block * TimeSpan.TicksPerSecond / rate, pcm);
                    if (pcm.Count % (clip.Channels * block) != 0)
                        throw new NotSupportedException("Декодер вернул нестандартную длину кадра AAC.");
                    for (int p = 0; p < pcm.Count; p += block * clip.Channels, decoded++)
                    {
                        if (decoded >= clip.Frames.Count) throw new InvalidDataException("Лишний кадр AAC.");
                        long start = origin + (clip.SampleOffsets?[decoded] ?? (long)decoded * block);
                        PadTo(Math.Min(start, end));
                        if (cursor >= end || cursor >= start + block) continue;
                        int skip = (int)(cursor - start);
                        int count = (int)Math.Min(block - skip, end - cursor);
                        for (int s = 0; s < count; s++)
                        {
                            int src = p + (skip + s) * clip.Channels;
                            stereo[2 * s] = pcm[src];
                            stereo[2 * s + 1] = pcm[src + clip.Channels - 1];
                        }
                        Write(stereo, count);
                    }
                }
                if (decoded != clip.Frames.Count) throw new InvalidDataException("Декодирован не весь фрагмент AAC.");
            }
            PadTo(end);
        }

        int expected = checked((int)((cursor + block - 1) / block));
        PadTo((long)expected * block);
        encoder.Complete();
        if (frames.Count < expected) throw new InvalidDataException("Кодер не выдал весь звук монтажа.");
        if (frames.Count > expected) frames.RemoveRange(expected, frames.Count - expected);
        return new Mp4Trim.AacClip(rate, 2, encoder.AudioSpecificConfig, encoder.Bitrate, frames, 0);
    }
}
