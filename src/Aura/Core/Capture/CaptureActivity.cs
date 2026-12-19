namespace Aura.Core.Capture;

/// <summary>
/// Разные единицы измерения. WGC заменяет старую поверхность новой.
/// У DXGI AccumulatedFrames — несколько обновлений в одной выдаче или
/// ноль при движении курсора. Это не число потерянных кадров файла.
/// У изолированного DDA отдельно известны отказы из-за занятого кольца.
/// </summary>
internal readonly record struct CaptureActivity(
    long? Superseded = null, long? AdditionalUpdates = null, long? PointerOnly = null, long? HostNoSlot = null)
{
    public CaptureActivity Since(CaptureActivity previous)
    {
        static long? Delta(long? current, long? start) =>
            current is long end && start is long begin && end >= begin ? end - begin : null;
        return new(Delta(Superseded, previous.Superseded), Delta(AdditionalUpdates, previous.AdditionalUpdates),
            Delta(PointerOnly, previous.PointerOnly), Delta(HostNoSlot, previous.HostNoSlot));
    }

    public string Details => this switch
    {
        { Superseded: long count } => $"WGC заменил новым кадром {count} устаревших.",
        { AdditionalUpdates: long updates, PointerOnly: long cursor } =>
            $"DDA объединил {updates} дополнительных обновлений, только курсор {cursor}.",
        { HostNoSlot: long lost } => $"Нет слота в кольце хоста DDA {lost}.",
        _ => ""
    };
}

internal sealed class DdaUpdateCounters
{
    private long _additional, _pointerOnly;

    public void Observe(uint accumulated)
    {
        if (accumulated == 0) Interlocked.Increment(ref _pointerOnly);
        else if (accumulated > 1) Interlocked.Add(ref _additional, accumulated - 1L);
    }

    public CaptureActivity Snapshot => new(AdditionalUpdates: Interlocked.Read(ref _additional),
                                           PointerOnly: Interlocked.Read(ref _pointerOnly));

    public void Reset()
    {
        Interlocked.Exchange(ref _additional, 0);
        Interlocked.Exchange(ref _pointerOnly, 0);
    }
}
