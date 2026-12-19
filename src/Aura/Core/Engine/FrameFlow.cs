using Aura.Core.Capture;

namespace Aura.Core.Engine;

/// <summary>
/// Накопительные счётчики одной сессии. Получено − принято включает штатное
/// прореживание, например 144 → 60 Гц. Нет слота энкодера уже входит в Dropped.
/// Эти значения нельзя суммировать для оценки потерь в конечном файле.
/// </summary>
internal readonly record struct FrameFlow(
    long Generation, long Received, long Accepted, long Encoded, long Dropped, long Duplicated,
    long BrokerNoSlot, long Saturated, long SameSlot, long Late, long EncoderNoSlot, CaptureActivity Activity = default)
{
    public FrameFlow? Since(FrameFlow previous)
    {
        if (Generation != previous.Generation) return null;
        var delta = new FrameFlow(Generation,
            Received - previous.Received, Accepted - previous.Accepted, Encoded - previous.Encoded,
            Dropped - previous.Dropped, Duplicated - previous.Duplicated,
            BrokerNoSlot - previous.BrokerNoSlot, Saturated - previous.Saturated,
            SameSlot - previous.SameSlot, Late - previous.Late, EncoderNoSlot - previous.EncoderNoSlot,
            Activity.Since(previous.Activity));
        if (delta.Received < 0 || delta.Accepted < 0 || delta.Encoded < 0 || delta.Dropped < 0 ||
            delta.Duplicated < 0 || delta.BrokerNoSlot < 0 || delta.Saturated < 0 ||
            delta.SameSlot < 0 || delta.Late < 0 || delta.EncoderNoSlot < 0) return null;
        return delta;
    }

    public bool CapturePressure => BrokerNoSlot > 0 || Saturated > 0 || Activity.HostNoSlot > 0;
    public bool EncoderPressure => Dropped > 0 || Late > 0 || EncoderNoSlot > 0;
    public string CaptureNote => BrokerNoSlot > 0 ? $"нет слота захвата {BrokerNoSlot}"
        : Activity.HostNoSlot > 0 ? $"нет слота DDA {Activity.HostNoSlot}"
        : Saturated > 0 ? $"очередь занята {Saturated}" : $"получено {Received}";
    public string EncoderNote => Dropped > 0 ? $"потери {Dropped}" : Late > 0 ? $"опоздали {Late}"
        : EncoderNoSlot > 0 ? $"нет слота {EncoderNoSlot}" : Duplicated > 0 ? $"повторов {Duplicated}" : "потерь в очереди нет";
    public string Details => $"За интервал получено {Received}, принято {Accepted}, закодировано {Encoded}.\n" +
        (Activity.Details is { Length: > 0 } details ? details + "\n" : "") +
        $"Нет слота захвата {BrokerNoSlot}, до конвертации пропущено при полной очереди {Saturated}.\n" +
        $"Потери кодировщика {Dropped}, из них без текстуры {EncoderNoSlot}. Опоздали {Late}.\n" +
        $"Тот же временной слот {SameSlot}, добавлено повторов {Duplicated}. Повторы возможны и на статичном экране.";
}
