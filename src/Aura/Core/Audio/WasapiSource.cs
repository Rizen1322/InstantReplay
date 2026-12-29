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
    // Объекты WASAPI принадлежат только потоку захвата. Остальные потоки
    // видят идентичность устройства, статистику и сигнал остановки.
    private sealed record Input(WaveFormat Format, float[] Matrix);
    private readonly AudioTimeline _timeline;
    private readonly EventWaitHandle _packetReady = new(false, EventResetMode.AutoReset);
    private readonly Thread _thread;
    private string _name;
    private readonly bool _loopback;
    private volatile bool _running = true;
    private volatile bool _hasFailed;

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
    public string? DeviceId { get; private set; }

    public event Action<Exception>? Failed;

    internal bool HasFailed => _hasFailed;

    /// <summary>Устройство воспроизводит звук, но loopback отдаёт тишину.</summary>
    public event Action<float>? SilentLoopbackDetected;

    public WasapiSource(bool loopback, string? deviceId, AudioTimeline timeline, int monoChannel = 0)
        : this(loopback, deviceId, timeline, monoChannel, null, loopback ? "loopback" : "mic") { }

    public WasapiSource(int processId, string processName, AudioTimeline timeline)
        : this(true, null, timeline, 0, processId, $"loopback процесса {processName} ({processId})") { }

    private WasapiSource(bool loopback, string? deviceId, AudioTimeline timeline, int monoChannel,
        int? processId, string name)
    {
        _timeline = timeline;
        _loopback = loopback;
        _name = name;
        ProcessId = processId;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() => Run(deviceId, monoChannel, ready))
        {
            IsBackground = true,
            Name = processId != null ? "Audio.Process" : loopback ? "Audio.Loopback" : "Audio.Mic",
            Priority = ThreadPriority.Highest
        };
        try
        {
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
        catch
        {
            _packetReady.Dispose();
            throw;
        }
        try { ready.Task.WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult(); }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Run(string? deviceId, int monoChannel, TaskCompletionSource ready)
    {
        MMDevice? device = null;
        AudioClient? client = null;
        AudioCaptureClient? capture = null;
        bool started = false;
        try
        {
            WaveFormat format;
            if (ProcessId is int pid)
                (client, format) = OpenProcess(pid);
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                var flow = _loopback ? DataFlow.Render : DataFlow.Capture;
                device = deviceId is not null ? enumerator.GetDevice(deviceId) :
                    enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
                DeviceId = device.ID;
                _name += " " + device.FriendlyName;
                client = device.AudioClient;
                format = client.MixFormat;
                Initialize(client, format);
            }

            var input = DescribeInput(format, monoChannel);
            // IAudioCaptureClient получают, используют и освобождают в одном MTA-потоке.
            capture = client.AudioCaptureClient;
            if (!_running) return;
            client.Start();
            started = true;
            using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.ProAudio, _name);
            Log.Info("Audio", $"Источник запущен: {_name} ({format.SampleRate} Гц, {format.Channels} кан., {Describe(format)})");
            ready.TrySetResult();
            while (_running)
            {
                // На части драйверов событие loopback приходит не всегда.
                _packetReady.WaitOne(10);
                if (!_running) break;
                Drain(capture, input);
                CheckLoopbackHealth(device);
            }
        }
        catch (Exception ex)
        {
            if (!_running) return;
            _hasFailed = true;
            if (ready.TrySetException(ex)) return;
            Log.Error("Audio", $"Источник {_name} остановился: {ex.Message}");
            try { Failed?.Invoke(ex); }
            catch (Exception failed) { Log.Error("Audio", failed); }
        }
        finally
        {
            if (started)
            {
                try { client!.Stop(); }
                catch (Exception ex) { Log.Warn("Audio", $"Остановка {_name}: {ex.Message}"); }
            }
            Release(capture);
            Release(client);
            Release(device);
            lock (_packetReady)
            {
                _running = false;
                _packetReady.Dispose();
            }
            ready.TrySetCanceled();
        }
    }

    private void Release(IDisposable? item)
    {
        try { item?.Dispose(); }
        catch (Exception ex) { Log.Warn("Audio", $"Освобождение {item?.GetType().Name} для {_name}: {ex.Message}"); }
    }

    private Input DescribeInput(WaveFormat format, int channel)
    {
        int count = format.Channels;
        if (count < 1 || format.BitsPerSample is not (16 or 24 or 32) ||
            format.BlockAlign != format.BitsPerSample / 8 * count ||
            (IsFloat(format) && format.BitsPerSample != 32))
            throw new NotSupportedException($"Неподдерживаемый формат WASAPI: {format}");
        uint mask = AudioFormat.ChannelMask(format);
        if (mask == 0 && count > 2)
            Log.Warn("Audio", $"У {_name} нет достоверной маски каналов, использую порядок по умолчанию");
        return new Input(format, BuildMatrix(count, _timeline.Channels, mask, channel));
    }

    private void Initialize(AudioClient client, WaveFormat format)
    {
        var flags = AudioClientStreamFlags.EventCallback;
        if (_loopback) flags |= AudioClientStreamFlags.Loopback;
        if (ProcessId.HasValue)
            flags |= AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;
        client.Initialize(AudioClientShareMode.Shared, flags, 1_000_000, 0, format, Guid.Empty);
        client.SetEventHandle(_packetReady.SafeWaitHandle.DangerousGetHandle());
    }

    private (AudioClient, WaveFormat) OpenProcess(int processId)
    {
        try { return Open(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)); }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            Log.Warn("Audio", $"Loopback процесса не принял float32 ({ex.Message}), беру 16 бит");
            return Open(new WaveFormat(48000, 16, 2));
        }

        (AudioClient, WaveFormat) Open(WaveFormat format)
        {
            var client = ProcessLoopback.Activate(processId, TimeSpan.FromSeconds(5));
            try
            {
                Initialize(client, format);
                return (client, format);
            }
            catch
            {
                Release(client);
                throw;
            }
        }
    }

    private void Drain(AudioCaptureClient capture, Input input)
    {
        while (_running && capture.GetNextPacketSize() > 0)
        {
            IntPtr data = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags,
                                             out _, out long qpc);
            try
            {
                if (frames <= 0) continue;
                bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
                bool discontinuity = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
                bool badTime = (flags & AudioClientBufferFlags.TimestampError) != 0;
                long durationTicks = frames * 10_000_000L / Math.Max(1, input.Format.SampleRate);
                long now = NowTicks();
                var resolved = _timestampGuard.Resolve(qpc, badTime, discontinuity, durationTicks, now);
                if (resolved.Rebased)
                    Log.Warn("Audio", $"Источник {_name}: метка времени QPC сдвинулась на {resolved.DeltaMs:+0;-0;0} мс — выровнял по системным часам");

                float packetPeak = Convert(input, data, frames, silent);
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

                _timeline.Push(_converted, frames, input.Format.SampleRate, resolved.QpcTicks, resolved.Discontinuity);
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }
        }
    }

    private void CheckLoopbackHealth(MMDevice? device)
    {
        if (!_loopback || ProcessId is not null || device is null || _meterUnavailable) return;
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastHealthCheckMs < 1000) return;

        float capturedPeak = _healthWindowPeak;
        _healthWindowPeak = 0;
        _lastHealthCheckMs = nowMs;

        float endpointPeak;
        bool muted;
        try
        {
            endpointPeak = device.AudioMeterInformation.MasterPeakValue;
            muted = device.AudioEndpointVolume.Mute;
        }
        catch (Exception ex)
        {
            Log.Warn("Audio", $"Измерение уровня {_name} недоступно: {ex.Message}");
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
    private unsafe float Convert(Input input, IntPtr data, int frames, bool silent)
    {
        int outChannels = _timeline.Channels;
        if (_converted.Length < frames * outChannels) _converted = new float[frames * outChannels * 2];
        var dest = _converted.AsSpan(0, frames * outChannels);
        if (silent) { dest.Clear(); return 0f; }

        int bits = input.Format.BitsPerSample;
        bool isFloat = IsFloat(input.Format);
        int blockAlign = input.Format.BlockAlign;
        int bytesPerSample = blockAlign / input.Format.Channels;
        byte* src = (byte*)data;
        Span<float> frame = stackalloc float[Math.Max(1, input.Format.Channels)];
        float peak = 0f;

        for (int f = 0; f < frames; f++)
        {
            byte* p = src + f * blockAlign;
            for (int c = 0; c < input.Format.Channels; c++)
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
                int row = o * input.Format.Channels;
                for (int c = 0; c < input.Format.Channels; c++) sum += frame[c] * input.Matrix[row + c];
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
    /// LFE мимо. Для моно — выбранный вход или среднее каналов без LFE.
    /// </summary>
    internal static float[] BuildMatrix(int inChannels, int outChannels, uint mask = 0, int monoChannel = 0)
    {
        if (outChannels == 1) return AudioFormat.MonoMatrix(inChannels, mask, monoChannel);
        var m = new float[outChannels * inChannels];
        var (left, right) = AudioFormat.StereoMatrix(inChannels, mask);
        for (int c = 0; c < inChannels; c++)
        {
            m[c] = left[c];
            m[inChannels + c] = right[c];
        }
        return m;
    }

    public void Dispose()
    {
        lock (_packetReady)
        {
            if (_running)
            {
                _running = false;
                _packetReady.Set();
            }
        }
        if (_thread != Thread.CurrentThread && !_thread.Join(1000))
            Log.Warn("Audio", $"Поток захвата {_name} не завершился за секунду, освободит WASAPI при выходе");
    }
}
