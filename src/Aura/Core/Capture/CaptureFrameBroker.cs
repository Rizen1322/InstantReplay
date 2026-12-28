using System.Diagnostics;

namespace Aura.Core.Capture;

internal sealed class CaptureFrameBroker<TSlot> : IDisposable where TSlot : class
{
    private const int Capacity = 3;

    private readonly object _gate = new();
    private readonly Action<TSlot> _disposeSlot;
    private readonly SlotEntry[] _slots;
    private long _generation;
    private long _nextToken;
    private long _nextReadySequence;
    private long _framesPublished;
    private long _framesDroppedNoSlot;
    private long _latestTimestamp;
    private bool _disposed;

    public CaptureFrameBroker(Func<TSlot> createSlot, Action<TSlot> disposeSlot)
    {
        ArgumentNullException.ThrowIfNull(createSlot);
        ArgumentNullException.ThrowIfNull(disposeSlot);

        _disposeSlot = disposeSlot;
        _slots = new SlotEntry[Capacity];
        int created = 0;
        try
        {
            for (; created < Capacity; created++)
                _slots[created] = new SlotEntry(createSlot());
        }
        catch
        {
            for (int i = 0; i < created; i++)
                disposeSlot(_slots[i].Slot);
            throw;
        }
    }

    public long FramesPublished
    {
        get { lock (_gate) return _framesPublished; }
    }

    public long FramesDroppedNoSlot
    {
        get { lock (_gate) return _framesDroppedNoSlot; }
    }

    public long LatestTimestamp
    {
        get { lock (_gate) return _latestTimestamp; }
    }

    public long Generation
    {
        get { lock (_gate) return _generation; }
    }

    public void Reset(long generation)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _generation = generation;
            _latestTimestamp = 0;

            foreach (SlotEntry slot in _slots)
            {
                if (slot.State == SlotState.Ready)
                    slot.State = SlotState.Free;
            }

            Monitor.PulseAll(_gate);
        }
    }

    public bool Publish(long generation, long timestamp, Action<TSlot> write)
    {
        ArgumentNullException.ThrowIfNull(write);

        int index;
        long token;
        TSlot slotValue;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (generation != _generation)
                return false;

            index = FindWritableSlot();
            if (index < 0)
            {
                _framesDroppedNoSlot++;
                return false;
            }

            SlotEntry slot = _slots[index];
            token = ++_nextToken;
            slot.State = SlotState.Writing;
            slot.Generation = generation;
            slot.Timestamp = timestamp;
            slot.Token = token;
            slotValue = slot.Slot;
        }

        try
        {
            write(slotValue);
        }
        catch
        {
            TSlot? dispose = RollBackWrite(index, generation, token);
            if (dispose is not null) _disposeSlot(dispose);
            throw;
        }

        TSlot? disposeAfterWrite = null;
        bool published = false;
        lock (_gate)
        {
            SlotEntry slot = _slots[index];
            if (slot.State == SlotState.Writing &&
                slot.Generation == generation &&
                slot.Token == token)
            {
                if (!_disposed && generation == _generation)
                {
                    slot.State = SlotState.Ready;
                    slot.ReadySequence = ++_nextReadySequence;
                    _framesPublished++;
                    _latestTimestamp = timestamp;
                    published = true;
                    Monitor.PulseAll(_gate);
                }
                else
                {
                    slot.State = SlotState.Free;
                    disposeAfterWrite = TakeSlotForDisposalIfNeeded(slot);
                }
            }
        }

        if (disposeAfterWrite is not null) _disposeSlot(disposeAfterWrite);
        return published;
    }

    public bool TryLeaseLatest(long generation, out CaptureFrameLease<TSlot>? lease, bool newestOnly = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (generation != _generation)
            {
                lease = null;
                return false;
            }

            return TryLeaseLocked(generation, newestOnly ? _nextReadySequence - 1 : long.MinValue, out lease);
        }
    }

    /// <summary>
    /// Ждёт кадр, опубликованный уже после начала запроса. Если экран статичен и
    /// новый кадр за отведённое время не пришёл, безопасно возвращает последний
    /// готовый кадр вместо ошибки скриншота.
    /// </summary>
    /// <param name="notBefore">
    /// Новым считается только кадр, СНЯТЫЙ не раньше этой метки. Порядка публикации
    /// мало: после того как система заморозила процесс на несколько секунд, WGC
    /// отдаёт кадры, скопившиеся в пуле с начала заморозки, и скриншот выходил
    /// на эти секунды раньше нажатия.
    /// </param>
    public bool TryLeaseFreshest(
        long generation,
        TimeSpan waitForNewFrame,
        out CaptureFrameLease<TSlot>? lease,
        out bool receivedNewFrame,
        long notBefore = long.MinValue)
    {
        if (waitForNewFrame < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(waitForNewFrame));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lease = null;
            receivedNewFrame = false;
            if (generation != _generation)
                return false;

            long baselineSequence = _nextReadySequence;
            long started = Stopwatch.GetTimestamp();

            while (true)
            {
                if (_disposed || generation != _generation)
                    return false;

                if (TryLeaseLocked(generation, baselineSequence, out lease, notBefore))
                {
                    receivedNewFrame = true;
                    return true;
                }

                TimeSpan remaining = waitForNewFrame - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    return TryLeaseLocked(generation, long.MinValue, out lease);

                Monitor.Wait(_gate, remaining);
            }
        }
    }

    private bool TryLeaseLocked(
        long generation,
        long minimumExclusiveReadySequence,
        out CaptureFrameLease<TSlot>? lease,
        long notBefore = long.MinValue)
    {
        lease = null;

            int index = -1;
            long newestSequence = long.MinValue;
            for (int i = 0; i < _slots.Length; i++)
            {
                SlotEntry candidate = _slots[i];
                if (candidate.State == SlotState.Ready &&
                    candidate.Generation == generation &&
                    candidate.ReadySequence > minimumExclusiveReadySequence &&
                    candidate.Timestamp >= notBefore &&
                    candidate.ReadySequence > newestSequence)
                {
                    index = i;
                    newestSequence = candidate.ReadySequence;
                }
            }

            if (index < 0)
                return false;

            SlotEntry slot = _slots[index];
            long leaseToken = ++_nextToken;
            slot.State = SlotState.Reading;
            slot.Token = leaseToken;
            lease = new CaptureFrameLease<TSlot>(
                this, index, generation, leaseToken, slot.Slot, slot.Timestamp);
            return true;
    }

    public void Dispose()
    {
        List<TSlot>? dispose = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Monitor.PulseAll(_gate);

            foreach (SlotEntry slot in _slots)
            {
                if (slot.State is SlotState.Writing or SlotState.Reading)
                    continue;

                TSlot? value = TakeSlotForDisposalIfNeeded(slot);
                if (value is not null)
                    (dispose ??= []).Add(value);
            }
        }

        if (dispose is null) return;
        foreach (TSlot slot in dispose) _disposeSlot(slot);
    }

    internal void ReturnLease(int index, long generation, long leaseToken)
    {
        TSlot? dispose = null;
        lock (_gate)
        {
            if ((uint)index >= (uint)_slots.Length)
                return;

            SlotEntry slot = _slots[index];
            if (slot.State != SlotState.Reading ||
                slot.Generation != generation ||
                slot.Token != leaseToken)
            {
                return;
            }

            // При неподвижном рабочем столе WGC может больше не публиковать кадры.
            // Сохраняем последний чистый фон для новых слоёв, пока не придёт следующий.
            // Ready по-прежнему доступен для перезаписи, отдельной копии в VRAM нет.
            slot.State = !_disposed && generation == _generation && slot.ReadySequence == _nextReadySequence
                ? SlotState.Ready : SlotState.Free;
            dispose = TakeSlotForDisposalIfNeeded(slot);
        }

        if (dispose is not null) _disposeSlot(dispose);
    }

    private int FindWritableSlot()
    {
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].State == SlotState.Free)
                return i;
        }

        int oldestIndex = -1;
        long oldestSequence = long.MaxValue;
        for (int i = 0; i < _slots.Length; i++)
        {
            SlotEntry candidate = _slots[i];
            if (candidate.State == SlotState.Ready && candidate.ReadySequence < oldestSequence)
            {
                oldestIndex = i;
                oldestSequence = candidate.ReadySequence;
            }
        }
        return oldestIndex;
    }

    private TSlot? RollBackWrite(int index, long generation, long token)
    {
        lock (_gate)
        {
            SlotEntry slot = _slots[index];
            if (slot.State != SlotState.Writing ||
                slot.Generation != generation ||
                slot.Token != token)
            {
                return null;
            }

            slot.State = SlotState.Free;
            return TakeSlotForDisposalIfNeeded(slot);
        }
    }

    private TSlot? TakeSlotForDisposalIfNeeded(SlotEntry slot)
    {
        if (!_disposed || slot.Disposed)
            return null;

        slot.Disposed = true;
        return slot.Slot;
    }

    private enum SlotState
    {
        Free,
        Writing,
        Ready,
        Reading
    }

    private sealed class SlotEntry(TSlot slot)
    {
        public TSlot Slot { get; } = slot;
        public SlotState State { get; set; }
        public long Generation { get; set; }
        public long Timestamp { get; set; }
        public long Token { get; set; }
        public long ReadySequence { get; set; }
        public bool Disposed { get; set; }
    }
}

internal sealed class CaptureFrameLease<TSlot> : IDisposable where TSlot : class
{
    private CaptureFrameBroker<TSlot>? _owner;
    private readonly int _slotIndex;
    private readonly long _leaseToken;

    internal CaptureFrameLease(
        CaptureFrameBroker<TSlot> owner,
        int slotIndex,
        long generation,
        long leaseToken,
        TSlot slot,
        long timestamp)
    {
        _owner = owner;
        _slotIndex = slotIndex;
        _leaseToken = leaseToken;
        Generation = generation;
        Slot = slot;
        Timestamp = timestamp;
    }

    public TSlot Slot { get; }
    public long Timestamp { get; }
    public long Generation { get; }

    public void Dispose()
    {
        CaptureFrameBroker<TSlot>? owner = Interlocked.Exchange(ref _owner, null);
        owner?.ReturnLease(_slotIndex, Generation, _leaseToken);
    }
}
