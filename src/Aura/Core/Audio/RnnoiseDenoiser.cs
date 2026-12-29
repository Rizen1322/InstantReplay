using System.Runtime.InteropServices;
using Aura.Core.Logging;

namespace Aura.Core.Audio;

/// <summary>
/// Шумоподавление микрофона нейросетью RNNoise (Xiph, BSD-3; та же, что в OBS),
/// собранной в Aura.Media64.dll.
///
/// ЗАЧЕМ. Шумовой гейт умеет только одно — молчать, когда тихо. Вентилятор, гул
/// блока питания и клавиатура никуда не деваются, пока человек говорит, а в паузах
/// гейт хлопает. RNNoise вычитает шум из самого голоса и в паузах оставляет
/// ровную тишину без щелчков. Работает кадрами по 10 мс при 48 кГц — ровно блок
/// микшера — и стоит около процента одного ядра.
/// </summary>
internal sealed partial class RnnoiseDenoiser : IDisposable
{
    private const string Dll = "Aura.Media64.dll";
    public const int FrameSize = 480;

    [LibraryImport(Dll, EntryPoint = "rnnoise_create")]
    private static partial IntPtr Create(IntPtr model);

    [LibraryImport(Dll, EntryPoint = "rnnoise_destroy")]
    private static partial void Destroy(IntPtr state);

    [LibraryImport(Dll, EntryPoint = "rnnoise_process_frame")]
    private static unsafe partial float Process(IntPtr state, float* output, float* input);

    private IntPtr _state;
    private readonly float[] _in = new float[FrameSize];
    private readonly float[] _out = new float[FrameSize];

    /// <summary>Вероятность голоса в последнем блоке (0..1).</summary>
    public float VoiceProbability { get; private set; }

    private RnnoiseDenoiser(IntPtr state) => _state = state;

    /// <summary>Создать; null — библиотеки нет (тогда микрофон пишется без шумодава).</summary>
    public static RnnoiseDenoiser? TryCreate()
    {
        try
        {
            IntPtr state = Create(IntPtr.Zero);
            return state == IntPtr.Zero ? null : new RnnoiseDenoiser(state);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Log.Warn("Audio", $"Шумоподавление RNNoise недоступно: {ex.Message}");
            return null;
        }
    }

    /// <summary>Обработать блок моно 10 мс на месте (значения в диапазоне ±1).</summary>
    public unsafe void ProcessBlock(Span<float> mono)
    {
        if (_state == IntPtr.Zero || mono.Length != FrameSize) return;
        // RNNoise обучена на отсчётах в шкале 16-битного звука
        for (int i = 0; i < FrameSize; i++) _in[i] = mono[i] * 32768f;
        fixed (float* input = _in)
        fixed (float* output = _out)
            VoiceProbability = Process(_state, output, input);
        for (int i = 0; i < FrameSize; i++) mono[i] = _out[i] / 32768f;
    }

    public void Dispose()
    {
        var state = Interlocked.Exchange(ref _state, IntPtr.Zero);
        if (state != IntPtr.Zero) Destroy(state);
    }
}

/// <summary>
/// RNNoise возвращает предыдущий блок. Задержка микшера позволяет прочитать
/// следующий блок заранее и сопоставить результат с текущим блоком игры.
/// </summary>
internal sealed class MicrophoneFilter : IDisposable
{
    private const int Frames = RnnoiseDenoiser.FrameSize;
    private readonly float[] _filtered = new float[Frames];
    private RnnoiseDenoiser? _filter;
    private AudioTimeline? _line;
    private long _nextPosition = -1;
    private bool _enabled;

    public void Read(AudioTimeline line, long position, Span<float> mic, bool enabled)
    {
        if (position != _nextPosition || _line != line)
        {
            Reset();
            _line = line;
        }
        _nextPosition = position + Frames;
        bool switching = _enabled != enabled;
        // В установившемся режиме RNNoise уже получил текущий блок при прошлом
        // вызове. Повторное чтение исказило бы статистику нехватки входных данных.
        if (switching || _filter == null) line.Read(position, mic, Frames);
        if (!_enabled && !enabled) return;
        if (switching && enabled)
        {
            _filter = RnnoiseDenoiser.TryCreate();
            if (_filter == null) Log.Warn("Audio", "RNNoise недоступен, использую исходный сигнал");
            else
            {
                mic.CopyTo(_filtered);
                _filter.ProcessBlock(_filtered); // прогрев, результат относится к предыдущим 10 мс
            }
        }
        _enabled = enabled;
        if (_filter == null) return;
        line.Read(_nextPosition, _filtered, Frames);
        _filter.ProcessBlock(_filtered);
        if (!switching) _filtered.CopyTo(mic);
        else
        {
            for (int i = 0; i < Frames; i++)
            {
                float fraction = (i + 1f) / Frames;
                float wet = enabled ? fraction : 1 - fraction;
                mic[i] += (_filtered[i] - mic[i]) * wet;
            }
            if (!enabled) Reset();
        }
    }

    private void Reset()
    {
        _filter?.Dispose();
        _filter = null;
        _enabled = false;
    }

    public void Dispose() => Reset();
}
