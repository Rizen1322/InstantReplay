using Aura.Core.Logging;

namespace Aura.Core.Buffering;

/// <summary>
/// Один сжатый видеокадр. Данные лежат НЕ в собственном массиве, а куском чужого
/// буфера: валидны байты [Offset, Offset + Length).
///
/// Из события энкодера (<see cref="Encoding.VideoEncoder.FrameEncoded"/>) буфер
/// живёт только на время вызова, подписчик ОБЯЗАН скопировать данные себе.
///
/// <paramref name="DtsTicks"/> — время декодирования. Энкодер без B-кадров его не
/// задаёт, и тогда оно совпадает со временем показа.
/// </summary>
public readonly record struct EncodedFrame(
    byte[] Data, int Offset, int Length, long PtsTicks, long DurationTicks, bool IsKeyframe,
    long DtsTicks = long.MinValue)
{
    public long Dts => DtsTicks == long.MinValue ? PtsTicks : DtsTicks;
}

/// <summary>Что писать в дорожку файла: звук игры, микрофон или их смесь.</summary>
public enum AudioTrackKind { Game, Mic, Mixed }

/// <summary>Кадры AAC одной дорожки из снимка буфера.</summary>
public sealed record AudioTrackSnapshot(AudioTrackKind Kind, IReadOnlyList<byte[]> Frames, long FirstPtsTicks)
{
    internal long? ExpectedStartTicks { get; init; }
    internal long? ExpectedEndTicks { get; init; }
}

/// <summary>Звук клипа: готовые кадры AAC по дорожкам.</summary>
public sealed class AudioSnapshot
{
    public static readonly AudioSnapshot Empty = new([]);

    private readonly Dictionary<AudioTrackKind, AudioTrackSnapshot> _tracks;

    public AudioSnapshot(IEnumerable<AudioTrackSnapshot> tracks) =>
        _tracks = tracks.ToDictionary(t => t.Kind);

    public AudioTrackSnapshot? this[AudioTrackKind kind] => _tracks.GetValueOrDefault(kind);

    public bool IsEmpty => _tracks.Values.All(t => t.Frames.Count == 0);

    // Интервалы в уже зафиксированном AAC отмеряем по целому числу отсчётов.
    // Массивы с пакетами разделяются со снимком старого формата.
    internal AudioSnapshot Slice(long from, long to)
    {
        var result = new List<AudioTrackSnapshot>();
        foreach (var track in _tracks.Values)
        {
            long start = Math.Max(from, track.ExpectedStartTicks ?? from);
            long end = Math.Min(to, track.ExpectedEndTicks ?? to);
            if (start >= end) continue;
            int first = Index(from, round: true);
            int after = Index(to, round: false);
            var frames = new byte[Math.Max(0, after - first)][];
            for (int i = 0; i < frames.Length; i++) frames[i] = track.Frames[first + i];
            long pts = track.FirstPtsTicks + (long)first * 1024 * TimeSpan.TicksPerSecond / 48000;
            result.Add(new AudioTrackSnapshot(track.Kind, frames, pts)
                { ExpectedStartTicks = start, ExpectedEndTicks = end });

            int Index(long ticks, bool round)
            {
                double position = (ticks - track.FirstPtsTicks) * 48000.0 / (1024 * TimeSpan.TicksPerSecond);
                return (int)Math.Clamp(round ? Math.Round(position) : Math.Ceiling(position), 0, track.Frames.Count);
            }
        }
        return new AudioSnapshot(result);
    }

    public int FrameCount => _tracks.Values.Sum(t => t.Frames.Count);
    internal long PayloadBytes => _tracks.Values.Sum(t => t.Frames.Sum(f => (long)f.Length));
    internal IEnumerable<byte[]> Packets => _tracks.Values.SelectMany(track => track.Frames);
}

/// <summary>Срезы старого формата и повторные сохранения ссылаются на одни пакеты AAC.</summary>
internal sealed class SharedAudioBytes
{
    private readonly Dictionary<byte[], int> _owners = new(ReferenceEqualityComparer.Instance);
    private long _total;
    internal long Total => Interlocked.Read(ref _total);

    internal IDisposable Retain(AudioSnapshot audio)
    {
        lock (_owners)
        {
            long delta = 0;
            foreach (var packet in audio.Packets)
            {
                if (!_owners.TryGetValue(packet, out int readers)) delta += packet.Length;
                _owners[packet] = readers + 1;
            }
            Interlocked.Add(ref _total, delta);
        }
        return new Lease(this, audio);
    }

    private void Release(AudioSnapshot audio)
    {
        lock (_owners)
        {
            long delta = 0;
            foreach (var packet in audio.Packets)
            {
                if (_owners[packet] > 1) _owners[packet]--;
                else
                {
                    _owners.Remove(packet);
                    delta += packet.Length;
                }
            }
            Interlocked.Add(ref _total, -delta);
            if (_owners.Count == 0) _owners.TrimExcess();
        }
    }

    private sealed class Lease(SharedAudioBytes owner, AudioSnapshot audio) : IDisposable
    {
        private AudioSnapshot? _held = audio;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _held, null) is { } held) owner.Release(held);
        }
    }
}

/// <summary>
/// Кольцевой буфер звука: готовые кадры AAC трёх дорожек (игра, микрофон, смесь).
///
/// Раньше здесь лежал несжатый звук, 16 бит: 192 КБ в секунду на дорожку, и в AAC
/// его превращал писатель файла уже при сохранении. Теперь звук кодируется по мере
/// записи (<see cref="Audio.AacEncoder"/>), и буфер хранит кадры по 21 мс: 24 КБ/с
/// на стерео и 16 КБ/с на микрофон — в восемь раз меньше памяти, и ни одного
/// объекта на кадр.
///
/// Какие дорожки положить в файл, решает сохранение: смесь, раздельно или одну.
/// </summary>
public sealed class ReplayAudioBuffer
{
    /// <summary>Запас сверх заказанной длительности — тот же, что у видео.</summary>
    private const long SlackTicks = ReplayVideoBuffer.SlackSeconds * 10_000_000L;

    /// <summary>Длительность кадра AAC (1024 сэмпла при 48 кГц), тики.</summary>
    public const long FrameTicks = 1024L * 10_000_000 / 48_000;
    /// <summary>Длительность n кадров без накопления округления, тики.</summary>
    private static long ExactTicks(long frames) => frames * 1024 * TimeSpan.TicksPerSecond / 48_000;

    /// <summary>Битрейты дорожек — те же, что у кодера (AudioMixerEngine).</summary>
    public const int StereoBitrate = 192_000;
    public const int MonoBitrate = 128_000;

    // Один расчёт для лимита длительности и фактического размера кольца:
    // средний поток, треть на всплески кодера и 64 КБ запаса.
    internal static long TrackCapacityBytes(int bitrate, long ticks) =>
        (long)(bitrate / 8.0 * ticks / TimeSpan.TicksPerSecond * 1.33) + (64 << 10);

    internal static byte[] SilentAccessUnit(AudioTrackKind kind) =>
        Audio.AacSilence.Packet(kind == AudioTrackKind.Mic ? 1 : 2).ToArray();

    private readonly object _sync = new();
    private readonly Track?[] _tracks = new Track?[3];
    private readonly bool[] _active = new bool[3];
    // Отдельно от пакетов: отсутствие AAC при включённом устройстве нельзя
    // принять за намеренно отключённую дорожку. Интервалы обрезаются окном кольца.
    private readonly List<(long Start, long End)>[] _availability = [[], [], []];
    // С какого момента подтверждён единственный источник — игра. По одному
    // отставанию кодировщика Mixed от Game этого заключать нельзя.
    private long? _gameOnlyFrom;

    private long _maxDurationTicks;
    public long MaxDurationTicks
    {
        get { lock (_sync) return _maxDurationTicks; }
        set { lock (_sync) _maxDurationTicks = value; }
    }

    /// <summary>Сколько байт занимают накопленные кадры — для диагностики памяти.</summary>
    public long TotalBytes
    {
        get { lock (_sync) return _tracks.Distinct().Sum(t => t?.Used ?? 0); }
    }

    /// <summary>Сколько байт выделено под кольца звука (массивы создаются целиком сразу).</summary>
    public long CapacityBytes
    {
        get { lock (_sync) return _tracks.Distinct().Sum(t => t?.Capacity ?? 0); }
    }

    /// <summary>
    /// Выделить кольца под заданную длительность. Зовётся при старте конвейера.
    /// Выключенная дорожка не занимает ничего.
    /// </summary>
    public void Allocate(int seconds, bool game, bool mic, bool stableMix = false)
    {
        lock (_sync)
        {
            Array.Clear(_tracks);
            foreach (var intervals in _availability) intervals.Clear();
            _gameOnlyFrom = null;
            Resize(seconds, game, mic, stableMix);
        }
        Log.Info("Buffer", $"Арена звука (AAC): {CapacityBytes / 1024} КБ на {seconds} сек");
    }

    /// <summary>Сохраняем историю выключенной дорожки, пока она входит в окно
    /// повтора. При одном источнике игра и стереосмесь занимают одно кольцо.</summary>
    public void Resize(int seconds, bool game, bool mic, bool stableMix = false)
    {
        lock (_sync)
        {
            ResizeLocked(seconds, game, mic, (game && mic) || stableMix && (game || mic));
        }
    }

    // Завершение сохранения меняет только длину. За это время пользователь
    // мог поменять устройства, а кодер — остановиться или ещё не запуститься.
    internal void ResizeWindow(int seconds)
    {
        lock (_sync)
        {
            if (_maxDurationTicks == seconds * TimeSpan.TicksPerSecond) return;
            ResizeLocked(seconds, _active[(int)AudioTrackKind.Game], _active[(int)AudioTrackKind.Mic],
                _active[(int)AudioTrackKind.Mixed]);
        }
    }

    private void ResizeLocked(int seconds, bool game, bool mic, bool mixed)
    {
        const int g = (int)AudioTrackKind.Game, m = (int)AudioTrackKind.Mic, mix = (int)AudioTrackKind.Mixed;
        long ticks = seconds * TimeSpan.TicksPerSecond + SlackTicks;
        long? newest = _tracks.Max(t => t?.NewestPts);
        long cutoff = newest - ticks ?? long.MinValue;
        Track? oldGame = _tracks[g], oldMix = _tracks[mix];
        bool shared = oldGame is not null && ReferenceEquals(oldGame, oldMix);
        bool inheritGame = mixed && (shared || game && (oldMix is null || !mic && _gameOnlyFrom <= cutoff));

        var nextGame = Rebuild(oldGame, game, StereoBitrate);
        var nextMic = Rebuild(_tracks[m], mic, MonoBitrate);
        // Пока в смеси мог быть голос, её кольцо никогда не становится кольцом игры.
        // При подключении микрофона отделяем смесь до прихода первого пакета.
        var nextMix = (inheritGame && game && !mic) || (!mixed && shared)
            ? nextGame
            : Rebuild(inheritGame ? oldGame : oldMix, mixed, StereoBitrate, forceCopy: inheritGame);

        if (inheritGame) CopyGameAvailabilityToMix();
        else if (mixed && oldMix is not null && oldGame is not null && _gameOnlyFrom is long from)
        {
            // После старой смеси с голосом до повторного включения мог писаться
            // только игровой звук. Добавляем лишь его хвост после последней смеси.
            AppendGameOnlyTail(oldGame, nextMix!, Math.Max(cutoff, from));
        }

        _tracks[g] = nextGame;
        _tracks[m] = nextMic;
        _tracks[mix] = nextMix;
        _active[g] = game;
        _active[m] = mic;
        _active[mix] = mixed;
        _maxDurationTicks = ticks - SlackTicks;
        foreach (var intervals in _availability) intervals.RemoveAll(r => r.End <= cutoff);

        Track? Rebuild(Track? old, bool wanted, int bitrate, bool forceCopy = false)
        {
            if (!wanted)
            {
                if (old?.NewestPts is not long last || last < cutoff) return null;
                if (old.WindowTicks <= ticks) return old;
            }
            if (old?.WindowTicks == ticks && !forceCopy) return old;
            var track = new Track(bitrate, ticks);
            old?.CopyTo(track, cutoff);
            return track;
        }
    }

    private void CopyGameAvailabilityToMix()
    {
        // Данные могут разделять одно кольцо, но интервалы независимы:
        // отключение одной дорожки не должно закрыть другую.
        var mixed = _availability[(int)AudioTrackKind.Mixed];
        mixed.Clear();
        mixed.AddRange(_availability[(int)AudioTrackKind.Game]);
    }

    private void AppendGameOnlyTail(Track game, Track mixed, long from)
    {
        var previous = _availability[(int)AudioTrackKind.Mixed];
        if (previous.Count > 0) from = Math.Max(from, previous[^1].End);
        if (game.NewestPts is not long last || last < from) return;
        foreach (var range in _availability[(int)AudioTrackKind.Game])
        {
            if (range.End <= from) continue;
            previous.Add((Math.Max(range.Start, from), range.End));
        }
        game.CopyTo(mixed, from);
    }

    public void Add(AudioTrackKind kind, ReadOnlySpan<byte> frame, long ptsTicks)
    {
        lock (_sync)
        {
            var track = _tracks[(int)kind];
            if (track is null || !_active[(int)kind]) return;
            if (kind == AudioTrackKind.Mixed && ReferenceEquals(track, _tracks[(int)AudioTrackKind.Game])) return;
            track.Add(frame, ptsTicks);
            long cutoff = ptsTicks - _maxDurationTicks - SlackTicks;
            track.EvictBefore(cutoff);
            // Старая смесь с голосом нужна лишь пока попадает в окно. Затем
            // оба выхода кодировщика игры снова могут пользоваться одним кольцом.
            const int mix = (int)AudioTrackKind.Mixed;
            if (kind == AudioTrackKind.Game && _active[mix] && !_active[(int)AudioTrackKind.Mic] &&
                _gameOnlyFrom <= cutoff && !ReferenceEquals(track, _tracks[mix]))
            {
                CopyGameAvailabilityToMix();
                _tracks[mix] = track;
            }
            for (int i = 0; i < _tracks.Length; i++)
                if (!_active[i] && _tracks[i]?.NewestPts < cutoff) _tracks[i] = null;
        }
    }

    /// <summary>
    /// Кадры в интервале [fromTicks, toTicks] отдельной копией по каждой дорожке.
    /// Первый кадр — ближайший к <paramref name="fromTicks"/>: погрешность не больше
    /// половины кадра (10 мс), на слух не отличима.
    /// </summary>
    public AudioSnapshot Snapshot(long fromTicks, long toTicks, Func<AudioTrackKind, byte[]?>? silence = null) =>
        SnapshotCore(fromTicks, toTicks, silence, null, clip: false);

    // В отличие от запроса пакетов по PTS, граница клипа — начало следующего кадра.
    // После перезапуска AAC дорожка снова непрерывна в MP4, поэтому ограничиваем
    // не только исходные метки, но и фактическую длину после склейки и заполнения пауз.
    internal AudioSnapshot SnapshotForClip(long fromTicks, long endExclusive, Func<AudioTrackKind, byte[]?>? silence,
        IReadOnlyCollection<AudioTrackKind> selected) =>
        SnapshotCore(fromTicks, endExclusive, silence, selected, clip: true);

    private AudioSnapshot SnapshotCore(long fromTicks, long toTicks, Func<AudioTrackKind, byte[]?>? silence,
        IReadOnlyCollection<AudioTrackKind>? selected, bool clip)
    {
        if (clip && fromTicks >= toTicks) return AudioSnapshot.Empty;
        var result = new List<AudioTrackSnapshot>();
        lock (_sync)
        {
            for (int k = 0; k < _tracks.Length; k++)
            {
                var track = _tracks[k];
                if (track is null || selected is not null && !selected.Contains((AudioTrackKind)k)) continue;
                var plan = ExpectedInterval(k, fromTicks, toTicks);
                long end = clip ? plan?.End ?? toTicks : toTicks;
                var (frames, first) = track.Copy(fromTicks, clip ? end - 1 : end,
                    (AudioTrackKind)k, silence?.Invoke((AudioTrackKind)k));
                if (clip)
                {
                    while (frames.Count > 0 && first + ExactTicks(frames.Count - 1) >= end)
                        frames.RemoveAt(frames.Count - 1);
                }
                result.Add(new AudioTrackSnapshot((AudioTrackKind)k, frames, first)
                {
                    ExpectedStartTicks = plan?.Start, ExpectedEndTicks = plan?.End
                });
            }
        }
        return new AudioSnapshot(result);
    }

    /// <summary>Закрывает ожидаемый интервал до появления новых источников.</summary>
    internal void SuspendSources(long ticks)
    {
        lock (_sync)
        {
            Array.Clear(_active);
            NoteSourceChange(ticks);
        }
    }

    internal void NoteSourceChange(long ticks)
    {
        lock (_sync)
        {
            for (int i = 0; i < _tracks.Length; i++)
            {
                var intervals = _availability[i];
                intervals.RemoveAll(r => r.End <= ticks - _maxDurationTicks - SlackTicks);
                bool wasActive = intervals.Count > 0 && intervals[^1].End == long.MaxValue;
                if (_active[i] == wasActive) continue;
                if (_active[i]) intervals.Add((ticks, long.MaxValue));
                else
                {
                    long end = _tracks[i]?.NewestPts + FrameTicks ?? ticks;
                    intervals[^1] = (intervals[^1].Start, Math.Min(end, ticks));
                }
            }
            if (_active[(int)AudioTrackKind.Mic]) _gameOnlyFrom = null;
            else if (_active[(int)AudioTrackKind.Game]) _gameOnlyFrom ??= ticks;
        }
    }

    private (long Start, long End)? ExpectedInterval(int index, long from, long to)
    {
        long start = long.MaxValue, end = long.MinValue;
        foreach (var interval in _availability[index])
        {
            if (interval.Start >= to || interval.End <= from) continue;
            start = Math.Min(start, Math.Max(from, interval.Start));
            end = Math.Max(end, Math.Min(to, interval.End));
        }
        return end > start ? (start, end) : null;
    }

    internal bool ExpectedIn(AudioTrackKind kind, long from, long to)
    {
        lock (_sync)
        {
            int index = (int)kind;
            return ExpectedInterval(index, from, to) is not null;
        }
    }

    public long? NewestPts(AudioTrackKind kind)
    {
        lock (_sync) return _tracks[(int)kind]?.NewestPts;
    }

    /// <summary>Забыть накопленное, сохранив кольца.</summary>
    public void Clear()
    {
        lock (_sync) foreach (var t in _tracks) t?.Reset();
    }

    /// <summary>Отпустить кольца целиком: конвейер остановлен.</summary>
    public void Release()
    {
        lock (_sync)
        {
            Array.Clear(_tracks);
            Array.Clear(_active);
            _maxDurationTicks = 0;
            _gameOnlyFrom = null;
            foreach (var intervals in _availability) intervals.Clear();
        }
    }

    /// <summary>Кольцо одной дорожки: байты кадров вплотную и кольцо записей о них.</summary>
    private sealed class Track
    {
        private readonly record struct Entry(long Pts, int Offset, int Length, int Total);

        private readonly byte[] _data;
        private Entry[] _entries = new Entry[4096];
        private int _head, _count;
        private int _tail;

        public long Used { get; private set; }
        public long Capacity => _data.Length;
        public long? NewestPts => _count > 0 ? At(_count - 1).Pts : null;

        public long WindowTicks { get; }

        public Track(int bitrate, long ticks)
        {
            WindowTicks = ticks;
            _data = new byte[TrackCapacityBytes(bitrate, ticks)];
        }

        private ref Entry At(int i) => ref _entries[(_head + i) % _entries.Length];

        public void Add(ReadOnlySpan<byte> frame, long pts)
        {
            if (frame.Length == 0 || frame.Length > _data.Length / 4) return;

            // pad и need зависят от _tail, а RemoveFirst, опустошая кольцо, сбрасывает
            // _tail в 0. Поэтому пересчитываем их после КАЖДОГО вытеснения: иначе
            // запись пошла бы по смещению от старого хвоста, а довесок на стыке
            // кольца — впустую добавлен к Used (учёт ёмкости разъезжался). Кадр
            // ограничен четвертью ёмкости, поэтому в пустое кольцо он влезает всегда.
            int pad, need;
            while (true)
            {
                pad = _tail + frame.Length <= _data.Length ? 0 : _data.Length - _tail;
                need = pad + frame.Length;
                if (_count == 0 || Used + need <= _data.Length) break;
                RemoveFirst();
            }

            int start = (_tail + pad) % _data.Length;
            frame.CopyTo(_data.AsSpan(start));
            _tail = (start + frame.Length) % _data.Length;
            Used += need;

            if (_count == _entries.Length)
            {
                var bigger = new Entry[_entries.Length * 2];
                for (int i = 0; i < _count; i++) bigger[i] = At(i);
                _entries = bigger;
                _head = 0;
            }
            _entries[(_head + _count) % _entries.Length] = new Entry(pts, start, frame.Length, need);
            _count++;
        }

        public void EvictBefore(long pts)
        {
            while (_count > 1 && At(0).Pts < pts) RemoveFirst();
        }

        private void RemoveFirst()
        {
            Used -= At(0).Total;
            _head = (_head + 1) % _entries.Length;
            _count--;
            if (_count == 0) { _tail = 0; Used = 0; }
        }

        public void Reset()
        {
            _head = _count = _tail = 0;
            Used = 0;
        }

        /// <summary>Переписать все кадры в другое кольцо (оно само вытеснит лишнее).</summary>
        public void CopyTo(Track target, long from)
        {
            for (int i = 0; i < _count; i++)
            {
                ref Entry e = ref At(i);
                if (e.Pts < from) continue;
                target.Add(_data.AsSpan(e.Offset, e.Length), e.Pts);
            }
        }

        /// <summary>
        /// Кадры интервала подряд. Кадры в MP4 идут без меток времени, поэтому
        /// разрыв в звуке (перезапуск звука при смене устройства, отставание
        /// микшера) заполняется кадрами тишины <paramref name="silence"/> — иначе
        /// весь звук после разрыва съехал бы назад. При недоступном кодере
        /// используется пустой AAC-LC пакет, один на все интервалы тишины.
        /// Кадры, налезающие на уже взятые (новый отсчёт кодера чуть раньше конца
        /// старого), пропускаются.
        /// </summary>
        public (List<byte[]> Frames, long FirstPts) Copy(long from, long to, AudioTrackKind kind, byte[]? silence)
        {
            var frames = new List<byte[]>();
            long first = 0;
            for (int i = 0; i < _count; i++)
            {
                ref Entry e = ref At(i);
                if (e.Pts + FrameTicks / 2 < from) continue;
                if (e.Pts > to) break;

                if (frames.Count > 0)
                {
                    long expected = first + ExactTicks(frames.Count);
                    long gap = e.Pts - expected;
                    if (gap < -FrameTicks / 2) continue;               // налезает на взятое
                    if (gap > FrameTicks / 2)
                    {
                        if (gap > WindowTicks)
                            throw new InvalidDataException("Пауза AAC длиннее выделенного окна повтора");
                        silence ??= SilentAccessUnit(kind);
                        int missing = checked((int)Math.Round(gap * 48_000.0 / (1024 * TimeSpan.TicksPerSecond)));
                        for (int m = 0; m < missing; m++) frames.Add(silence);
                    }
                }
                if (frames.Count == 0) first = e.Pts;
                frames.Add(_data.AsSpan(e.Offset, e.Length).ToArray());
            }
            return (frames, first);
        }
    }
}
