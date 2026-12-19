using Aura.Core.Saving.Mp4;
using Aura.Core.Settings;

namespace Aura.Core.Encoding;

/// <summary>
/// Снимок открытой сессии. Из Config берём только поля, которые прослойка
/// передаёт в NVENC без замены даже на второй попытке. Глубина, AQ, проходы,
/// B-кадры и очередь берутся из Applied после согласования с устройством.
/// Фактический профиль битового потока проверяется при разборе клипа.
/// </summary>
internal sealed record EncoderSessionInfo(
    string Backend, string Adapter, string Codec, int Bits, string Profile,
    int Width, int Height, int Fps, string RequestedMode, long RequestedBps, string RateControl,
    uint? MftRateMode, EncoderSessionInfo.NvencParameters? Nvenc)
{
    // Профиль из заголовка потока, отдельно от запрошенного GUID профиля.
    // Заголовок может ещё не быть готов, в этом случае его не угадываем.
    public string? SpsProfile { get; init; }

    internal EncoderSessionInfo WithSequenceHeader(byte[]? header)
    {
        if (header is not { Length: > 0 } || Codec is not ("H264" or "HEVC")) return this;
        var format = Codec == "H264" ? Mp4VideoCodec.H264 : Mp4VideoCodec.Hevc;
        var sps = NalUnits.ExtractParameterSets(format, header).Sps.FirstOrDefault();
        if (sps is not { Length: >= 4 }) return this;
        // AVC profile_idc идёт сразу за NAL-заголовком. В HEVC после
        // двух байт заголовка и одного байта SPS начинается profile_tier_level.
        string? profile = format == Mp4VideoCodec.H264
            ? sps[1] switch { 66 => "Baseline", 77 => "Main", 100 => "High", _ => null }
            : (sps[3] >> 6, sps[3] & 31) switch { (0, 1) => "Main", (0, 2) => "Main10", _ => null };
        return this with { SpsProfile = profile };
    }

    internal sealed record NvencParameters(
        int Preset, string Tuning, int Gop, int AverageBps, int MaxBps, int VbvBits, double? TargetQuality,
        int BFrames, bool BFrameRef, int Lookahead, int Multipass, bool SpatialAq, bool TemporalAq,
        int Buffers, int AcceptedChanges = 0, int RejectedChanges = 0);

    internal static EncoderSessionInfo Direct(NvencSession.Config c, NvencSession.Applied applied,
                                                BitrateMode requested, bool host, string adapter)
    {
        bool cq = c.RateMode == 1;
        bool ten = applied.TenBit == 1;
        return new(host ? "NVENC-host" : "NVENC", adapter,
            c.Codec switch { 1 => "HEVC", 2 => "AV1", _ => "H264" }, ten ? 10 : 8,
            c.Codec == 1 ? (ten ? "Main10" : "Main") : "preset",
            c.Width, c.Height, c.Fps, requested.ToString(), c.Bitrate, cq ? "VBR-CQ" : "CBR", null,
            new NvencParameters(c.Preset, "HQ", c.GopLength, cq ? 0 : c.Bitrate,
                cq ? c.MaxBitrate : c.Bitrate, c.VbvBuffer, cq ? c.TargetQuality / 256.0 : null,
                applied.BFrames, applied.BFrameRef != 0, applied.Lookahead, applied.Multipass,
                applied.SpatialAq != 0, applied.TemporalAq != 0, applied.BufferCount));
    }

    internal static EncoderSessionInfo Windows(VideoCodec codec, bool tenBit, int width, int height, int fps,
                                                BitrateMode requested, long bitrate, uint? readback, string adapter) =>
        new("MFT", adapter, codec.ToString(), tenBit ? 10 : 8,
            codec == VideoCodec.H264 ? "High" : tenBit ? "Main10" : "Main",
            width, height, fps, requested.ToString(), bitrate,
            readback switch { 0 => "CBR", null => "RC ?", _ => $"RC {readback}" }, readback, null);

    internal EncoderSessionInfo AfterReconfigure(int multipass, bool aq, int status)
    {
        if (Nvenc is not { } n) return this;
        // Запрос регулятора нагрузки мог быть отклонён драйвером.
        return this with { Nvenc = status == 0
            ? n with { Multipass = multipass, SpatialAq = aq, AcceptedChanges = n.AcceptedChanges + 1 }
            : n with { RejectedChanges = n.RejectedChanges + 1 } };
    }

    internal string Label => $"{Backend} · {Codec} {Bits} бит · {RateControl}" +
                             (Nvenc is { } n ? $" · P{n.Preset}" : "");

    // Видеокарта в списке WMI может отличаться от устройства захвата.
    // Чужую версию драйвера и память процесса к активной сессии не привязываем.
    internal bool MatchesAdapter(string? name) => !string.IsNullOrWhiteSpace(Adapter) &&
        string.Equals(Adapter.Trim(), name?.Trim(), StringComparison.OrdinalIgnoreCase);

    internal string LabelFor(string? name, string driver) => MatchesAdapter(name)
        ? (driver.Length > 0 ? $"Драйвер {driver}. " : "") + Label
        : (string.IsNullOrWhiteSpace(Adapter) ? "Адаптер неизвестен" : $"Захват на {Adapter}") + " · " + Label;

    // Номинальный объём одной плотно упакованной текстуры, без выравнивания,
    // отдельных поверхностей D3D и внутренних буферов драйвера.
    internal long PackedTextureBytes => (long)Width * Height * 3 / (Bits == 10 ? 1 : 2);

    internal string Details =>
        $"{Label} · {Width}×{Height}@{Fps} · {Adapter}\n" +
        $"Выбрано {RequestedMode}, {RequestedBps / 1_000_000.0:0.##} Мбит/с. " +
        (Nvenc is { } n
            ? (SpsProfile is { } actual ? $"Профиль по SPS {actual}, " :
               Profile == "preset" ? "Профиль не прочитан, " : $"Выбран профиль {Profile}, ") +
              $"{n.Tuning}, B {n.BFrames}, lookahead {n.Lookahead}, " +
              $"проходы {(n.Multipass == 0 ? "1" : n.Multipass == 1 ? "2 (¼)" : "2 (полный)")}, " +
              $"AQ {(n.SpatialAq ? "вкл" : "выкл")}/{(n.TemporalAq ? "вкл" : "выкл")}. " +
              (n.TargetQuality is { } q ? $"CQ {q:F2}, до {n.MaxBps / 1_000_000.0:0.##} Мбит/с." : "")
            : MftRateMode is null ? "Кодировщик Windows не подтвердил режим битрейта."
            : "Используется кодировщик Windows.");
}
