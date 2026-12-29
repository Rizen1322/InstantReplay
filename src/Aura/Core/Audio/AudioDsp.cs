namespace Aura.Core.Audio;

/// <summary>
/// Пиковый лимитер с просмотром вперёд.
///
/// ЗАЧЕМ. Раньше звук игры и микрофона складывались с жёстким обрезанием по краям
/// шкалы: громкая сцена плюс голос — и вершины волны срезались, на слух это хрип.
/// Лимитер заранее видит пик (задержка в 2 мс — на записи она незаметна: шкала
/// звука и так идёт с задержкой, а время блоков от этого не меняется) и плавно
/// опускает громкость ровно настолько, чтобы пик прошёл, потом так же плавно
/// возвращает её. Жёсткое ограничение осталось только последней страховкой.
///
/// Общая задержка в 96 кадров PCM (2 мс при 48 кГц) учтена в PTS микшера.
/// При сведении файла начальная задержка отбрасывается, хвост дочитывается.
/// </summary>
public sealed class Limiter
{
    // Потолок отсчётов PCM около −1 дБFS. У восстановленной после AAC волны
    // пики могут отличаться, это не ограничение межотсчётных пиков.
    private const float Threshold = 0.891f;
    public const int LookaheadFrames = 96;      // 2 мс при 48 кГц

    private readonly int _channels;
    private readonly float[] _delay;            // кольцо задержки, чередование каналов
    private int _delayPos;
    private readonly float[] _required = new float[LookaheadFrames]; // нужное усиление по кадрам окна
    private float _target = 1f; // минимум по текущему окну
    private float _gain = 1f;
    private readonly float _attack;
    private readonly float _release;

    /// <summary>Самое глубокое снижение с прошлого чтения (для лога), 1 — не срабатывал.</summary>
    public float MinGain { get; set; } = 1f;

    public Limiter(int channels, int sampleRate = AudioTimeline.Rate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        _channels = channels;
        _delay = new float[checked(LookaheadFrames * channels)];
        Array.Fill(_required, 1f);
        _attack = 1f - MathF.Exp(-4f / LookaheadFrames);          // успевает за окно просмотра
        _release = 1f - MathF.Exp(-1f / (0.150f * sampleRate));   // 150 мс
    }

    /// <summary>Обработать блок на месте.</summary>
    public void Process(Span<float> samples, int frames)
    {
        for (int f = 0; f < frames; f++)
        {
            int at = f * _channels;
            float peak = 0;
            for (int c = 0; c < _channels; c++)
            {
                ref float sample = ref samples[at + c];
                if (!float.IsFinite(sample)) sample = 0;
                float a = MathF.Abs(sample);
                if (a > peak) peak = a;
            }
            float outgoing = _required[_delayPos];
            float incoming = peak > Threshold ? Threshold / peak : 1f;
            _required[_delayPos] = incoming;

            // Полный проход нужен, только когда из окна уходит прежний минимум
            // и новый сэмпл не заменяет его таким же или более сильным снижением.
            if (incoming <= _target) _target = incoming;
            else if (outgoing == _target)
            {
                _target = incoming;
                for (int i = 0; i < LookaheadFrames; i++)
                    if (_required[i] < _target) _target = _required[i];
            }

            _gain += (_target - _gain) * (_target < _gain ? _attack : _release);
            // Выходящий кадр уже покинул скользящее окно. Если за время атаки
            // усиление не успело снизиться, опускаем его для обоих каналов сразу.
            _gain = Math.Min(_gain, outgoing);
            if (_gain < MinGain) MinGain = _gain;

            int slot = _delayPos * _channels;
            for (int c = 0; c < _channels; c++)
            {
                float delayed = _delay[slot + c];
                _delay[slot + c] = samples[at + c];
                samples[at + c] = Math.Clamp(delayed * _gain, -Threshold, Threshold);
            }
            _delayPos = (_delayPos + 1) % LookaheadFrames;
        }
    }
}

/// <summary>
/// Push-to-talk по времени звука, а не по времени обработки.
///
/// Микшер сводит звук с отставанием в 200 мс (MixLagTicks). Если бы он смотрел,
/// зажата ли клавиша прямо сейчас, микрофон открывался бы на 200 мс позже нажатия
/// и глотал начало фразы. Поэтому нажатия запоминаются со временем QPC, и для
/// каждого блока спрашивается, была ли клавиша зажата в его момент.
///
/// После отпускания микрофон держится ещё 200 мс: клавишу обычно отпускают, не
/// договорив последний слог. У Discord для этого та же задержка отпускания.
/// </summary>
public sealed class PushToTalkGate
{
    public const long ReleaseHoldTicks = 2_000_000;
    private static readonly long KeepTicks = 20 * 10_000_000L;

    private readonly object _sync = new();
    private readonly List<(long Ticks, bool Down)> _events = [];

    public void Set(bool down, long ticks)
    {
        lock (_sync)
        {
            // По времени, а не по порядку прихода: отметки идут из разных потоков
            int at = _events.Count;
            while (at > 0 && _events[at - 1].Ticks > ticks) at--;
            if (at > 0 && _events[at - 1].Down == down) return;
            _events.Insert(at, (ticks, down));
            // Старое не нужно: микшер отстаёт на доли секунды, а не на минуты.
            // Последнее событие до окна храним, оно задаёт состояние в его начале.
            while (_events.Count > 1 && _events[1].Ticks < ticks - KeepTicks) _events.RemoveAt(0);
        }
    }

    /// <summary>
    /// Открыт ли микрофон в момент <paramref name="ticks"/>: клавиша зажата или
    /// отпущена меньше <see cref="ReleaseHoldTicks"/> назад.
    ///
    /// Раньше было «зажата сейчас или 200 мс назад». Для короткого нажатия это
    /// не хвост после отпускания: при нажатии 100 мс и отпускании 150 мс микрофон
    /// закрывался на 175–225 мс и снова открывался на 300–325 мс (те моменты, где
    /// 200 мс назад клавиша была зажата). Хвост считается от самого отпускания.
    /// </summary>
    public bool IsOpenAt(long ticks)
    {
        lock (_sync)
        {
            int last = -1;
            for (int i = 0; i < _events.Count && _events[i].Ticks <= ticks; i++) last = i;
            if (last < 0) return false;
            var (at, down) = _events[last];
            // Хвост только у настоящего отпускания: перед ним было нажатие
            return down || (last > 0 && ticks - at < ReleaseHoldTicks);
        }
    }

    public void Clear()
    {
        lock (_sync) _events.Clear();
    }
}

/// <summary>
/// Шумовой гейт микрофона: два порога с зазором и удержание (перенесён из прежнего
/// микшера без изменения поведения).
/// </summary>
public sealed class NoiseGate
{
    private const float HysteresisDb = 6f;
    private const int HoldBlocks = 25;

    private float _envelope;
    private int _hold;

    public float Process(ReadOnlySpan<float> block, float thresholdDb)
    {
        double sum = 0;
        foreach (float v in block) sum += v * v;
        float rms = (float)Math.Sqrt(sum / Math.Max(1, block.Length));

        float clamped = Math.Clamp(thresholdDb, -70f, -10f);
        float openLevel = MathF.Pow(10, clamped / 20f);
        float closeLevel = MathF.Pow(10, (clamped - HysteresisDb) / 20f);

        if (rms > openLevel) _hold = HoldBlocks;
        else if (rms < closeLevel) _hold = Math.Max(0, _hold - 1);

        float target = _hold > 0 ? 1f : 0f;
        float coef = target > _envelope ? 0.6f : 0.06f;
        _envelope += (target - _envelope) * coef;
        return _envelope;
    }
}
