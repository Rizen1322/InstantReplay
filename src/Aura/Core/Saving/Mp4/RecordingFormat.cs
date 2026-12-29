namespace Aura.Core.Saving.Mp4;

/// <summary>
/// Параметры одной части записи. Писатель может открыть файл уже после
/// перезапуска энкодера. С этого момента ему не нужны поля движка.
/// </summary>
internal sealed class RecordingFormat(Mp4VideoCodec codec, int width, int height, int fps)
{
    private Mp4VideoFormat? _bound;

    internal Mp4VideoFormat Value => Volatile.Read(ref _bound)
        ?? throw new InvalidOperationException("Не получен первый ключевой кадр записи");

    internal bool Matches(Mp4VideoCodec nextCodec, int nextWidth, int nextHeight, int nextFps) =>
        (codec, width, height, fps) == (nextCodec, nextWidth, nextHeight, nextFps);

    // Один раз на поток. Сравниваем то, что попадёт в avcC/hvcC/av1C,
    // в том числе когда заголовок передан внутри первого кадра.
    internal bool TryBind(ReadOnlySpan<byte> sequenceHeader, ReadOnlySpan<byte> keyframe)
    {
        var format = Mp4VideoFormat.FromBitstream(codec, width, height, sequenceHeader, keyframe)
            with { FrameRate = fps };
        var first = Interlocked.CompareExchange(ref _bound, format, null);
        return first == null || first.DecoderConfig.AsSpan().SequenceEqual(format.DecoderConfig);
    }
}
