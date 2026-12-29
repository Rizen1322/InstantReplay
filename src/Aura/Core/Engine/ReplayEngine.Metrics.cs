using Aura.Core.Capture;
using Aura.Core.Settings;

namespace Aura.Core.Engine;

internal readonly record struct ActiveVideoStream(
    long Generation, string? Adapter, long? AdapterLuid, string EncoderName, bool DirectNvenc,
    VideoCodec Codec, bool TenBit, string? RateControl, int Width, int Height, int Fps,
    int? EncoderHostPid, int? CaptureHostPid,
    long Late, long Deferred, long DeferralAttempts, long NoTexture, long BrokerBusy, long MftRejections = 0,
    string? CaptureAdapter = null);

internal readonly record struct ReplayStorageUsage(
    bool Enabled, bool OnDisk, long VideoBytes, long VideoCapacity, long AudioBytes,
    TimeSpan Duration, long Dropped, long Overflows, long AwaitingKeyframe, long Warmup, TimeSpan Lost);

public sealed partial class ReplayEngine
{
    // Только подтверждённые параметры работающего сеанса. Чтение UI не открывает
    // устройство D3D и не делает синхронных запросов к драйверу/процессу NVENC.
    internal ActiveVideoStream? CurrentVideo
    {
        get
        {
            var pipeline = _pipeline;
            if (!_pipelineOpen || _state is not (EngineState.Running or EngineState.Saving) ||
                pipeline.Encoder is not { } encoder) return null;
            var video = new ActiveVideoStream(
                pipeline.Id, pipeline.EncoderAdapter?.Name, pipeline.EncoderAdapter?.Luid,
                encoder.EncoderName, encoder.DirectNvenc, encoder.ActiveCodec, encoder.TenBit,
                encoder.AppliedRateControl, encoder.Width, encoder.Height, encoder.Fps, encoder.HostProcessId,
                pipeline.Capture switch
                {
                    RemoteDesktopDuplicationSource remote => remote.HostProcessId,
                    MinecraftGameCaptureSource game => game.HostProcessId,
                    _ => null
                },
                Interlocked.Read(ref encoder.FramesDroppedLate),
                Interlocked.Read(ref encoder.FramesDeferredBeforeConvert),
                Interlocked.Read(ref encoder.FramesSkippedBeforeConvert),
                Interlocked.Read(ref encoder.FramesDroppedNoSlot),
                pipeline.FrameBroker?.FramesDroppedNoSlot ?? 0,
                Interlocked.Read(ref encoder.MftInputRejections), pipeline.CaptureAdapter?.Name);
            return ReferenceEquals(_pipeline, pipeline) && _pipelineOpen ? video : null;
        }
    }

    internal ReplayStorageUsage CurrentStorage => new(ReplayBufferAvailable, ReplayBufferOnDisk,
        BufferedBytes, ReplayBufferCapacityBytes, BufferedAudioBytes, BufferedDuration,
        BufferDroppedFrames, BufferOverflowEvents, BufferWaitingForKeyframeFrames, BufferWarmupFrames, BufferLostDuration);
}
