using Vortice.Direct3D11;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Сколько времени стадии конвейера занимают У ВИДЕОКАРТЫ, а не у процессора.
///
/// ЗАЧЕМ. Замеры в <see cref="PipelineProbe"/> сделаны секундомером на потоке, и
/// меряют они ровно одно: сколько длилась постановка команд в очередь видеокарты.
/// Сама работа выполняется позже и асинхронно, поэтому в логе годами стояли нули
/// вроде «NV12 0,1 мс» на преобразовании кадра 2560x1440 — цифра честная, но не о
/// том. Спор «нужна ли третья копия кадра» по ней решить нельзя.
///
/// Здесь метки ставит сама видеокарта. Порядок такой:
///
/// • запрос TimestampDisjoint оборачивает кадр и говорит частоту счётчика, а также
///   признак Disjoint — за время кадра частота менялась, и разности бессмысленны;
/// • запросы Timestamp между стадиями дают сами отсчёты.
///
/// Результат нельзя читать в том же кадре: видеокарта отстаёт от процессора, и
/// ожидание ответа свело бы на нет всю асинхронность. Поэтому слоты идут кольцом,
/// а забираем мы готовое из слотов постарше.
///
/// Замер стоит недорого, но не бесплатно, поэтому меряется не каждый кадр, а один
/// из <see cref="SampleEveryNthFrame"/>.
/// </summary>
public sealed class GpuStageTimer : IDisposable
{
    /// <summary>Какой кадр из скольких попадает под замер.</summary>
    private const int SampleEveryNthFrame = 30;

    /// <summary>
    /// Сколько замеров живёт одновременно. Видеокарта отстаёт на кадр-другой,
    /// четырёх слотов хватает, чтобы ни разу не ждать её ответа.
    /// </summary>
    private const int Slots = 4;

    /// <summary>По две метки на стадию: ожидание ключа между стадиями не входит в копию.</summary>
    public const int StageConvert = 0;
    public const int StageCopyToPool = 1;
    private const int StageCount = 2;
    private const int MarkCount = StageCount * 2;

    private sealed class Measurement
    {
        public ID3D11Query? Disjoint;
        public readonly ID3D11Query?[] Marks = new ID3D11Query?[MarkCount];
        public bool InFlight;
        public int Filled;
    }

    private readonly Measurement[] _slots = new Measurement[Slots];
    private readonly object _sync = new();

    private readonly double[] _total = new double[StageCount];
    private readonly double[] _peak = new double[StageCount];
    private int _samples;
    private readonly Encoding.LatencyStats _poolCopyTime = new();
    internal Encoding.LatencyStats.Summary TakePoolCopyTime() => _poolCopyTime.Take();

    private int _frame;
    private int _next;
    private Measurement? _open;
    private bool _unavailable;

    public GpuStageTimer(ID3D11Device device)
    {
        try
        {
            for (int i = 0; i < Slots; i++)
            {
                var measurement = new Measurement
                {
                    Disjoint = device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint))
                };
                _slots[i] = measurement;
                for (int mark = 0; mark < MarkCount; mark++)
                    measurement.Marks[mark] = device.CreateQuery(new QueryDescription(QueryType.Timestamp));
            }
        }
        catch (Exception ex)
        {
            // Запросы времени не обязаны поддерживаться. Без них конвейер работает
            // как работал, просто в логе не будет времён видеокарты.
            Logging.Log.Info("Probe", $"Таймеры видеокарты недоступны: {ex.Message}");
            Dispose();
        }
    }

    /// <summary>
    /// Открыть замер на этот кадр. Возвращает false, если кадр не под замером или
    /// свободных слотов нет — тогда метки ставить не нужно.
    /// </summary>
    public bool BeginFrame(ID3D11DeviceContext context)
    {
        if (_unavailable) return false;
        if (++_frame % SampleEveryNthFrame != 0) return false;

        lock (_sync)
        {
            if (_unavailable || _open is not null) return false;
            try
            {
                Measurement slot = _slots[_next];
                // При занятом кольце EndFrame не вызовут. Проверяем готовность здесь,
                // иначе после одной долгой задержки замеры прекратятся до перезапуска.
                if (slot.InFlight) CollectLocked(context);
                if (slot.InFlight) return false;
                _next = (_next + 1) % Slots;
                context.Begin(slot.Disjoint!);
                context.End(slot.Marks[0]!);
                slot.Filled = 1;
                _open = slot;
                return true;
            }
            catch (Exception ex)
            {
                Logging.Log.Info("Probe", $"Таймер видеокарты не открылся: {ex.Message}");
                _unavailable = true;
                return false;
            }
        }
    }

    /// <summary>Отметить конец стадии. Звать в том же порядке, что и стадии.</summary>
    public void Mark(ID3D11DeviceContext context)
    {
        lock (_sync)
        {
            if (_unavailable || _open is null || _open.Filled is < 0 or >= MarkCount) return;
            try
            {
                context.End(_open.Marks[_open.Filled]!);
                _open.Filled++;
            }
            catch (Exception ex)
            {
                _open.Filled = -1; // Закроем парный Disjoint в EndFrame и отбросим этот замер.
                Logging.Log.Warn("Probe", $"Метка времени видеокарты недоступна: {ex.Message}");
            }
        }
    }

    /// <summary>Закрыть замер кадра и забрать всё, что видеокарта успела посчитать.</summary>
    public void EndFrame(ID3D11DeviceContext context)
    {
        lock (_sync)
        {
            if (_unavailable) return;
            try
            {
                if (_open is not null)
                {
                    context.End(_open.Disjoint!);
                    if (_open.Filled < 0) { _unavailable = true; return; }
                    _open.InFlight = _open.Filled == MarkCount;
                }
                CollectLocked(context);
            }
            catch (Exception ex)
            {
                // Не прерываем саму запись из-за необязательного измерения.
                _unavailable = true;
                Logging.Log.Warn("Probe", $"Замеры видеокарты отключены: {ex.Message}");
            }
            finally { _open = null; }
        }
    }

    private static bool Ready(SharpGen.Runtime.Result result)
    {
        result.CheckError();
        return result == SharpGen.Runtime.Result.Ok; // S_FALSE — результат ещё не готов.
    }

    private unsafe void CollectLocked(ID3D11DeviceContext context)
    {
        // Буфер под метки один на весь обход: stackalloc внутри цикла растил бы
        // стек на каждой итерации до выхода из метода.
        Span<ulong> marks = stackalloc ulong[MarkCount];
        foreach (Measurement slot in _slots)
        {
            if (!slot.InFlight) continue;

            QueryDataTimestampDisjoint disjoint;
            // DoNotFlush: ждать видеокарту нельзя, мы на горячем пути. Ответ ещё не
            // готов — это S_FALSE, а не ошибка; заберём в следующий раз.
            if (!Ready(context.GetData(slot.Disjoint!, new IntPtr(&disjoint),
                                (uint)sizeof(QueryDataTimestampDisjoint),
                                AsyncGetDataFlags.DoNotFlush)))
                continue;

            slot.InFlight = false;
            if (disjoint.Disjoint || disjoint.Frequency == 0) continue;  // частота плыла

            marks.Clear();
            bool complete = true;
            for (int i = 0; i < MarkCount && complete; i++)
            {
                ulong value;
                complete = Ready(context.GetData(slot.Marks[i]!, new IntPtr(&value), sizeof(ulong),
                                           AsyncGetDataFlags.DoNotFlush));
                marks[i] = value;
            }
            if (!complete) continue;

            for (int stage = 0; stage < StageCount; stage++)
            {
                int start = stage * 2;
                if (marks[start + 1] < marks[start]) continue;
                double ms = (marks[start + 1] - marks[start]) * 1000.0 / disjoint.Frequency;
                if (stage == StageCopyToPool) _poolCopyTime.Add(ms);
                _total[stage] += ms;
                if (ms > _peak[stage]) _peak[stage] = ms;
            }
            _samples++;
        }
    }

    /// <summary>Отчёт за окно и сброс накопленного. Пустая строка — замеров не было.</summary>
    public string TakeReport()
    {
        lock (_sync)
        {
            if (_samples == 0) return "";

            string report =
                $"Время видеокарты (среднее/пик мс, {_samples} замеров): " +
                $"NV12 {_total[StageConvert] / _samples:F2}/{_peak[StageConvert]:F2}, " +
                $"копия в пул {_total[StageCopyToPool] / _samples:F2}/{_peak[StageCopyToPool]:F2} " +
                "(GPU-метки вокруг CopyResource; ожидание ключа измеряется отдельно на CPU)";

            Array.Clear(_total);
            Array.Clear(_peak);
            _samples = 0;
            return report;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            // Сначала закрываем открытый замер: без этого Mark на уже освобождённом
            // запросе ушёл бы в мёртвый объект.
            _unavailable = true;
            _open = null;

            foreach (Measurement slot in _slots)
            {
                if (slot is null) continue;
                slot.InFlight = false;
                slot.Disjoint?.Dispose();
                for (int i = 0; i < MarkCount; i++) slot.Marks[i]?.Dispose();
            }
            Array.Clear(_slots);
        }
    }
}
