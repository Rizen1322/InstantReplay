using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Aura.Core.Logging;

namespace Aura.Core.Buffering;

/// <summary>
/// Непрерывное адресное пространство под арену кольцевого буфера видео.
///
/// ПОЧЕМУ НЕ byte[]. Раньше арена была набором 16-МБ массивов в куче больших
/// объектов .NET. Отсюда росло всё расследование памяти в docs/ПАМЯТЬ-*.md:
/// • сборщик мусора с включённым SustainedLowLatency месяцами не видел этих блоков,
///   и «частная память» процесса никак не сходилась с тем, что держит буфер;
/// • на время записи файла блоки приходилось закреплять (GCHandle.Pinned), иначе
///   Media Foundation читала бы сдвинутую память;
/// • потолок одного массива (2 ГБ) заставлял резать арену на блоки и следить, чтобы
///   кадр не лёг на стык.
///
/// Здесь память берётся у системы напрямую, одним непрерывным диапазоном адресов.
/// Сборщик мусора её не видит и не двигает, закреплять нечего, кадр может лежать
/// где угодно. Физическая память выдаётся блоками (<see cref="ChunkBytes"/>) по
/// мере того, как кольцо до них доходит, и возвращается системе, когда блок
/// позади кольца опустел.
///
/// Два вида хранилища:
/// • <see cref="NativeArenaStorage"/> — оперативная память (VirtualAlloc);
/// • <see cref="FileArenaStorage"/> — файл на диске, отображённый в память. Так
///   делает ShadowPlay: буфер на 20–30 минут в оперативную память не помещается,
///   а на диске его место есть. Страницы файла пишет на диск сама система, и в
///   памяти процесса остаётся только то, что сейчас пишется.
///
/// Время жизни — по счётчику ссылок: хранилище живёт, пока его держит буфер ИЛИ
/// снимок, который в этот момент пишется в файл. Буфер может перейти на новое
/// хранилище (смена настроек), а старое освободится, когда писатель закончит.
/// </summary>
public abstract class ArenaStorage
{
    /// <summary>Гранулярность выдачи физической памяти.</summary>
    public const int ChunkBytes = 16 << 20;

    private int _refs = 1;

    protected ArenaStorage(long capacity)
    {
        Capacity = capacity;
    }

    /// <summary>Размер диапазона, кратен <see cref="ChunkBytes"/>.</summary>
    public long Capacity { get; protected set; }

    public virtual long ReservedAddressBytes => Capacity;

    internal virtual void Retire() { }

    /// <summary>Начало диапазона.</summary>
    public abstract IntPtr Base { get; }

    public int ChunkCount => (int)(Capacity / ChunkBytes);

    /// <summary>Сколько блоков сейчас занимают физическую память.</summary>
    public abstract int ResidentChunks { get; }

    /// <summary>Хранилище на диске — для диагностики и подписей.</summary>
    public virtual bool OnDisk => false;

    /// <summary>
    /// Подготовить блок к записи. Зовётся на горячем пути, поэтому обязан быть
    /// дешёвым для уже готового блока; тяжёлую часть делает <see cref="Prepare"/>.
    /// </summary>
    public abstract void EnsureChunk(int index);

    /// <summary>Подготовить блок заранее, в фоне: выдать память и пройти её страницы.</summary>
    public abstract void Prepare(int index);

    /// <summary>Блок опустел: можно вернуть его память системе.</summary>
    public abstract void ReleaseChunk(int index);

    /// <summary>Блок дописан до конца: хранилище на диске отпускает его из памяти.</summary>
    public virtual void Seal(int index) { }

    public void AddRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refs);
            if (current <= 0)
                throw new ObjectDisposedException(nameof(ArenaStorage));
            if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                return;
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _refs) == 0) Free();
    }

    protected abstract void Free();

    // ---------------- Win32 ----------------

    protected const uint MemCommit = 0x1000;
    protected const uint MemReserve = 0x2000;
    protected const uint MemDecommit = 0x4000;
    protected const uint MemRelease = 0x8000;
    protected const uint PageReadWrite = 0x04;
    protected const uint PageNoAccess = 0x01;

    [DllImport("kernel32.dll", SetLastError = true)]
    protected static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    protected static extern bool VirtualFree(IntPtr address, nuint size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    protected static extern bool VirtualUnlock(IntPtr address, nuint size);

    /// <summary>Пройти страницы блока, чтобы система выдала их сейчас, а не на горячем пути.</summary>
    protected internal static unsafe void Touch(IntPtr start, int bytes)
    {
        byte* p = (byte*)start;
        for (int offset = 0; offset < bytes; offset += 4096)
            // Писатель уже может работать: атомарный OR касается страницы, не затирая данные.
            Interlocked.Or(ref *(int*)(p + offset), 0);
    }
}

/// <summary>Арена в оперативной памяти: диапазон резервируется целиком, память выдаётся блоками.</summary>
public sealed class NativeArenaStorage : ArenaStorage
{
    private IntPtr _base;

    // Состояние блока: StateFree — память не выдана, StateCommitting — выдана, страницы
    // прогреваются (писать уже можно), StateReady — выдана и прогрета.
    private const int StateFree = 0;
    private const int StateCommitting = 1;
    private const int StateReady = 2;

    private readonly object _gate = new();
    private readonly int[] _state;
    private readonly int[] _readers;
    private bool _retired;
    private static long _retiredBytes;
    internal static long RetiredBytes => Interlocked.Read(ref _retiredBytes);
    public override long ReservedAddressBytes { get; }
    private int _resident;
    // Включает старые арены, уже отсоединённые от захвата, но ещё живые
    // из-за фоновой записи. Перекрывающиеся снимки не умножают счётчик.
    private static long _allBytes;
    internal static long AllBytes => Interlocked.Read(ref _allBytes);

    public NativeArenaStorage(long capacity, long reservation = 0) : base(capacity)
    {
        // Резерв свободных адресов ничего не коммитит. При росте кольца
        // незавёрнутую историю можно оставить на тех же страницах.
        long reserve = Math.Max(capacity, reservation);
        _base = VirtualAlloc(IntPtr.Zero, (nuint)reserve, MemReserve, PageNoAccess);
        if (_base == IntPtr.Zero && reserve > capacity)
        {
            reserve = capacity;
            _base = VirtualAlloc(IntPtr.Zero, (nuint)reserve, MemReserve, PageNoAccess);
        }
        if (_base == IntPtr.Zero)
            throw new OutOfMemoryException(
                $"Не удалось зарезервировать {capacity >> 20} МБ адресов под буфер повтора " +
                $"(ошибка {Marshal.GetLastWin32Error()})");
        ReservedAddressBytes = reserve;
        _state = new int[reserve / ChunkBytes];
        _readers = new int[_state.Length];
    }

    internal bool TryResize(long capacity)
    {
        lock (_gate)
        {
            if (_retired || capacity > ReservedAddressBytes) return false;
            Capacity = capacity;
            for (int i = ChunkCount; i < _state.Length; i++)
                ReleaseUnusedLocked(i);
            return true;
        }
    }

    // Кадры в одном снимке образуют непрерывный диапазон с максимум одним
    // переходом через конец арены. По одному счётчику на блок, без копии видео.
    internal void Pin(int first, int count, int wrap)
    {
        lock (_gate)
        {
            for (int i = 0; i < count; i++) _readers[(first + i) % wrap]++;
        }
    }

    internal void Unpin(int first, int count, int wrap)
    {
        lock (_gate)
        {
            for (int i = 0; i < count; i++)
            {
                int index = (first + i) % wrap;
                _readers[index]--;
                if (_retired || index >= ChunkCount) ReleaseUnusedLocked(index);
            }
        }
    }

    internal override void Retire()
    {
        lock (_gate)
        {
            if (_retired) return;
            _retired = true;
            Interlocked.Add(ref _retiredBytes, (long)_resident * ChunkBytes);
            for (int i = 0; i < _state.Length; i++) ReleaseUnusedLocked(i);
        }
    }

    private void ReleaseUnusedLocked(int index)
    {
        if (_state[index] == StateReady && _readers[index] == 0) DecommitLocked(index);
    }

    public override IntPtr Base => _base;

    public override int ResidentChunks => Volatile.Read(ref _resident);

    public override void EnsureChunk(int index)
    {
        // StateCommitting считается выданным: VirtualAlloc уже отработал, страницы
        // существуют, и писать в них можно, даже пока фон их прогревает.
        if (Volatile.Read(ref _state[index]) != StateFree) return;
        Commit(index);
    }

    public override void Prepare(int index)
    {
        if (Volatile.Read(ref _state[index]) != StateFree) return;
        IntPtr at = Commit(index, preparing: true);
        if (at == IntPtr.Zero) return;

        // Проход по страницам — ВНЕ замка. Их тысячи (16 МБ по 4 КБ), и держать под
        // ним замок _gate значит останавливать поток, забирающий кадры у энкодера
        // (ReplayVideoBuffer.Add -> EnsureChunk -> Commit) на всё это время. Раньше
        // фоновая подготовка блока подвешивала запись живого кадра.
        try
        {
            Touch(at, ChunkBytes);
        }
        finally
        {
            // Блок обязан выйти из StateCommitting даже при сбое прохода: иначе он
            // навсегда останется «выданным» — ReleaseChunk его не тронет, и 16 МБ
            // не вернутся системе до конца сеанса.
            lock (_gate)
            {
                if (_state[index] == StateCommitting) _state[index] = StateReady;
                if (_base != IntPtr.Zero && (_retired || index >= ChunkCount)) ReleaseUnusedLocked(index);
                Monitor.PulseAll(_gate);   // Free ждёт конца прохода
            }
        }
    }

    /// <summary>Выдать блок. Адрес блока; IntPtr.Zero — уже выдан.</summary>
    private IntPtr Commit(int index, bool preparing = false)
    {
        lock (_gate)
        {
            if (preparing && (_retired || index >= ChunkCount)) return IntPtr.Zero;
            if (_state[index] != StateFree) return IntPtr.Zero;
            if (_base == IntPtr.Zero) throw new ObjectDisposedException(nameof(NativeArenaStorage));
            IntPtr at = _base + index * (nint)ChunkBytes;
            if (VirtualAlloc(at, ChunkBytes, MemCommit, PageReadWrite) == IntPtr.Zero)
                throw new OutOfMemoryException(
                    $"Система не выдала {ChunkBytes >> 20} МБ под буфер повтора " +
                    $"(ошибка {Marshal.GetLastWin32Error()})");
            _state[index] = preparing ? StateCommitting : StateReady;
            Interlocked.Add(ref _allBytes, ChunkBytes);
            Interlocked.Increment(ref _resident);
            return at;
        }
    }

    public override void ReleaseChunk(int index)
    {
        lock (_gate)
        {
            // В активном кольце право записи возвращает ReleaseSnapshot.
            // Счётчики читателей нужны только после смены арены.
            if (!_retired && _state[index] == StateReady) DecommitLocked(index);
        }
    }

    private void DecommitLocked(int index)
    {
        if (_state[index] == StateFree) return;
        if (!VirtualFree(_base + index * (nint)ChunkBytes, ChunkBytes, MemDecommit))
        {
            Log.Warn("Buffer", $"Не удалось вернуть блок арены, код {Marshal.GetLastWin32Error()}");
            return;
        }
        if (_retired) Interlocked.Add(ref _retiredBytes, -ChunkBytes);
        _state[index] = StateFree;
        Interlocked.Add(ref _allBytes, -ChunkBytes);
        Interlocked.Decrement(ref _resident);
    }

    protected override void Free()
    {
        lock (_gate)
        {
            var at = Interlocked.Exchange(ref _base, IntPtr.Zero);   // новых выдач больше нет
            // Фоновый Prepare может ещё проходить страницы вне замка: освободить память
            // под ним — падение процесса. Ждём конца прохода (он короткий).
            while (Array.IndexOf(_state, StateCommitting) >= 0)
                Monitor.Wait(_gate, 100);
            if (at != IntPtr.Zero) VirtualFree(at, 0, MemRelease);
            Array.Clear(_state);
            if (_retired) Interlocked.Add(ref _retiredBytes, -(long)_resident * ChunkBytes);
            Interlocked.Add(ref _allBytes, -(long)_resident * ChunkBytes);
            Volatile.Write(ref _resident, 0);
        }
    }
}

/// <summary>
/// Медленный диск не должен задерживать захват или создавать новую задачу
/// на каждый оборот кольца. Одна ссылка держит отображение до конца очереди.
/// </summary>
internal sealed class ArenaFlushQueue(ArenaStorage storage, Action<int> flush)
{
    private readonly Queue<int> _queue = new(storage.ChunkCount);
    private readonly bool[] _pending = new bool[storage.ChunkCount];
    private bool _running;
    private int _inFlight;

    internal int Backlog { get { lock (_queue) return _queue.Count + _inFlight; } }

    public void Enqueue(int index)
    {
        lock (_queue)
        {
            if (_pending[index]) return;
            if (!_running)
            {
                storage.AddRef();
                try { _ = Task.Run(Drain); }
                catch { storage.Release(); throw; }
                _running = true;
            }
            _pending[index] = true;
            _queue.Enqueue(index);
        }
    }

    private void Drain()
    {
        try
        {
            while (true)
            {
                int index;
                lock (_queue)
                {
                    if (!_queue.TryDequeue(out index))
                    {
                        _running = false;
                        return;
                    }
                    // Если запись обгонит уже начатый сброс, повторим его один раз.
                    _pending[index] = false;
                    _inFlight = 1;
                }
                try { flush(index); }
                catch (Exception ex) { Log.Warn("Buffer", $"Блок буфера на диске не сброшен: {ex.Message}"); }
                finally { lock (_queue) _inFlight = 0; }
            }
        }
        finally { storage.Release(); }
    }
}

/// <summary>
/// Арена в файле на диске, отображённом в память целиком.
///
/// Файл удаляется системой при закрытии (в том числе при падении процесса),
/// поэтому на диске после себя ничего не оставляет. Место на диске занимается
/// сразу на весь размер: у разреженного файла место выделялось бы, когда система
/// сбрасывает страницы, и если диск к тому времени заполнил кто-то другой, данные
/// молча терялись бы, а чтение такой страницы при сохранении роняло бы процесс
/// (EXCEPTION_IN_PAGE_ERROR). Нулями файл при этом не заполняется: NTFS выделяет
/// кластеры, не записывая их.
///
/// Дописанный блок сбрасывается на диск в фоне и выталкивается из рабочего набора
/// процесса: страницы остаются в файловом кэше системы, который она отдаёт другим
/// по первому требованию. В памяти приложения держится лишь блок, в который идёт
/// запись прямо сейчас.
/// </summary>
public sealed class FileArenaStorage : ArenaStorage
{
    private readonly SafeFileHandle _file;
    private readonly IntPtr _mapping;
    private IntPtr _view;
    private readonly string _path;
    private readonly ArenaFlushQueue _flushes;

    public FileArenaStorage(string directory, long capacity) : base(capacity)
    {
        _flushes = new ArenaFlushQueue(this, FlushChunk);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, $"replay-{Environment.ProcessId}-{Guid.NewGuid():N}.buffer");

        _file = CreateFileW(_path, GenericRead | GenericWrite, 0, IntPtr.Zero, CreateNew,
                            FileAttributeNotContentIndexed | FileFlagDeleteOnClose, IntPtr.Zero);
        if (_file.IsInvalid)
            throw new IOException($"Не удалось создать файл буфера {_path} (ошибка {Marshal.GetLastWin32Error()})");

        try
        {
            _mapping = CreateFileMappingW(_file, IntPtr.Zero, PageReadWrite,
                                          (uint)(capacity >> 32), (uint)capacity, null);
            if (_mapping == IntPtr.Zero)
                throw new IOException($"Не удалось отобразить файл буфера (ошибка {Marshal.GetLastWin32Error()})");

            _view = MapViewOfFile(_mapping, FileMapWrite | FileMapRead, 0, 0, (nuint)capacity);
            if (_view == IntPtr.Zero)
                throw new IOException($"Не удалось отобразить файл буфера (ошибка {Marshal.GetLastWin32Error()})");
        }
        catch
        {
            if (_mapping != IntPtr.Zero) CloseHandle(_mapping);
            _file.Dispose();
            throw;
        }
        Log.Info("Buffer", $"Буфер на диске: {_path}");
    }

    public override IntPtr Base => _view;

    public override bool OnDisk => true;

    internal int FlushBacklog => _flushes.Backlog;
    private long _flushErrors, _unlockErrors;
    internal long FlushErrors => Interlocked.Read(ref _flushErrors);
    internal long UnlockErrors => Interlocked.Read(ref _unlockErrors);

    public override int ResidentChunks => EstimateWorkingSetBytes() is long bytes
        ? (int)((bytes + ChunkBytes - 1) / ChunkBytes) : -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PageInfo
    {
        internal nint Address;
        internal nuint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool K32QueryWorkingSetEx(nint process, PageInfo* pages, uint bytes);

    // Равномерная выборка по отображению. Сам запрос не читает данные из файла.
    internal unsafe long? EstimateWorkingSetBytes()
    {
        const int samples = 1024;
        PageInfo* pages = stackalloc PageInfo[samples];
        for (int i = 0; i < samples; i++)
            pages[i] = new PageInfo { Address = _view + (nint)((2L * i + 1) * Capacity / (2 * samples)) };
        if (!K32QueryWorkingSetEx(-1, pages, (uint)(sizeof(PageInfo) * samples)))
        {
            Log.Warn("Buffer", $"Не удалось оценить рабочий набор файла, код {Marshal.GetLastWin32Error()}");
            return null;
        }
        int valid = 0;
        for (int i = 0; i < samples; i++) valid += (int)(pages[i].Attributes & 1);
        return Capacity * valid / samples;
    }

    public override void EnsureChunk(int index) { }

    public override void Prepare(int index) { }

    public override void ReleaseChunk(int index) { }

    public override void Seal(int index) => _flushes.Enqueue(index);

    private void FlushChunk(int index)
    {
        IntPtr at = _view + index * (nint)ChunkBytes;
        // Сначала на диск, потом из рабочего набора. VirtualUnlock выталкивает
        // незаблокированные страницы, чистые страницы остаются в кэше системы.
        if (!FlushViewOfFile(at, ChunkBytes))
        {
            int error = Marshal.GetLastWin32Error();
            Interlocked.Increment(ref _flushErrors);
            Log.Warn("Buffer", $"Сброс блока {index} не удался, код {error}");
            return;
        }
        const int ErrorNotLocked = 158;
        if (!VirtualUnlock(at, ChunkBytes))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorNotLocked) return; // Страницы и так не были закреплены.
            Interlocked.Increment(ref _unlockErrors);
            Log.Warn("Buffer", $"Выгрузка блока {index} не удалась, код {error}");
        }
    }

    protected override void Free()
    {
        var view = Interlocked.Exchange(ref _view, IntPtr.Zero);
        if (view != IntPtr.Zero) UnmapViewOfFile(view);
        CloseHandle(_mapping);
        _file.Dispose(); // FILE_FLAG_DELETE_ON_CLOSE убирает файл
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint CreateNew = 1;
    private const uint FileAttributeNotContentIndexed = 0x00002000;
    private const uint FileFlagDeleteOnClose = 0x04000000;
    private const uint FileMapWrite = 0x0002;
    private const uint FileMapRead = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileMappingW(SafeFileHandle file, IntPtr security, uint protect,
        uint sizeHigh, uint sizeLow, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushViewOfFile(IntPtr address, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
