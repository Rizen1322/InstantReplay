using Aura.Core.Logging;

namespace Aura.Core.Buffering;

/// <summary>
/// Кадр из снимка буфера: байты лежат в арене по адресу <see cref="Data"/> и
/// валидны, пока жив <see cref="VideoSnapshot"/>, которому кадр принадлежит.
/// </summary>
public readonly record struct BufferedFrame(
    IntPtr Data, int Length, long PtsTicks, long DurationTicks, bool IsKeyframe, long DtsTicks)
{
    public unsafe ReadOnlySpan<byte> Span => new((void*)Data, Length);
}

/// <summary>
/// Замороженный кусок буфера видео для записи в файл. Держит арену живой: пока
/// снимок не освобождён, адреса его кадров остаются действительными, даже если
/// буфер за это время очистили или перевыделили.
/// </summary>
public sealed class VideoSnapshot : IReadOnlyList<BufferedFrame>, IDisposable
{
    public static VideoSnapshot Empty => new(null, []);

    private ArenaStorage? _storage;
    private readonly BufferedFrame[] _frames;
    private readonly int _firstChunk, _chunks, _wrap;

    internal VideoSnapshot(ArenaStorage? storage, BufferedFrame[] frames)
    {
        _storage = storage;
        _frames = frames;
        if (storage != null)
        {
            storage.AddRef();
            if (storage is NativeArenaStorage native && frames.Length > 0)
            {
                long first = frames[0].Data - native.Base;
                long last = frames[^1].Data - native.Base + frames[^1].Length - 1;
                _wrap = native.ChunkCount;
                if (last < first) last += native.Capacity;
                _firstChunk = (int)(first / ArenaStorage.ChunkBytes);
                _chunks = Math.Min(_wrap, (int)(last / ArenaStorage.ChunkBytes) - _firstChunk + 1);
                native.Pin(_firstChunk, _chunks, _wrap);
            }
        }
        foreach (var frame in frames) TotalBytes += frame.Length;
    }

    public int Count => _frames.Length;

    public BufferedFrame this[int index] => _frames[index];

    public IReadOnlyList<BufferedFrame> Frames => _frames;

    /// <summary>Сумма байт всех кадров.</summary>
    public long TotalBytes { get; }

    internal VideoSnapshot Slice(long from, long throughDts)
    {
        int end = Count;
        while (end > 0 && _frames[end - 1].DtsTicks > throughDts) end--;
        if (end == 0) return Empty;
        int first = 0;
        for (int i = 1; i < end; i++)
            if (_frames[i].IsKeyframe && _frames[i].PtsTicks <= from) first = i;
        return new VideoSnapshot(_storage, _frames[first..end]);
    }

    internal VideoSnapshot After(long dts)
    {
        for (int i = 0; i < Count; i++)
            if (_frames[i].DtsTicks > dts && _frames[i].IsKeyframe)
                return new VideoSnapshot(_storage, _frames[i..]);
        return Empty;
    }

    public void Dispose()
    {
        var storage = Interlocked.Exchange(ref _storage, null);
        if (storage is NativeArenaStorage native) native.Unpin(_firstChunk, _chunks, _wrap);
        storage?.Release();
    }

    public IEnumerator<BufferedFrame> GetEnumerator() => ((IEnumerable<BufferedFrame>)_frames).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Кольцевой буфер сжатого видео.
///
/// УСТРОЙСТВО. Кадры лежат вплотную друг за другом в одном непрерывном диапазоне
/// памяти (<see cref="ArenaStorage"/>), а кольцо записей хранит только смещения.
/// Диапазон — либо оперативная память вне кучи .NET, либо файл на диске,
/// отображённый в память (режим «буфер на диске»). Физическая память выдаётся
/// блоками по мере того, как запись до них доходит, и возвращается системе, когда
/// блок позади кольца опустел: занято ровно столько, сколько нужно под живые кадры.
///
/// Раньше арена была набором byte[] в куче больших объектов, а записи — узлами
/// LinkedList (объект на каждый кадр, до сотни тысяч живых на длинном буфере).
/// Теперь сборщик мусора в буфере не участвует вовсе.
///
/// Грабли из практики: вытеснять надо ПО ВРЕМЕНИ, а не только по объёму,
/// иначе UI показывает "в буфере 5 минут", а реально сохранится меньше.
/// Здесь: держим кадры за (MaxDuration + 1 GOP), при вытеснении режем
/// строго по ключевому кадру, чтобы буфер всегда начинался с keyframe —
/// иначе сохранённый MP4 первые секунды будет "кашей".
/// </summary>
public sealed class ReplayVideoBuffer
{
    private const int ChunkBytes = ArenaStorage.ChunkBytes;
    private readonly Func<long, string?, ArenaStorage> _createStorage;

    public ReplayVideoBuffer() : this(static (capacity, directory) => directory is null
        ? new NativeArenaStorage(capacity, MaximumCapacityBytes)
        : new FileArenaStorage(directory, capacity)) { }

    internal ReplayVideoBuffer(Func<long, string?, ArenaStorage> createStorage) => _createStorage = createStorage;

    /// <summary>
    /// Потолок арены в оперативной памяти. Раньше это были жёсткие 4 ГБ — предел,
    /// выведенный из byte[]. Вне кучи .NET предела по массиву нет, и ограничивает
    /// только разумная доля физической памяти: не больше 40% от установленной,
    /// но и не меньше 2 ГБ, как бы мало памяти ни было.
    /// </summary>
    public static long MaximumCapacityBytes { get; } = ComputeRamCap();

    /// <summary>Потолок арены на диске: 30 минут при 150 Мбит/с помещаются с запасом.</summary>
    public const long MaximumDiskCapacityBytes = 64L << 30;

    private static long ComputeRamCap()
    {
        long physical = 0;
        try { physical = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; }
        catch (Exception ex) { Log.Warn("Buffer", $"Не удалось определить доступную память, применён запасной лимит: {ex.Message}"); }
        if (physical <= 0) return 4L << 30;
        long cap = (long)(physical * 0.4);
        cap = Math.Clamp(cap, 2L << 30, 32L << 30);
        return cap / ChunkBytes * ChunkBytes;
    }

    /// <summary>
    /// Запас сверх заказанной длительности: один GOP плюс страховка вытеснения.
    /// Не приватная: тем же запасом обязано жить кольцо звука, иначе клип начнётся
    /// с тишины — снимок видео стартует с keyframe РАНЬШЕ заказанной границы.
    /// </summary>
    internal const int SlackSeconds = 15;

    /// <summary>
    /// Запас под запись файла. Пока сохраняется клип, его кадры остаются в арене,
    /// а запись продолжается — новым кадрам нужно куда-то ложиться. Раньше это были
    /// постоянные 64 МБ: на 80–150 Мбит/с это всего 3–6 секунд, а под нагрузкой
    /// игры сохранение на HDD идёт дольше. Теперь запас — десять секунд записи на
    /// заданном битрейте, но не меньше 64 МБ.
    /// </summary>
    public static long SaveHeadroomBytes(long bitrateBps) =>
        Math.Max(64L << 20, Math.Max(1, bitrateBps) / 8 * 10);

    private const long KeyframeSafetyTicks = 100_000_000; // 10 сек сверх лимита

    /// <summary>Кадр в арене: смещение, длина и сколько занимает вместе с довеском на стыке кольца.</summary>
    /// <summary>
    /// Время буфера (вытеснение, длительность, точка среза) идёт по времени
    /// ДЕКОДИРОВАНИЯ: оно растёт монотонно и с B-кадрами, когда время показа
    /// скачет вперёд-назад.
    /// </summary>
    private readonly record struct Entry(
        long Offset, int Length, int Total, long PtsTicks, long DtsTicks, long DurationTicks, bool IsKeyframe);

    private readonly object _sync = new();

    // Кольцо записей: массив структур, растёт удвоением. Ни одного объекта на кадр.
    private Entry[] _ring = new Entry[1024];
    private int _ringHead;
    private int _ringCount;

    private ArenaStorage? _storage;
    private ArenaStorage? _migrating;
    private long _capacity;
    private long _tail;   // позиция записи внутри арены, [0, _capacity)
    private long _used;   // занято байт, включая довески на стыке кольца

    // Кадры, отданные снимку: их уже нет в кольце, но их байты в арене трогать
    // нельзя, пока файл не записан. Токен защищает от освобождения чужого снимка.
    private long _reserved;
    private long _reservedStart;
    private long _reservedToken;
    // Перекрывающиеся клипы делят байты одной арены. До возврата последнего
    // токена не вытесняем голову; новая арена не наследует старые токены.
    private readonly Dictionary<long, (long First, long Last)> _sharedTokens = [];
    private long _firstPinnedDts = long.MaxValue;
    private long _generation;
    private long _discardThrough = long.MinValue;
    private long _latestDts = long.MinValue;
    public long? LatestDts
    {
        get
        {
            long latest = Volatile.Read(ref _latestDts);
            return latest == long.MinValue ? null : latest;
        }
    }

    public (long Generation, long LatestDts, long DurationTicks) Timeline
    {
        get { lock (_sync) return (_generation, _latestDts, BufferedDurationTicks); }
    }

    private void PublishEnd()
    {
        long latest = _ringCount == 0 ? long.MinValue : At(_ringCount - 1).DtsTicks;
        Volatile.Write(ref _latestDts, latest <= _discardThrough ? long.MinValue : latest);
    }
    private long _nextToken = 1;

    /// <summary>
    /// Поток кадров прерван: кадр пришлось отбросить, и следующие P-кадры ссылаются
    /// на то, чего в буфере нет. Раньше они всё равно добавлялись, и до следующего
    /// ключевого кадра клип показывал «кашу». Теперь до ключевого кадра не
    /// принимаем ничего, а энкодер просим выдать его немедленно.
    /// </summary>
    private bool _awaitKeyframe;
    private long _lastKeyframeOrRequestDts;

    /// <summary>Блок, в котором голова кольца была при прошлом пересчёте.</summary>
    private int _lastHeadChunk = -1;
    private int _lastTailChunk = -1;
    private int _preparing;

    private bool _warnedNoKeyframes, _warnedInvalidFrame, _warnedNoRoom;
    private long _droppedFrames, _overflowEvents, _waitingFrames, _warmupFrames, _lostDuration;
    private bool _lossInProgress;

    /// <summary>
    /// Просьба энкодеру выдать ключевой кадр. Вызывается после выхода из замка буфера.
    /// </summary>
    public event Action? KeyframeNeeded;

    public long MaxDurationTicks { get; set; }

    /// <summary>Занято байт — столько реально держит буфер.</summary>
    public long TotalBytes { get { lock (_sync) return _used; } }

    /// <summary>Ёмкость арены в байтах (сколько максимум может занять).</summary>
    public long CapacityBytes { get { lock (_sync) return _capacity; } }

    /// <summary>Сколько физической памяти сейчас занимает арена.</summary>
    public long ResidentBytes
    {
        get
        {
            lock (_sync)
                if (_storage is not FileArenaStorage) return (long)(_storage?.ResidentChunks ?? 0) * ChunkBytes;
            return GetMemoryStats().ResidentBytes;
        }
    }

    /// <summary>Буфер лежит в файле на диске.</summary>
    public bool OnDisk { get { lock (_sync) return _storage?.OnDisk == true; } }

    /// <summary>
    /// Раскладка памяти буфера для диагностики. Payload — байты самих кадров,
    /// Used — они же вместе с довесками на стыке кольца, Resident — физически
    /// выданные арене блоки, Reserved — только адресное пространство (RAM не
    /// занимает). Needed — байты последних MaxDuration, то есть то, что реально
    /// нужно для клипа заказанной длины; остальное в Payload — запас (GOP и
    /// страховка вытеснения).
    /// </summary>
    public readonly record struct MemoryStats(
        long PayloadBytes, long UsedBytes, long NeededBytes, long ResidentBytes, long ReservedAddressBytes,
        long SnapshotBytes, int Packets, int Keyframes, int RingSlots, int ResidentChunks, bool OnDisk,
        int FlushBacklog = 0, long FlushErrors = 0, long UnlockErrors = 0);

    public MemoryStats GetMemoryStats()
    {
        FileArenaStorage? file;
        MemoryStats stats;
        lock (_sync)
        {
            long payload = 0, needed = 0, pinned = _reserved;
            int keyframes = 0;
            long newest = _ringCount > 0 ? At(_ringCount - 1).DtsTicks : 0;
            long from = MaxDurationTicks > 0 ? newest - MaxDurationTicks : long.MinValue;
            for (int i = 0; i < _ringCount; i++)
            {
                ref Entry e = ref At(i);
                payload += e.Length;
                if (e.DtsTicks >= _firstPinnedDts)
                    foreach (var range in _sharedTokens.Values)
                        if (range.First <= e.DtsTicks && e.DtsTicks <= range.Last)
                        {
                            pinned += e.Length;
                            break;
                        }
                if (e.IsKeyframe) keyframes++;
                if (e.DtsTicks >= from) needed += e.Length;
            }
            file = _storage as FileArenaStorage;
            int chunks = file == null ? _storage?.ResidentChunks ?? 0 : 0;
            stats = new MemoryStats(payload, _used, needed, (long)chunks * ChunkBytes,
                _storage?.ReservedAddressBytes ?? 0, pinned, _ringCount, keyframes, _ring.Length,
                chunks, _storage?.OnDisk == true);
            if (file is null) return stats;
            file.AddRef();
        }
        try
        {
            long? ws = file.EstimateWorkingSetBytes();
            return stats with
            {
                ResidentBytes = ws ?? -1,
                ResidentChunks = ws.HasValue ? (int)((ws.Value + ChunkBytes - 1) / ChunkBytes) : -1,
                FlushBacklog = file.FlushBacklog,
                FlushErrors = file.FlushErrors,
                UnlockErrors = file.UnlockErrors
            };
        }
        finally { file.Release(); }
    }

    /// <summary>Сколько кадров отброшено из-за нехватки места (для диагностики).</summary>
    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);
    public long OverflowEvents => Interlocked.Read(ref _overflowEvents);
    public long WaitingForKeyframeFrames => Interlocked.Read(ref _waitingFrames);
    public long WarmupFrames => Interlocked.Read(ref _warmupFrames);
    public long LostDurationTicks => Interlocked.Read(ref _lostDuration);

    private ref Entry At(int i) => ref _ring[(_ringHead + i) & (_ring.Length - 1)];

    private int FirstKeyframeIndex()
    {
        for (int i = 0; i < _ringCount; i++)
            if (At(i).IsKeyframe && At(i).DtsTicks > _discardThrough) return i;
        return -1;
    }

    /// <summary>
    /// Сколько повтора реально СОХРАНИТСЯ, тики.
    ///
    /// Считается от первого КЛЮЧЕВОГО кадра и обрезается настройкой: буфер
    /// намеренно держит запас сверх заказанного, но сохранить эти секунды нельзя —
    /// снимок режется по keyframe.
    /// </summary>
    public long BufferedDurationTicks
    {
        get
        {
            lock (_sync)
            {
                if (_ringCount == 0) return 0;
                int first = FirstKeyframeIndex();
                if (first < 0) return 0;

                long span = At(_ringCount - 1).DtsTicks - At(first).DtsTicks;
                return MaxDurationTicks > 0 ? Math.Min(span, MaxDurationTicks) : span;
            }
        }
    }

    /// <summary>
    /// Задать арену под длительность и битрейт из настроек. Вызывается при старте
    /// конвейера; физическая память выдаётся лениво, по мере заполнения.
    ///
    /// <paramref name="diskDirectory"/> не null — буфер в файле в этой папке.
    /// </summary>
    public void Allocate(long bitrateBps, int seconds, string? diskDirectory = null)
    {
        bool onDisk = diskDirectory is not null;
        long wanted = RequiredCapacityBytes(bitrateBps, seconds);
        long capacity = AllocatedCapacityBytes(bitrateBps, seconds, onDisk);

        ArenaStorage storage = _createStorage(capacity, diskDirectory);

        ArenaStorage? old;
        lock (_sync)
        {
            old = _storage;
            _storage = storage;
            _capacity = capacity;
            ResetLocked();
        }
        Retire(old);
        PrepareAhead(0);

        Log.Info("Buffer", $"Арена буфера: {capacity / (1024 * 1024)} МБ " +
                           $"{(onDisk ? "на диске" : "в памяти")} на {seconds} сек при {bitrateBps / 1_000_000} Мбит/с");
        if (capacity < wanted)
            Log.Warn("Buffer", $"Для {seconds} сек при {bitrateBps / 1_000_000} Мбит/с нужно " +
                               $"{wanted / (1024 * 1024)} МБ — ограничено {capacity / (1024 * 1024)} МБ, " +
                               "буфер будет короче заданного");
    }

    /// <summary>
    /// Во сколько раз средний битрейт в игре бывает выше заданного. Энкодер пишет с
    /// переменным битрейтом (пик вдвое выше заданного), и в динамичной игре среднее
    /// уходит вверх: в логе CS2 при заданных 30 Мбит/с арена на три минуты (800 МБ)
    /// заполнялась за две, около 50 Мбит/с. Кольцо выбрасывало старые кадры, и
    /// повтор упирался в 2:00 вместо 3:00. С запасом 1.7 три минуты CS2 заняли
    /// 1246 МБ из 1264, почти впритык, поэтому считаем по потолку VBR: выше
    /// двукратного битрейт не поднимается вовсе.
    /// </summary>
    internal const double PeakFactor = 2.0;

    public static long RequiredCapacityBytes(long bitrateBps, int seconds) =>
        (long)(Math.Max(1, bitrateBps) / 8.0 * (Math.Max(0, seconds) + SlackSeconds) * PeakFactor)
        + SaveHeadroomBytes(bitrateBps);

    public static long AllocatedCapacityBytes(long bitrateBps, int seconds, bool onDisk = false)
    {
        long cap = onDisk ? MaximumDiskCapacityBytes : MaximumCapacityBytes;
        long capped = Math.Clamp(RequiredCapacityBytes(bitrateBps, seconds), ChunkBytes, cap);
        return ((capped + ChunkBytes - 1) / ChunkBytes) * ChunkBytes;
    }

    public static int MaximumDurationSeconds(long bitrateBps, bool onDisk = false) =>
        MaximumDurationSeconds(bitrateBps, onDisk ? MaximumDiskCapacityBytes : MaximumCapacityBytes);

    private static int MaximumDurationSeconds(long bitrateBps, long cap)
    {
        double usable = Math.Max(0, cap - SaveHeadroomBytes(bitrateBps));
        double seconds = usable * 8 / Math.Max(1, bitrateBps) / PeakFactor - SlackSeconds;
        return Math.Max(5, (int)Math.Floor(seconds));
    }

    /// <summary>
    /// Изменение размера в пределах резерва не перемещает линейное кольцо.
    /// При переносе запрещено только вытеснение исходных кадров. Энкодер
    /// продолжает писать в хвост, под замком читаются только записи индекса.
    /// </summary>
    public bool Resize(long bitrateBps, int seconds, string? diskDirectory) =>
        Resize(bitrateBps, seconds, diskDirectory, keepReaders: false);

    internal bool Resize(long bitrateBps, int seconds, string? diskDirectory, bool keepReaders)
    {
        bool IncompatibleReaders() => _reservedToken != 0 || !keepReaders && _sharedTokens.Count > 0;
        bool onDisk = diskDirectory is not null;
        long capacity = AllocatedCapacityBytes(bitrateBps, seconds, onDisk);
        ArenaStorage source;
        lock (_sync)
        {
            if (_storage is null || _migrating is not null) return false;
            if (capacity == _capacity && _storage.OnDisk == onDisk) return true;
            if (!onDisk && _storage is NativeArenaStorage native && _used <= _tail &&
                _tail < capacity && native.TryResize(capacity))
            {
                _capacity = capacity;
                _lastHeadChunk = _lastTailChunk = -1;
                return true;
            }
            if (IncompatibleReaders()) return false;
            source = _storage;
        }

        var candidate = _createStorage(capacity, diskDirectory);
        bool applied = false;
        try
        {
            lock (_sync)
            {
                if (_storage != source || IncompatibleReaders() || _migrating is not null) return false;
                source.AddRef();
                if (source is NativeArenaStorage ram) ram.Pin(0, source.ChunkCount, source.ChunkCount);
                _migrating = source;
            }
            try { applied = TransferHistory(source, candidate, bitrateBps); }
            finally
            {
                lock (_sync)
                {
                    _migrating = null;
                    TrimPublished();
                    PublishEnd();
                }
                if (source is NativeArenaStorage ram) ram.Unpin(0, source.ChunkCount, source.ChunkCount);
                source.Release();
            }
        }
        finally
        {
            if (applied) Retire(source);
            else candidate.Release();
        }
        if (applied)
            Log.Info("Buffer", $"Арена перенесена: {capacity >> 20} МБ {(onDisk ? "на диске" : "в памяти")}, " +
                $"история {TotalBytes >> 20} МБ");
        return applied;
    }

    private bool TransferHistory(ArenaStorage source, ArenaStorage target, long bitrateBps)
    {
        long headroom = SaveHeadroomBytes(bitrateBps);
        long limit = target.Capacity - headroom;
        if (!target.OnDisk)
            limit = Math.Min(limit, MaximumCapacityBytes - NativeArenaStorage.AllBytes - headroom);
        int next, count = 0, expected;
        lock (_sync)
        {
            if (_storage != source) return false;
            long total = 0;
            next = _ringCount;
            while (next > 0 && total + At(next - 1).Length <= limit)
                total += At(--next).Length;
            while (next < _ringCount && !At(next).IsKeyframe) next++;
            expected = _ringCount - next;
            if (expected == 0 && _ringCount != 0) return false;
        }

        var entries = new Entry[Math.Max(1024, NextPow2(expected + 256))];
        long offset = 0;
        while (true)
        {
            int batch;
            if (count == entries.Length) Array.Resize(ref entries, checked(count * 2));
            lock (_sync)
            {
                if (_storage != source) return false;
                if (next == _ringCount)
                {
                    InstallTransferred(target, entries, count, offset);
                    return true;
                }
                batch = Math.Min(1024, Math.Min(_ringCount - next, entries.Length - count));
                for (int i = 0; i < batch; i++) entries[count + i] = At(next + i);
            }
            for (int i = 0; i < batch; i++)
            {
                ref var frame = ref entries[count++];
                if (offset + frame.Length > target.Capacity ||
                    !target.OnDisk && offset + frame.Length > limit + headroom) return false;
                CopyPacket(source, target, ref frame, offset);
                offset += frame.Length;
            }
            next += batch;
        }
    }

    private static unsafe void CopyPacket(ArenaStorage source, ArenaStorage target, ref Entry frame, long offset)
    {
        int first = (int)(offset / ChunkBytes);
        int last = (int)((offset + frame.Length - 1) / ChunkBytes);
        for (int c = first; c <= last; c++) target.EnsureChunk(c);
        Buffer.MemoryCopy((byte*)source.Base + frame.Offset, (byte*)target.Base + offset,
            frame.Length, frame.Length);
        if ((offset + frame.Length) / ChunkBytes > first) target.Seal(first);
        frame = frame with { Offset = offset, Total = frame.Length };
    }

    private void InstallTransferred(ArenaStorage target, Entry[] entries, int count, long bytes)
    {
        _storage = target;
        _capacity = target.Capacity;
        _ring = entries;
        _ringHead = 0;
        _ringCount = count;
        _tail = bytes % _capacity;
        _used = bytes;
        _reserved = _reservedStart = _reservedToken = 0;
        _sharedTokens.Clear();
        _firstPinnedDts = long.MaxValue;
        _lastHeadChunk = _lastTailChunk = -1;
        if (count == 0) _generation++;
        PublishEnd();
    }

    private static int NextPow2(int value)
    {
        int result = 1;
        while (result < value) result <<= 1;
        return result;
    }

    /// <summary>
    /// Подготовить арену к пересборке захвата. При том же формате ничего
    /// не трогаем; при смене формата старые сжатые кадры нельзя смешивать с новыми.
    /// </summary>
    public bool PrepareForCaptureRestart(bool formatCompatible, long bitrateBps, int seconds)
    {
        if (formatCompatible) return true;
        Clear();
        return false;
    }

    public void Add(EncodedFrame frame)
    {
        bool request;
        lock (_sync)
        {
            if (_capacity == 0 || _storage is null) return;
            request = AppendLocked(frame, _storage);
            PublishEnd();
            if (request) _lastKeyframeOrRequestDts = frame.Dts;
        }
        if (request) RequestKeyframe();
    }

    // Возвращает необходимость запросить ключевой кадр после выхода из _sync.
    private bool AppendLocked(EncodedFrame frame, ArenaStorage storage)
    {
        bool request = false;
        if (!frame.IsKeyframe)
        {
            if (_ringCount == 0 && !_awaitKeyframe)
            {
                _awaitKeyframe = true;
                _lastKeyframeOrRequestDts = frame.Dts;
            }
            request = frame.Dts - _lastKeyframeOrRequestDts >= KeyframeSafetyTicks;
            if (_awaitKeyframe)
            {
                if (_lossInProgress) CountLostFrame(frame.DurationTicks, waiting: true);
                else Interlocked.Increment(ref _warmupFrames);
                return request;
            }
        }
        if (frame.Length <= 0 || frame.Length > ChunkBytes || frame.Length > _capacity / 4 ||
            frame.Data is null || frame.Offset < 0 || frame.Offset > frame.Data.Length - frame.Length)
        {
            if (!_warnedInvalidFrame)
            {
                _warnedInvalidFrame = true;
                Log.Warn("Buffer", $"Недопустимый диапазон видеопакета: смещение {frame.Offset}, размер {frame.Length}");
            }
            return DropLocked(frame.DurationTicks);
        }

        // Пакет не пересекает границу арены. Неиспользованный хвост числится за новой записью.
        int pad = _tail + frame.Length <= _capacity ? 0 : (int)(_capacity - _tail);
        int need = pad + frame.Length;
        if (_used + need > _capacity && EvictForSpace(need))
        {
            pad = 0;
            need = frame.Length;
            if (!frame.IsKeyframe) return DropLocked(frame.DurationTicks);
        }
        if (_used + need > _capacity)
        {
            if (!_warnedNoRoom)
            {
                _warnedNoRoom = true;
                Log.Warn("Buffer", "В арене нет места под кадр — не хватило запаса на время сохранения");
            }
            return DropLocked(frame.DurationTicks);
        }

        long start = (_tail + pad) % _capacity;
        EnsureChunks(start, frame.Length);
        unsafe
        {
            frame.Data.AsSpan(frame.Offset, frame.Length)
                .CopyTo(new Span<byte>((byte*)storage.Base + start, frame.Length));
        }
        _tail = (start + frame.Length) % _capacity;
        _used += need;
        Push(new Entry(start, frame.Length, need, frame.PtsTicks, frame.Dts, frame.DurationTicks, frame.IsKeyframe));
        if (frame.IsKeyframe)
        {
            _awaitKeyframe = _lossInProgress = false;
            _lastKeyframeOrRequestDts = frame.Dts;
        }
        EvictByTime(frame.Dts);
        AfterMove();
        return request;
    }

    // Можно выталкивать только целые GOP до самого раннего снимка.
    // true — все GOP вытеснены, запись начнётся с нулевого смещения и нового IDR.
    private bool EvictForSpace(int need)
    {
        if (_reserved != 0 || _storage == _migrating) return false;
        while (_ringCount > 0 && At(0).DtsTicks < _firstPinnedDts &&
               (_used + need > _capacity || !At(0).IsKeyframe))
            EvictFirst();
        if (_ringCount != 0) return false;

        _tail = 0;
        if (!_warnedNoKeyframes)
        {
            _warnedNoKeyframes = true;
            Log.Warn("Buffer", "Вытеснение убрало из арены все ключевые кадры — повтор начнётся со следующего");
        }
        _lastHeadChunk = -1;
        AfterMove();
        return true;
    }

    private void RequestKeyframe()
    {
        foreach (var request in Delegate.EnumerateInvocationList(KeyframeNeeded))
        {
            try { request(); }
            catch (Exception ex) { Log.Warn("Buffer", $"Не удалось запросить ключевой кадр: {ex.Message}"); }
        }
    }

    private bool DropLocked(long durationTicks)
    {
        CountLostFrame(durationTicks, waiting: false);
        bool first = !_lossInProgress;
        _lossInProgress = _awaitKeyframe = true;
        return first;
    }

    private void CountLostFrame(long durationTicks, bool waiting)
    {
        Interlocked.Increment(ref _droppedFrames);
        if (waiting) Interlocked.Increment(ref _waitingFrames);
        else Interlocked.Increment(ref _overflowEvents);
        Interlocked.Add(ref _lostDuration, Math.Max(0, durationTicks));
    }

    private void Push(Entry entry)
    {
        if (_ringCount == _ring.Length)
        {
            var bigger = new Entry[_ring.Length * 2];
            for (int i = 0; i < _ringCount; i++) bigger[i] = At(i);
            _ring = bigger;
            _ringHead = 0;
        }
        _ring[(_ringHead + _ringCount) & (_ring.Length - 1)] = entry;
        _ringCount++;
    }

    private void EvictFirst()
    {
        _used -= At(0).Total;
        _ringHead = (_ringHead + 1) & (_ring.Length - 1);
        _ringCount--;
    }

    /// <summary>Вытеснение по времени: держим (MaxDuration + 1 GOP), режем по keyframe.</summary>
    private void EvictByTime(long newest)
    {
        // Пока снимок держит голову кольца, освобождать место нельзя — см. Add.
        if (_reserved > 0 || _ringCount == 0 || _storage == _migrating) return;

        // Ищем самый поздний keyframe, который всё ещё покрывает MaxDuration,
        // и удаляем всё до него.
        int cutTo = -1;
        for (int i = 0; i < _ringCount; i++)
        {
            ref Entry e = ref At(i);
            if (e.DtsTicks > _firstPinnedDts) break;
            if (e.IsKeyframe && newest - e.DtsTicks >= MaxDurationTicks)
                cutTo = i;
            else if (newest - e.DtsTicks < MaxDurationTicks)
                break;
        }

        // cutTo == 0 означает «резать нечего»: подходящий keyframe и так в голове.
        // Такой случай обязан проваливаться в страховку ниже — иначе при
        // единственном keyframe в начале (сломанный GOP) буфер рос бесконечно.
        if (cutTo > 0)
        {
            for (int i = 0; i < cutTo; i++) EvictFirst();
        }
        else if (newest - At(0).DtsTicks > MaxDurationTicks + KeyframeSafetyTicks)
        {
            // Страховка: энкодер не выдаёт регулярные keyframe (сломанный GOP).
            if (!_warnedNoKeyframes)
            {
                _warnedNoKeyframes = true;
                Log.Warn("Buffer", "Энкодер не выдаёт регулярные keyframe — вытеснение по времени");
            }
            // Без своего IDR остаток GOP нельзя декодировать. Сохраняем
            // более свежий GOP, если он есть, иначе ждём ответа энкодера.
            while (_ringCount > 0 && At(0).DtsTicks < _firstPinnedDts &&
                   (newest - At(0).DtsTicks > MaxDurationTicks || !At(0).IsKeyframe))
                EvictFirst();
            if (_ringCount == 0)
            {
                _awaitKeyframe = _lossInProgress = true;
                _lastHeadChunk = -1;
            }
        }
    }

    // ---------------- Физическая память ----------------

    private void EnsureChunks(long start, int length)
    {
        int first = (int)(start / ChunkBytes);
        int last = (int)((start + length - 1) / ChunkBytes);
        for (int i = first; i <= last; i++) _storage!.EnsureChunk(i);
    }

    /// <summary>Голова или хвост перешли в другой блок: отпустить пустые, запечатать дописанные, подготовить следующий.</summary>
    private void AfterMove()
    {
        int tailChunk = (int)(_tail / ChunkBytes);
        if (tailChunk != _lastTailChunk)
        {
            // Хвост ушёл вперёд: блок позади дописан. На диске его пора отпустить из памяти.
            if (_lastTailChunk >= 0) _storage!.Seal(_lastTailChunk);
            _lastTailChunk = tailChunk;
            PrepareAhead((tailChunk + 1) % _storage!.ChunkCount);
        }

        int headChunk = HeadChunk();
        if (headChunk != _lastHeadChunk)
        {
            _lastHeadChunk = headChunk;
            ReleaseUnusedChunks();
        }
    }

    private int HeadChunk() => (int)(HeadOffset() / ChunkBytes);

    /// <summary>Смещение самого старого живого байта: начало снимка или первого кадра.</summary>
    private long HeadOffset()
    {
        if (_reserved > 0) return _reservedStart;
        return _ringCount > 0 ? At(0).Offset : _tail;
    }

    /// <summary>
    /// Вернуть системе блоки, в которых не осталось живых кадров.
    ///
    /// Арена рассчитана на худший случай — заданный битрейт целиком. На простой
    /// картинке энкодер тратит куда меньше, и без этого блоки занимались бы один за
    /// другим по мере обхода кольца: 110 МБ данных и гигабайт занятой памяти.
    /// Живой участок — от головы до хвоста плюс следующий блок, который готовится
    /// заранее.
    /// </summary>
    private void ReleaseUnusedChunks()
    {
        if (_storage is null || _storage.OnDisk) return;

        int count = _storage.ChunkCount;
        int tailChunk = (int)(_tail / ChunkBytes);
        int nextChunk = (tailChunk + 1) % count;
        long headOffset = HeadOffset();
        int headChunk = (int)(headOffset / ChunkBytes);
        bool empty = _used == 0;
        // Сравниваем СМЕЩЕНИЯ, а не номера блоков: голова и хвост могут стоять в
        // одном блоке и при почти пустом кольце, и при полностью заполненном (хвост
        // обошёл арену и подошёл к голове сзади). Во втором случае живо всё, и
        // вернуть системе блок с живыми кадрами — это чтение освобождённой памяти
        // при сохранении, то есть падение процесса.
        bool wraps = !empty && headOffset >= _tail;
        for (int i = 0; i < count; i++)
        {
            if (i == tailChunk || i == nextChunk) continue;
            bool live = !empty && (wraps
                ? i >= headChunk || i <= tailChunk     // живой участок идёт через край кольца
                : i >= headChunk && i <= tailChunk);
            if (!live) _storage.ReleaseChunk(i);
        }
    }

    /// <summary>
    /// Выдать память под блок В ФОНЕ.
    ///
    /// Add вызывается из потока, который забирает сжатые кадры у энкодера, и обязан
    /// возвращаться мгновенно. Выдача 16 МБ и первое касание их страниц — это
    /// тысячи страничных исключений; на горячем пути они давали бы паузу, за
    /// которую энкодер остаётся необслуженным.
    /// </summary>
    private void PrepareAhead(int index)
    {
        ArenaStorage? storage;
        lock (_sync) storage = _storage;
        if (storage is null || storage.OnDisk) return;
        if (Interlocked.Exchange(ref _preparing, 1) == 1) return;

        try { storage.AddRef(); }
        catch (ObjectDisposedException) { Interlocked.Exchange(ref _preparing, 0); return; }

        Task.Run(() =>
        {
            try { storage.Prepare(index); }
            catch (Exception ex) { Log.Warn("Buffer", $"Блок арены не подготовлен: {ex.Message}"); }
            finally
            {
                storage.Release();
                Interlocked.Exchange(ref _preparing, 0);
            }
        });
    }

    // ---------------- Снимок ----------------

    /// <summary>
    /// Снимок последних wantedTicks (с ближайшего keyframe не позже newest - wantedTicks)
    /// С ОЧИСТКОЙ буфера: кольцо обнуляется, дальше буфер копит заново.
    ///
    /// Данные НЕ копируются — кадры снимка остаются лежать на своих местах и
    /// помечаются занятыми, пока вызывающий не вернёт их через
    /// <see cref="ReleaseSnapshot"/>. Запись тем временем идёт в свободную часть
    /// арены (под это заложен SaveHeadroomBytes). Сам снимок держит арену живой до
    /// своего Dispose.
    /// </summary>
    public VideoSnapshot TakeSnapshot(long wantedTicks, out long token) =>
        Snapshot(wantedTicks, out token, false, long.MaxValue);

    public VideoSnapshot PinReplay(long wantedTicks, long throughDts, out long token) =>
        Snapshot(wantedTicks, out token, true, throughDts);

    private VideoSnapshot Snapshot(long wantedTicks, out long token, bool shared, long throughDts)
    {
        bool askKeyframe = false;
        VideoSnapshot result;
        lock (_sync)
        {
            token = 0;
            if (_ringCount == 0 || _storage is null) return VideoSnapshot.Empty;

            if (_reservedToken != 0 || !shared && (_sharedTokens.Count != 0 || _migrating == _storage))
                throw new InvalidOperationException("Арена занята несовместимым снимком");
            int end = _ringCount;
            while (end > 0 && At(end - 1).DtsTicks > throughDts) end--;
            if (end == 0) return VideoSnapshot.Empty;
            // Учитываем время показа последнего кадра и перестановку B-кадров.
            // Один тик допуска покрывает округление дробной длительности кадра.
            long until = long.MinValue;
            for (int i = 0; i < end; i++)
                until = Math.Max(until, At(i).PtsTicks + Math.Max(1, At(i).DurationTicks));
            long from = wantedTicks == long.MaxValue ? long.MinValue : until - wantedTicks + 1;

            // Последний keyframe с dts <= from
            int start = -1;
            for (int i = 0; i < end; i++)
                if (At(i).IsKeyframe && At(i).DtsTicks > _discardThrough && At(i).PtsTicks <= from) start = i;

            // Такого нет — берём САМЫЙ РАННИЙ keyframe, даже если клип выйдет короче.
            // Начинать с P-кадра нельзя: он ссылается на уже выброшенный ключевой.
            if (start < 0) start = FirstKeyframeIndex();
            if (start < 0 || start >= end)
            {
                Log.Warn("Buffer", "В буфере нет ни одного ключевого кадра — сохранять нечего");
                return VideoSnapshot.Empty;
            }

            var frames = new BufferedFrame[end - start];
            long reserved = 0;
            IntPtr baseAddress = _storage.Base;
            for (int i = start; i < end; i++)
            {
                ref Entry e = ref At(i);
                reserved += e.Total;
                frames[i - start] = new BufferedFrame(baseAddress + (nint)e.Offset, e.Length,
                                                      e.PtsTicks, e.DurationTicks, e.IsKeyframe, e.DtsTicks);
            }
            result = new VideoSnapshot(_storage, frames);

            if (shared)
            {
                _sharedTokens.Add(token = _nextToken++, (At(start).DtsTicks, At(end - 1).DtsTicks));
                _firstPinnedDts = Math.Min(_firstPinnedDts, At(start).DtsTicks);
                return result;
            }

            // Сохранение завершает текущий replay: шкала сразу начинается с нуля.
            // Байты снимка остаются зарезервированы в той же арене.
            _reservedStart = At(start).Offset;
            _ringHead = 0;
            _ringCount = 0;
            _generation++;
            PublishEnd();
            _used = reserved;
            _reserved = reserved;
            _reservedToken = token = _nextToken++;
            _lastHeadChunk = -1;
            // Новый replay начнётся только с ключевого кадра, а до штатного может
            // быть две секунды. Просим его сразу, чтобы не терять начало.
            askKeyframe = true;
        }
        if (askKeyframe) RequestKeyframe();
        return result;
    }

    /// <summary>
    /// Публикация освобождает закрепление. История остаётся в скользящем окне
    /// для последующих сохранений. Повторный ReleaseSnapshot безопасен.
    /// </summary>
    public void CommitReplay(long token) => ReleaseSnapshot(token);

    // Срез по времени нажатия, а не окончания записи файла. Очередь может
    // ещё читать старые байты, но следующий снимок уже не должен их видеть.
    internal void DiscardThrough(long dts)
    {
        lock (_sync)
        {
            if (_ringCount == 0 || At(0).DtsTicks > dts || dts <= _discardThrough) return;
            _discardThrough = dts;
            _generation++;
            TrimPublished();
            PublishEnd();
            _lastHeadChunk = -1;
            ReleaseUnusedChunks();
        }
    }

    private void TrimPublished()
    {
        if (_discardThrough == long.MinValue || _migrating != null) return;
        while (_ringCount > 0 && At(0).DtsTicks < _firstPinnedDts &&
               (At(0).DtsTicks <= _discardThrough || !At(0).IsKeyframe))
            EvictFirst();
    }

    /// <summary>
    /// Вернуть буферу место, занятое снимком: файл записан, кадры больше не нужны.
    /// Чужой или повторный токен игнорируется.
    /// </summary>
    public void ReleaseSnapshot(long token)
    {
        lock (_sync)
        {
            if (_sharedTokens.Remove(token))
            {
                _firstPinnedDts = _sharedTokens.Count == 0 ? long.MaxValue :
                    _sharedTokens.Values.Min(range => range.First);
            }
            else
            {
                if (token == 0 || token != _reservedToken) return;
                _used = Math.Max(0, _used - _reserved);
            }
            _reserved = 0;
            _reservedStart = 0;
            _reservedToken = 0;
            TrimPublished();
            if (_ringCount > 0) EvictByTime(At(_ringCount - 1).DtsTicks);
            PublishEnd();
            _lastHeadChunk = -1;
            ReleaseUnusedChunks();
        }
    }

    internal readonly record struct FormatChangeResult(int Seconds, bool OnDisk, string? FallbackReason);

    // Снимки предыдущего формата продолжают читать исходную арену. Под неё
    // уже занято место, поэтому проверяем второй файл целиком до его создания.
    // Поток сохранения может отпустить снимок во время обращения к диску.
    internal FormatChangeResult ClearForFormatChange(long bitrateBps, int requestedSeconds,
        string? directory, Action<string, long> requireDisk, long occupiedRamBytes)
    {
        ArenaStorage source;
        lock (_sync)
            source = _storage ?? throw new InvalidOperationException("Буфер повтора уже освобождён");

        int seconds = Math.Min(requestedSeconds, MaximumDurationSeconds(bitrateBps, directory != null));
        long capacity = AllocatedCapacityBytes(bitrateBps, seconds, directory != null);
        string? fallback = null;
        ArenaStorage replacement;
        try
        {
            if (directory != null) requireDisk(directory, capacity);
            replacement = _createStorage(capacity, directory);
        }
        catch (Exception ex) when (directory != null &&
            ex is IOException or UnauthorizedAccessException or ArgumentException or
                  NotSupportedException or OutOfMemoryException or System.Security.SecurityException)
        {
            long available = MaximumCapacityBytes - Math.Clamp(occupiedRamBytes, 0, MaximumCapacityBytes);
            available = available / ChunkBytes * ChunkBytes;
            seconds = Math.Min(requestedSeconds, MaximumDurationSeconds(bitrateBps, available));
            capacity = AllocatedCapacityBytes(bitrateBps, seconds);
            if (capacity > available)
                throw new OutOfMemoryException("Нет места для новой арены повтора на диске и в памяти", ex);
            fallback = ex.Message;
            replacement = _createStorage(capacity, null);
        }

        lock (_sync)
        {
            if (_storage != source)
            {
                replacement.Release();
                throw new InvalidOperationException("Во время смены формата буфер был заменён");
            }
            _storage = replacement;
            _capacity = replacement.Capacity;
            MaxDurationTicks = TimeSpan.FromSeconds(seconds).Ticks;
            ResetLocked();
        }
        Retire(source);
        return new FormatChangeResult(seconds, replacement.OnDisk, fallback);
    }

    /// <summary>
    /// Очистить буфер, сохранив ёмкость. Под новые кадры берётся свежая арена того
    /// же размера, а старая освобождается, когда её отпустит последний снимок:
    /// идущее сохранение читает её прямо сейчас.
    /// </summary>
    public void Clear()
    {
        ArenaStorage? old;
        lock (_sync)
        {
            old = _storage;
            if (old is null) { ResetLocked(); return; }
            _storage = old.OnDisk
                ? CreateSameDisk(old)
                : _createStorage(_capacity, null);
            // При отказе диска запасная RAM-арена может быть меньше файла.
            _capacity = _storage.Capacity;
            ResetLocked();
        }
        Retire(old);
    }

    private ArenaStorage CreateSameDisk(ArenaStorage old)
    {
        try { return _createStorage(_capacity, DiskDirectory); }
        catch (Exception ex)
        {
            Log.Warn("Buffer", $"Новый файл буфера не создан ({ex.Message}) — беру оперативную память");
            return _createStorage(Math.Min(_capacity, MaximumCapacityBytes), null);
        }
    }

    /// <summary>
    /// Папка файла буфера на диске. Рядом с настройками: у проверочного прогона со
    /// своей папкой данных и буфер свой, и он не трогает файл работающей Aura.
    /// Приложение ставит её при запуске от папки настроек.
    /// </summary>
    public static string DiskDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura", "ReplayBuffer");

    /// <summary>Отпустить арену целиком: конвейер выключен, память возвращается системе.</summary>
    public void Release()
    {
        ArenaStorage? old;
        lock (_sync)
        {
            old = _storage;
            _storage = null;
            _capacity = 0;
            ResetLocked();
        }
        Retire(old);
    }

    private static void Retire(ArenaStorage? old)
    {
        if (old is null) return;
        try { old.Retire(); }
        finally { old.Release(); }
    }

    private void ResetLocked()
    {
        _ringHead = 0;
        _ringCount = 0;
        _used = 0;
        _tail = 0;
        _reserved = 0;
        _reservedStart = 0;
        _reservedToken = 0;
        _sharedTokens.Clear();
        _firstPinnedDts = long.MaxValue;
        _lastHeadChunk = -1;
        _lastTailChunk = -1;
        _awaitKeyframe = _lossInProgress = false;
        _discardThrough = long.MinValue;
        _generation++;
        PublishEnd();
        _lastKeyframeOrRequestDts = 0;
        if (_capacity > 0 && _storage is not null && _capacity != _storage.Capacity)
            _capacity = _storage.Capacity;
    }
}
