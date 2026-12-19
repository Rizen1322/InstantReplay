using Aura.Core.Buffering;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Ровно 60 секунд по времени показа независимо от скорости подачи и хвоста при
/// закрытии. DTS проверяются в порядке получения. PTS с B-кадрами могут вернуться
/// назад. Покрытие временных слотов не доказывает смену картинки в самом клипе.
/// </summary>
internal sealed class EncodeFileWindow
{
    private const int Fps = EncodeFileInput.Fps, Slots = EncodeFileInput.ExpectedFrames;
    private readonly bool[] _seen = new bool[Slots];
    private readonly long[] _buckets = new long[6];
    private int _frames, _distinct, _keys, _reordered, _badDts, _ptsBeforeDts;
    private long _bytes, _lastPts, _lastDts, _largestFrame;

    public void Add(EncodedFrame frame, long startTicks)
    {
        long offset = frame.PtsTicks - startTicks;
        // Ближайший слот. Начало движения могло прийти между метками сетки CFR.
        if (offset < -TimeSpan.TicksPerSecond / (2 * Fps) || offset >= TimeSpan.TicksPerMinute) return;
        int slot = (int)((offset * Fps + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond);
        if (slot >= Slots) return;
        if (!_seen[slot]) { _distinct++; _seen[slot] = true; }
        if (_frames != 0)
        {
            if (frame.PtsTicks < _lastPts) _reordered++;
            if (frame.Dts <= _lastDts) _badDts++;
        }
        if (frame.PtsTicks < frame.Dts) _ptsBeforeDts++;
        if (frame.IsKeyframe) _keys++;
        _frames++;
        _lastPts = frame.PtsTicks;
        _lastDts = frame.Dts;
        _bytes += frame.Length;
        _largestFrame = Math.Max(_largestFrame, frame.Length);
        _buckets[slot / (Fps * 10)] += frame.Length;
    }

    internal sealed record Summary(int Packets, int MissingSlots, int ExtraPacketsInSlot, int LongestMissingSlots,
        int NonIncreasingDts, int PtsBeforeDts, int ReorderedPts, int Keyframes, long Bytes, long LargestPacketBytes,
        double Mbps, double[] MbpsPerTenSeconds);

    public Summary Finish()
    {
        int run = 0, longest = 0;
        foreach (bool present in _seen)
        {
            run = present ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }
        return new(_frames, Slots - _distinct, _frames - _distinct, longest,
            _badDts, _ptsBeforeDts, _reordered, _keys, _bytes, _largestFrame, _bytes * 8.0 / 60e6,
            _buckets.Select(n => n * 8.0 / 10e6).ToArray());
    }
}
