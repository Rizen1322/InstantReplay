using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;

namespace Aura.Views;

internal static class SystemMetricsText
{
    internal static string Video(ActiveVideoStream video)
    {
        string codec = video.Codec == VideoCodec.H264 ? "H.264" : video.Codec.ToString();
        string bits = video.TenBit ? Loc.Text("10 бит", "10-bit") : Loc.Text("8 бит", "8-bit");
        string source = video.TenBit ? "P010" : "NV12";
        string encoder = video.DirectNvenc
            ? video.EncoderHostPid.HasValue ? Loc.Text("NVENC, отдельный процесс", "NVENC host") : "NVENC · Aura"
            : $"MFT · {video.EncoderName}";
        string rate = video.RateControl ?? Loc.Text("режим битрейта не подтверждён", "rate control unconfirmed");
        return $"{encoder} · {codec} · {bits} ({source}) · {rate} · {video.Width}×{video.Height} @ {video.Fps}";
    }

    internal static string Storage(ReplayStorageUsage buffer)
    {
        if (!buffer.Enabled) return Loc.Text("Запись без повтора", "Recording without replay");
        string type = buffer.OnDisk ? Loc.Text("диск", "disk") : Loc.Text("ОЗУ", "RAM");
        int seconds = (int)buffer.Duration.TotalSeconds;
        string capacity = ByteSize.Format(buffer.VideoCapacity);
        return $"{type} · {seconds / 60}:{seconds % 60:00} · {Loc.Text("из", "of")} {capacity}";
    }

    internal static string BufferDetails(ReplayStorageUsage buffer)
    {
        if (!buffer.Enabled) return "";
        string audio = ByteSize.Format(buffer.AudioBytes);
        return Loc.English
            ? $"Replay audio {audio} · Video ring drops {buffer.Dropped}, overflows {buffer.Overflows}, awaiting keyframe {buffer.AwaitingKeyframe}, warmup {buffer.Warmup}, lost {buffer.Lost.TotalSeconds:F2} s"
            : $"Звук повтора {audio} · Видео в кольце — пропущено {buffer.Dropped}, переполнений {buffer.Overflows}, ожидание ключевого кадра {buffer.AwaitingKeyframe}, прогрев {buffer.Warmup}, потеряно {buffer.Lost.TotalSeconds:F2} с";
    }

    internal static string PipelineDetails(ActiveVideoStream video, long queueDropped) => Loc.English
        ? $"This pipeline · Queue drops {queueDropped}, MFT rejections {video.MftRejections}, late {video.Late}, no texture {video.NoTexture}, capture slots busy {video.BrokerBusy}, deferred before conversion {video.Deferred} ({video.DeferralAttempts} attempts)"
        : $"За сеанс захвата · Отказы очереди {queueDropped}, отказы MFT {video.MftRejections}, опоздания {video.Late}, нет текстуры {video.NoTexture}, заняты слоты захвата {video.BrokerBusy}, отложено до преобразования {video.Deferred} (попыток {video.DeferralAttempts})";
}
