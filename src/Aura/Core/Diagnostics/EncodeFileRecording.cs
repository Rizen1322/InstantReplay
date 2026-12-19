using Aura.Core.Buffering;
using Aura.Core.Saving;
using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Только файловый тест. Не публикуем статический разгон, если декодер
/// остановился или не вернул все входные кадры.
/// </summary>
internal sealed class EncodeFileRecording : IDisposable
{
    private readonly ManualRecorder _recorder;
    private readonly Func<byte[]?> _getHeader;
    private readonly string _path;
    private byte[]? _header;

    public EncodeFileRecording(string path, VideoCodec codec, int width, int height, int fps, Func<byte[]?> getHeader)
    {
        _path = path;
        _getHeader = getHeader;
        var format = codec == VideoCodec.H264 ? Mp4VideoCodec.H264 : Mp4VideoCodec.Hevc;
        _recorder = new ManualRecorder(path, keyframe =>
            Mp4VideoFormat.FromBitstream(format, width, height, _header ?? [], keyframe) with { FrameRate = fps },
            [], TimeSpan.TicksPerSecond / fps);
    }

    public void OnFrame(EncodedFrame frame)
    {
        // Снимок нужен до передачи кадра писателю. Писатель не обращается
        // к кодировщику, который может к этому времени уже закрыться.
        if (frame.IsKeyframe) _header ??= _getHeader() ?? [];
        _recorder.OnFrame(frame);
    }

    public void Complete()
    {
        _recorder.SealVideo();
        var result = _recorder.Finish();
        if (!result.Ok || result.Error is not null || _recorder.FilePath != _path)
            throw new InvalidDataException(result.Error ?? "Не удалось сохранить проверочный клип без потерь.");
    }

    public void Dispose()
    {
        _recorder.SealVideo();
        _recorder.Discard(); // после Finish ничего не делает
        _recorder.Dispose();
    }
}
