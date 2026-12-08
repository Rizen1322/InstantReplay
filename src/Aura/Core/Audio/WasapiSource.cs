using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Aura.Core.Logging;

namespace Aura.Core.Audio;

/// <summary>
/// Источник звука WASAPI (звук системы через loopback или микрофон), который кладёт
/// пакеты на <see cref="AudioTimeline"/> по их настоящему времени.
///
/// Свой цикл захвата вместо WasapiCapture из NAudio: тот отдаёт байты без меток
/// времени, а без них звук нельзя положить точно рядом с кадрами видео. Здесь
/// каждый пакет берётся вместе с u64QPCPosition — моментом, когда его первый кадр
/// прозвучал (loopback) или был записан (микрофон), — в тех же 100-нс тиках QPC,
/// что и время кадров захвата экрана.
/// </summary>
public sealed class WasapiSource : IDisposable
{
    private readonly MMDevice? _device;
    private readonly AudioClient _client;
    private readonly AudioCaptureClient _capture;
    private readonly WaveFormat _format;
    private readonly AudioTimeline _timeline;
    private readonly EventWaitHandle _packetReady = new(false, EventResetMode.AutoReset);
    private readonly Thread _thread;
    private readonly string _name;
    private readonly bool _loopback;
    private volatile bool _running = true;
    private volatile bool _hasFailed;

    // Матрица приведения каналов устройства к каналам шкалы
    private readonly float[] _matrix;   // [выходной канал * входных каналов + входной]
    private readonly int _inChannels;
    private float[] _converted = new float[4096];
    private readonly WasapiTimestampGuard _timestampGuard = new();
    private readonly LoopbackSilenceWatchdog _silenceWatchdog = new();
    private bool _meterUnavailable;
    private long _lastHealthCheckMs = Environment.TickCount64;
    private float _healthWindowPeak;

    private readonly object _statsSync = new();
    private long _minutePackets;
    private long _minuteSilentPackets;
    private int _minuteRebases;
    private long _lastSkewMs;
    private long _lastOffsetMs;
    private float _minutePeak;

    /// <summary>Процесс, чей звук пишется; null — весь звук устройства.</summary>
    public int? ProcessId { get; }

    /// <summary>Идентификатор конечного устройства WASAPI; null — захват процесса.</summary>
    public string? DeviceId { get; }

    public event Action<Exception>? Failed;

    internal bool HasFailed => _hasFailed;

    /// <summary>Устройство воспроизводит звук, но loopback отдаёт тишину.</summary>
    public event Action<float>? SilentLoopbackDetected;

    public WasapiSource(bool loopback, string? deviceId, AudioTimeline timeline)
    {
        try
        {
            _loopback = loopback;
            _timeline = timeline;
            using var enumerator = new MMDeviceEnumerator();
            var flow = loopback ? DataFlow.Render : DataFlow.Capture;
            // Keep an explicit selection unavailable until that device returns.
            _device = deviceId is not null ? enumerator.GetDevice(deviceId) :
                enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            DeviceId = _device.ID;
            _name = $"{(loopback ? "loopback" : "mic")} {_device.FriendlyName}";

            _client = _device.AudioClient;
            _format = _client.MixFormat;
            _inChannels = _format.Channels;
            _matrix = BuildMatrix(_inChannels, timeline.Channels);

            var flags = AudioClientStreamFlags.EventCallback;
            if (loopback) flags |= AudioClientStreamFlags.Loopback;
            // 100 мс буфера устройства: пакеты забираем по событию, но под нагрузкой
            // игры поток может проснуться с опозданием — запас не даёт потерять звук.
            _client.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, _format, Guid.Empty);
            _client.SetEventHandle(_packetReady.SafeWaitHandle.DangerousGetHandle());
            _capture = _client.AudioCaptureClient;

            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = loopback ? "Audio.Loopback" : "Audio.Mic",
                Priority = ThreadPriority.Highest
            };
            _client.Start();
            _thread.Start();

            Log.Info("Audio", $"Источник запущен: {_name} ({_format.SampleRate} Гц, {_format.Channels} кан., " +
                              $"{Describe(_format)})");
        }
        catch
        {
            ReleaseFailedInitialization();
            throw;
        }
    }

    /// <summary>
    /// Звук одной программы и её дочерних процессов (loopback процесса). Формат
    /// задаём сами: у такого клиента нет собственного формата микшера, а система
    /// сама приводит звук программы к нему.
    /// </summary>
    public WasapiSource(int processId, string processName, AudioTimeline timeline)
    {
        try
        {
            _loopback = true;
            _timeline = timeline;
            ProcessId = processId;
            _name = $"loopback процесса {processName} ({processId})";
            // float32, а не 16 бит: система всё равно сводит звук во float, и перевод
            // в 16 бит только добавлял шум квантования на тихих местах.
            var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            _inChannels = 2;
            _matrix = BuildMatrix(_inChannels, timeline.Channels);

            // Клиент loopback процесса живёт в многопоточном апартаменте COM, и для
            // него нет прокси. Из потока интерфейса (STA) приведение к IAudioClient
            // падало с «Unable to cast COM object», и Aura молча писала весь звук.
            // Поэтому всё общение с клиентом идёт в MTA: пул потоков и наш поток захвата.
            var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.Loopback |
                        AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
            (_client, _capture, _format) = InMta(() =>
            {
                // float32 не принят (на старых сборках бывает): тот же клиент заново
                // не инициализировать, поэтому новый и 16 бит, как раньше
                try { return Open(floatFormat); }
                catch (Exception ex) when (ex is COMException or ArgumentException)
                {
                    Log.Warn("Audio", $"Loopback процесса не принял float32 ({ex.Message}), беру 16 бит");
                    return Open(new WaveFormat(48000, 16, 2));
                }
            });

            (AudioClient, AudioCaptureClient, WaveFormat) Open(WaveFormat format)
            {
                var client = ProcessLoopback.Activate(processId, TimeSpan.FromSeconds(5));
                try
                {
                    client.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, format, Guid.Empty);
                    client.SetEventHandle(_packetReady.SafeWaitHandle.DangerousGetHandle());
                    return (client, client.AudioCaptureClient, format);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }

            _thread = new Thread(Loop) { IsBackground = true, Name = "Audio.Process", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(ApartmentState.MTA);
            InMta(() => { _client.Start(); return 0; });
            _thread.Start();
            Log.Info("Audio", $"Источник запущен: {_name} (48000 Гц, 2 кан., {Describe(_format)})");
        }
        catch
        {
            InMta(() => { ReleaseFailedInitialization(); return 0; });
            throw;
        }
    }

    private void ReleaseFailedInitialization()
    {
        _running = false;
        try { _client?.Stop(); } catch { }
        _capture?.Dispose();
        _client?.Dispose();
        _device?.Dispose();
        _packetReady.Dispose();
    }

    /// <summary>Выполнить в MTA: уже в нём — сразу, иначе в пуле потоков.</summary>
    private static T InMta<T>(Func<T> action) =>
        Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA
            ? action()
            : Task.Run(action).GetAwaiter().GetResult();

    private void Loop()
    {
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.ProAudio, _name);
        try
        {
            while (_running)
            {
                // Loopback при полной тишине пакетов не присылает вовсе — это норма,
                // шкала сама даёт тишину там, где звука нет.
                _packetReady.WaitOne(10); // и опрос раз в 10 мс: на части драйверов событие loopback приходит не всегда
                if (!_running) break;
                Drain();
                CheckLoopbackHealth();
            }
        }
        catch (Exception ex)
        {
            if (!_running) return;
            _hasFailed = true;
            Log.Error("Audio", $"Источник {_name} остановился: {ex.Message}");
            Failed?.Invoke(ex);
        }
    }

    private void Drain()
    {
        while (_running && _capture.GetNextPacketSize() > 0)
        {
            IntPtr data = _capture.GetBuffer(out int frames, out AudioClientBufferFlags flags,
                                             out _, out long qpc);
            try
            {
                if (frames <= 0) continue;
                bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
                bool discontinuity = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
                bool badTime = (flags & AudioClientBufferFlags.TimestampError) != 0;
                long durationTicks = frames * 10_000_000L / Math.Max(1, _format.SampleRate);
                long now = NowTicks();
                var resolved = _timestampGuard.Resolve(qpc, badTime, discontinuity, durationTicks, now);
                if (resolved.Rebased)
                    Log.Warn("Audio", $"Источник {_name}: метка времени QPC сдвинулась на {resolved.DeltaMs:+0;-0;0} мс — выровнял по системным часам");

                float packetPeak = Convert(data, frames, silent);
                if (packetPeak > _healthWindowPeak) _healthWindowPeak = packetPeak;

                lock (_statsSync)
                {
                    _minutePackets++;
                    if (silent || packetPeak < LoopbackSilenceWatchdog.CapturedSilentThreshold)
                        _minuteSilentPackets++;
                    if (resolved.Rebased) _minuteRebases++;
                    _lastSkewMs = _timestampGuard.LastSkewTicks / 10_000;
                    _lastOffsetMs = _timestampGuard.OffsetTicks / 10_000;
                    if (packetPeak > _minutePeak) _minutePeak = packetPeak;
                }

                _timeline.Push(_converted, frames, _format.SampleRate, resolved.QpcTicks, resolved.Discontinuity);
            }
            finally
            {
                _capture.ReleaseBuffer(frames);
            }
        }
    }

    private void CheckLoopbackHealth()
    {
        if (!_loopback || ProcessId is not null || _device is null || _meterUnavailable) return;
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastHealthCheckMs < 1000) return;

        float capturedPeak = _healthWindowPeak;
        _healthWindowPeak = 0;
        _lastHealthCheckMs = nowMs;

        float endpointPeak;
        bool muted;
        try
        {
            endpointPeak = _device.AudioMeterInformation.MasterPeakValue;
            muted = _device.AudioEndpointVolume.Mute;
        }
        catch
        {
            _meterUnavailable = true;
            return;
        }

        if (_silenceWatchdog.ObserveSecond(capturedPeak, endpointPeak, muted))
            SilentLoopbackDetected?.Invoke(endpointPeak);
    }

    internal AudioCaptureMinuteStats TakeMinuteStats()
    {
        lock (_statsSync)
        {
            var stats = new AudioCaptureMinuteStats(
                _minutePackets,
                _minuteSilentPackets,
                _minuteRebases,
                _lastSkewMs,
                _lastOffsetMs,
                _minutePeak);
            _minutePackets = 0;
            _minuteSilentPackets = 0;
            _minuteRebases = 0;
            _minutePeak = 0;
            return stats;
        }
    }

    private static long NowTicks() =>
        (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    /// <summary>Байты устройства → float в каналах шкалы. Возвращает пик пакета.</summary>
    private unsafe float Convert(IntPtr data, int frames, bool silent)
    {
        int outChannels = _timeline.Channels;
        if (_converted.Length < frames * outChannels) _converted = new float[frames * outChannels * 2];
        var dest = _converted.AsSpan(0, frames * outChannels);
        if (silent) { dest.Clear(); return 0f; }

        int bits = _format.BitsPerSample;
        bool isFloat = IsFloat(_format);
        int blockAlign = _format.BlockAlign;
        int bytesPerSample = blockAlign / _inChannels;
        byte* src = (byte*)data;
        Span<float> frame = stackalloc float[Math.Max(1, _inChannels)];
        float peak = 0f;

        for (int f = 0; f < frames; f++)
        {
            byte* p = src + f * blockAlign;
            for (int c = 0; c < _inChannels; c++)
            {
                byte* s = p + c * bytesPerSample;
                frame[c] = isFloat && bits == 32 ? *(float*)s
                    : bits == 16 ? *(short*)s / 32768f
                    : bits == 24 ? ((s[0] << 8 | s[1] << 16 | s[2] << 24) >> 8) / 8388608f
                    : bits == 32 ? *(int*)s / 2147483648f
                    : 0f;
            }
            for (int o = 0; o < outChannels; o++)
            {
                float sum = 0;
                int row = o * _inChannels;
                for (int c = 0; c < _inChannels; c++) sum += frame[c] * _matrix[row + c];
                dest[f * outChannels + o] = sum;
                float a = MathF.Abs(sum);
                if (a > peak) peak = a;
            }
        }
        return peak;
    }

    private static bool IsFloat(WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat) return true;
        if (format is WaveFormatExtensible ext)
            return ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
        return false;
    }

    private static string Describe(WaveFormat format) =>
        IsFloat(format) ? $"float{format.BitsPerSample}" : $"pcm{format.BitsPerSample}";

    /// <summary>
    /// Как свести каналы устройства в каналы шкалы. Для стерео — та же раскладка,
    /// что и прежде (<see cref="AudioFormat"/>): фронт по сторонам, центр поровну,
    /// LFE мимо. Для моно (микрофон) — среднее фронтальных каналов.
    /// </summary>
    internal static float[] BuildMatrix(int inChannels, int outChannels)
    {
        var m = new float[outChannels * inChannels];
        if (outChannels == 1)
        {
            int used = Math.Min(2, inChannels);
            for (int c = 0; c < used; c++) m[c] = 1f / used;
            return m;
        }

        var (left, right) = AudioFormat.StereoMatrix(inChannels);
        for (int c = 0; c < inChannels; c++)
        {
            m[c] = left[c];
            m[inChannels + c] = right[c];
        }
        return m;
    }

    public void Dispose()
    {
        _running = false;
        _packetReady.Set();
        if (!_thread.Join(1000))
        {
            // Поток всё ещё в GetBuffer (драйвер завис) — освободить клиента под ним
            // значит уронить процесс. Устройство бросаем, остальное сделает сборщик.
            Log.Warn("Audio", $"Поток захвата {_name} не завершился — источник оставлен");
            return;
        }
        void Release()
        {
            try { _client.Stop(); } catch { }
            _capture.Dispose();
            _client.Dispose();
            _device?.Dispose();
        }
        if (ProcessId is null) Release();
        else InMta(() => { Release(); return 0; });   // клиент процесса живёт только в MTA
        _packetReady.Dispose();
    }
}
