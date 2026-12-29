using Aura.Core.Settings;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using Aura.Core.Buffering;
using Aura.Core.Logging;

namespace Aura.Core.Audio;

/// <summary>Кадр AAC одной дорожки. Байты валидны только на время вызова.</summary>
public delegate void EncodedAudioHandler(AudioTrackKind kind, ReadOnlySpan<byte> frame, long ptsTicks);

/// <summary>
/// Звук повтора: два источника (звук системы и микрофон) на общей шкале времени
/// QPC, сведение, громкость, шумовой гейт, лимитер и кодирование в AAC трёх
/// дорожек — «игра», «микрофон» и «смесь».
///
/// УСТРОЙСТВО.
/// • <see cref="WasapiSource"/> кладёт пакеты устройства на свою
///   <see cref="AudioTimeline"/> по времени, которое сообщило само устройство.
/// • Микшер раз в 10 мс берёт с обеих шкал один и тот же отрезок времени — с
///   отставанием <see cref="MixLagTicks"/>, чтобы запоздавшие пакеты успели лечь
///   на место. Время блока — ровно время этого отрезка, поэтому отставание на
///   синхронизацию с видео не влияет вовсе.
/// • Каждая дорожка кодируется в AAC сразу; наружу уходят готовые кадры.
///
/// Какие дорожки положить в файл, решается при сохранении — все три уже готовы.
/// Смесь кодируется только когда есть оба источника.
/// </summary>
public sealed partial class AudioMixerEngine : IDisposable
{
    /// <summary>Блок микшера — 10 мс.</summary>
    public const int BlockFrames = AudioTimeline.Rate / 100;

    /// <summary>
    /// Отставание микшера от реального времени. Пакет loopback приходит примерно
    /// через 10–20 мс после того, как прозвучал, микрофон — через 10–30 мс, у
    /// Bluetooth и USB бывает заметно больше. 200 мс покрывают всё это с запасом;
    /// на сохранение это влияет только тем, что последние 0.2 с звука дописываются
    /// чуть позже (сохранение их дожидается).
    /// </summary>
    public const long MixLagTicks = 2_000_000;

    public const int GameBitrate = 192_000;
    public const int MicBitrate = 128_000;

    private readonly object _sync = new();
    private WasapiSource? _game;
    private WasapiSource? _mic;
    private AudioTimeline? _gameLine;
    private AudioTimeline? _micLine;
    private AacEncoder? _gameEncoder, _micEncoder, _mixEncoder;
    private Thread? _thread;
    private volatile bool _running;

    public bool MicNoiseGate { get; set; }

    /// <summary>Шумоподавление микрофона нейросетью (RNNoise) — до гейта и громкости.</summary>
    public bool MicNeuralDenoise { get; set; } = true;
    public float MicGateThresholdDb { get; set; } = -44f;

    /// <summary>Push-to-talk включён: микрофон пишется, только пока клавиша зажата.</summary>
    public bool PushToTalkEnabled { get; set; }

    /// <summary>Нажатия push-to-talk со временем (см. <see cref="PushToTalkGate"/>).</summary>
    public PushToTalkGate PushToTalk { get; } = new();

    /// <summary>Громкость звука игры, 1 — без изменений (0..2).</summary>
    public float GameVolume { get; set; } = 1f;

    /// <summary>Громкость микрофона, 1 — без изменений (0..2).</summary>
    public float MicVolume { get; set; } = 1f;
    internal int MicrophoneChannel { get; set; }

    public float GamePeak { get; private set; }
    public float MicPeak { get; private set; }

    /// <summary>Готовый кадр AAC какой-либо дорожки.</summary>
    public event EncodedAudioHandler? FrameEncoded;

    public event Action<string>? Warning;
    internal event Action<int, string>? Faulted;
    internal int Generation => Volatile.Read(ref _generation);

    /// <summary>
    /// До какого времени (тики QPC) звук уже сведён и закодирован. Сохранение ждёт,
    /// пока микшер дойдёт до конца клипа, чтобы последние доли секунды не
    /// оказались без звука.
    /// </summary>
    public long MixedUpToTicks => Interlocked.Read(ref _mixedUpTo);
    private long _mixedUpTo;
    private long _finishAt = long.MaxValue;

    /// <summary>Идёт ли сейчас сведение.</summary>
    public bool IsRunning => _running;
    internal long StartedAtTicks { get; private set; }

    // Настройки последнего запуска — по ним пересоздаём источник, если система
    // сменила устройство по умолчанию.
    private bool _wantGame, _wantMic;
    private string? _renderDeviceId, _captureDeviceId;

    public const char ProcessSeparator = ';';

    /// <summary>Имена программ из настройки: «cs2;Discord» — две программы.</summary>
    public static string[] ParseProcesses(string? value) => string.IsNullOrWhiteSpace(value)
        ? []
        : value.Split(ProcessSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Строка настройки из списка программ; null — весь звук.</summary>
    public static string? JoinProcesses(IEnumerable<string> names)
    {
        string joined = string.Join(ProcessSeparator, names.Where(n => !string.IsNullOrWhiteSpace(n)));
        return joined.Length == 0 ? null : joined;
    }

    private readonly object _deviceWakeSync = new();
    private readonly SilentLoopbackRecoveryPolicy _silentLoopbackPolicy = new();
    private bool _silentLoopbackExhaustedLogged;
    private volatile bool _silentRecoveryActive;
    private readonly AudioSourceRevision _renderRevision = new();
    private readonly AudioSourceRevision _captureRevision = new();
    private MMDeviceEnumerator? _deviceWatchEnumerator;
    private DefaultDeviceWatcher? _deviceWatcher;
    private int _generation;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int Channels, int Bitrate), byte[]?> Silence = new();

    /// <summary>Кадр AAC тишины для дорожки — заполнять разрывы при сохранении.</summary>
    public static byte[]? SilentFrameOf(AudioTrackKind kind) => kind == AudioTrackKind.Mic
        ? Silence.GetOrAdd((1, MicBitrate), key => AacEncoder.CreateSilentFrame(key.Channels, key.Bitrate))
        : Silence.GetOrAdd((2, GameBitrate), key => AacEncoder.CreateSilentFrame(key.Channels, key.Bitrate));

    /// <summary>Описание дорожки для контейнера; null — такой дорожки нет.</summary>
    public Saving.Mp4.Mp4AudioFormat? FormatOf(AudioTrackKind kind)
    {
        lock (_sync)
        {
            AacEncoder? encoder = EncoderFor(kind);
            if (encoder is null) return null;
            string name = kind switch
            {
                AudioTrackKind.Game => "Game audio",
                AudioTrackKind.Mic => "Microphone",
                _ => "Game + microphone"
            };
            return new Saving.Mp4.Mp4AudioFormat(AacEncoder.SampleRate, encoder.Channels,
                                                 encoder.AudioSpecificConfig, encoder.Bitrate, name)
            {
                SilentFrame = SilentFrameOf(kind)
            };
        }
    }

    private AacEncoder? EncoderFor(AudioTrackKind kind) => kind switch
    {
        AudioTrackKind.Game => _gameEncoder,
        AudioTrackKind.Mic => _micEncoder,
        _ => _mixEncoder ?? (!_wantMic ? _gameEncoder : null)
    };

    internal bool EncodedThrough(IEnumerable<AudioTrackKind> tracks, long ticks)
    {
        lock (_sync)
        {
            // Снимок может содержать дорожку, отключённую ещё до конца видео.
            // Её хвост уже сброшен FinishInput. Ждём только действующие кодеры.
            foreach (var kind in tracks)
                if (EncoderFor(kind) is { } encoder && encoder.LastOutputEndTicks < ticks)
                    return false;
            return true;
        }
    }

    public void Start(bool captureGame, bool captureMic, string? renderDeviceId, string? captureDeviceId,
                      string? gameProcess = null, bool stableMix = false)
    {
        Stop();
        _renderDeviceId = renderDeviceId; _captureDeviceId = captureDeviceId;
        _gameProcesses = captureGame ? ParseProcesses(gameProcess) : [];
        if (!captureGame && !captureMic) return;

        long origin = NowTicks();
        StartMixer(origin, captureGame && !ProcessMode ? new AudioTimeline(origin, 2) : null,
            captureMic ? new AudioTimeline(origin, 1) : null, stableMix, ConnectDevices);
        if (ProcessMode) WatchProcesses(Generation);
        if (captureGame && !ProcessMode && !MatchesTarget(_game, true)) RestartSource(DataFlow.Render, Generation);
        if (captureMic && !MatchesTarget(_mic, false)) RestartSource(DataFlow.Capture, Generation);
    }

    /// <summary>Независимый от WASAPI запуск на общей временной шкале. Устройства
    /// подключаются только после подготовки кодеров, до начала чтения шкал.</summary>
    internal void StartMixer(long origin, AudioTimeline? game, AudioTimeline? microphone,
        bool stableMix, Action<int>? connectSources = null)
    {
        if (_thread is not null) throw new InvalidOperationException("Сначала остановите текущий микшер");
        int generation = Generation;
        bool captureGame = game is not null || ProcessMode;
        bool captureMic = microphone is not null;
        _wantGame = captureGame;
        _wantMic = captureMic;
        StartedAtTicks = origin;
        Interlocked.Exchange(ref _emitFailures, 0);
        try
        {
            ConfigureEncoders(game, microphone, stableMix, generation);
            connectSources?.Invoke(generation);
            Interlocked.Exchange(ref _finishAt, long.MaxValue);
            Interlocked.Exchange(ref _mixedUpTo, origin);
            _running = true;
            AacEncoder?[] owned = [_gameEncoder, _micEncoder, _mixEncoder];
            var worker = new Thread(() =>
            {
                try { MixLoop(origin, generation); }
                finally { ReleaseEncoders(owned); }
            })
            {
                IsBackground = true, Name = "AudioMixer", Priority = ThreadPriority.Highest
            };
            worker.Start();
            _thread = worker;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private static void ReleaseEncoders(AacEncoder?[] encoders)
    {
        foreach (var encoder in encoders)
        {
            try { encoder?.Dispose(); }
            catch (Exception ex) { Log.Warn("Audio", $"Освобождение AAC: {ex.Message}"); }
        }
    }

    private void ConfigureEncoders(AudioTimeline? game, AudioTimeline? microphone, bool stableMix, int generation)
    {
        bool captureMic = _wantMic;
        lock (_sync)
        {
            _gameLine = game;
            _micLine = microphone;
            if (_wantGame)
            {
                _gameEncoder = new AacEncoder(2, GameBitrate);
                _gameEncoder.FrameReady += (frame, pts) =>
                {
                    Emit(generation, AudioTrackKind.Game, frame, pts);
                    // Уже закодированное стерео игры является смесью с молчащим микрофоном.
                    if (!captureMic && stableMix) Emit(generation, AudioTrackKind.Mixed, frame, pts);
                };
            }
            if (captureMic)
            {
                // Микрофон почти всегда моно; хранить его стерео значило удваивать
                // дорожку одинаковыми каналами.
                _micEncoder = new AacEncoder(1, MicBitrate);
                _micEncoder.FrameReady += (frame, pts) => Emit(generation, AudioTrackKind.Mic, frame, pts);
            }
            if (captureMic && (_wantGame || stableMix))
            {
                _mixEncoder = new AacEncoder(2, GameBitrate);
                _mixEncoder.FrameReady += (frame, pts) => Emit(generation, AudioTrackKind.Mixed, frame, pts);
            }
        }

        // Кадры тишины понадобятся при сохранении — готовим заранее, в фоне
        _ = Task.Run(() => { SilentFrameOf(AudioTrackKind.Game); SilentFrameOf(AudioTrackKind.Mic); });
    }

    private void ConnectDevices(int generation)
    {
        bool captureGame = _wantGame, captureMic = _wantMic;
        if (captureGame && !ProcessMode) _game = OpenSource(loopback: true, generation);
        if (captureMic) _mic = OpenSource(loopback: false, generation);

        WatchDefaultDevices(generation);
    }

    private bool MatchesTarget(WasapiSource? source, bool loopback)
    {
        if (source is null || source.HasFailed) return false;
        string? selected = loopback ? _renderDeviceId : _captureDeviceId;
        if (selected is not null) return StringComparer.OrdinalIgnoreCase.Equals(selected, source.DeviceId);
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var current = enumerator.GetDefaultAudioEndpoint(loopback ? DataFlow.Render : DataFlow.Capture,
                Role.Multimedia);
            return StringComparer.OrdinalIgnoreCase.Equals(current.ID, source.DeviceId);
        }
        catch (Exception ex)
        {
            Log.Warn("Audio", $"Не удалось проверить устройство по умолчанию: {ex.Message}");
            return false;
        }
    }

    private WasapiSource? OpenSource(bool loopback, int generation, bool announceFailure = true,
        AudioTimeline? replacementLine = null)
    {
        AudioTimeline? line;
        string? deviceId;
        lock (_sync)
        {
            if (generation != _generation) return null;
            line = replacementLine ?? (loopback ? _gameLine : _micLine);
            deviceId = loopback ? _renderDeviceId : _captureDeviceId;
        }
        if (line is null) return null;
        try
        {
            var source = new WasapiSource(loopback, deviceId, line, loopback ? 0 : MicrophoneChannel);
            source.Failed += _ => RestartSource(loopback ? DataFlow.Render : DataFlow.Capture, generation);
            // Поток захвата мог завершиться ещё до подписки.
            if (source.HasFailed)
            {
                source.Dispose();
                return null;
            }
            if (loopback) source.SilentLoopbackDetected += peak => HandleSilentLoopback(source, peak, generation);
            return source;
        }
        catch (Exception ex)
        {
            Log.Error("Audio", $"{(loopback ? "Loopback" : "Микрофон")} недоступен: {ex.Message}");
            if (announceFailure)
            {
                Warning?.Invoke(loopback
                    ? Loc.Text("Звук игры записать не удалось — проверьте устройство вывода в настройках", "Game audio could not be recorded. Check your output device in settings.")
                    : Loc.Text("Микрофон записать не удалось — проверьте устройство в настройках", "Microphone audio could not be recorded. Check your input device in settings."));
            }
            return null;
        }
    }

    private void Emit(int generation, AudioTrackKind kind, ReadOnlySpan<byte> frame, long pts)
    {
        if (generation != Generation || pts >= Interlocked.Read(ref _finishAt)) return;
        // Повреждение одного назначения не должно лишить звука другое.
        foreach (var handler in Delegate.EnumerateInvocationList(FrameEncoded))
        {
            if (generation != Generation) return;
            try { handler(kind, frame, pts); }
            catch (Exception ex)
            {
                long failures = Interlocked.Increment(ref _emitFailures);
                if (failures is 1 or 100 or 10_000)
                    Log.Error("Audio", $"Потерян пакет {kind} на {pts} ({failures} за сеанс): {ex.Message}");
                if (failures == 1) NotifyDroppedPacket(generation);
            }
        }
    }
    private long _emitFailures;

    private void NotifyDroppedPacket(int generation)
    {
        _ = Task.Run(() =>
        {
            if (generation != Generation) return;
            try { Warning?.Invoke(Loc.Text("Потеряны данные звука. Проверьте запись и журнал.",
                "Some audio was lost. Check your recording and the log.")); }
            catch (Exception ex) { Log.Error("Audio", ex); }
        });
    }

    private void WatchDefaultDevices(int generation)
    {
        try
        {
            _deviceWatchEnumerator = new MMDeviceEnumerator();
            _deviceWatcher = new DefaultDeviceWatcher(flow =>
            {
                // Звук отдельной игры от устройства по умолчанию не зависит
                bool affectsGame = flow == DataFlow.Render && _wantGame && _renderDeviceId is null && !ProcessMode;
                bool affectsMic = flow == DataFlow.Capture && _wantMic && _captureDeviceId is null;
                if (affectsGame || affectsMic) RestartSource(flow, generation);
            },
            // Появилось или включилось устройство: если источник ждёт своё
            // устройство, пробуем сразу, а не через минуту
            PulseDeviceArrived,
            deviceId =>
            {
                bool restartRender, restartCapture;
                lock (_sync)
                {
                    restartRender = !ProcessMode && _wantGame &&
                                    string.Equals(_game?.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                    restartCapture = _wantMic &&
                                     string.Equals(_mic?.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
                }
                if (restartRender)
                {
                    Log.Info("Audio", "Изменился формат устройства вывода — пересоздаю источник звука игры");
                    RestartSource(DataFlow.Render, generation);
                }
                if (restartCapture)
                {
                    Log.Info("Audio", "Изменился формат устройства ввода — пересоздаю микрофон");
                    RestartSource(DataFlow.Capture, generation);
                }
            });
            _deviceWatchEnumerator.RegisterEndpointNotificationCallback(_deviceWatcher);
        }
        catch (Exception ex) { Log.Warn("Audio", $"Слежение за устройствами недоступно: {ex.Message}"); }
    }

    private void HandleSilentLoopback(WasapiSource source, float endpointPeak, int generation)
    {
        bool restart = false;
        bool logExhausted = false;
        lock (_sync)
        {
            if (!_running || generation != _generation || _game != source || ProcessMode) return;
            if (_silentLoopbackPolicy.TryBeginRestart(Environment.TickCount64, out bool exhausted))
            {
                _silentRecoveryActive = true;
                restart = true;
            }
            else if (exhausted && !_silentLoopbackExhaustedLogged)
            {
                _silentLoopbackExhaustedLogged = true;
                _silentRecoveryActive = true;
                logExhausted = true;
            }
        }
        if (restart)
        {
            Log.Warn("Audio", $"Звук игры: устройство воспроизводит звук (пик {endpointPeak:F2}), " +
                              $"но loopback отдаёт тишину {LoopbackSilenceWatchdog.TriggerSeconds} с — пересоздаю источник");
            RestartSource(DataFlow.Render, generation);
        }
        else if (logExhausted)
        {
            Log.Warn("Audio", "Звук игры: loopback продолжает отдавать тишину после повторных пересозданий — " +
                              "временно прекращаю автоперезапуск до появления сигнала");
        }
    }

    private void PulseDeviceArrived()
    {
        lock (_deviceWakeSync) Monitor.PulseAll(_deviceWakeSync);
    }

    private void RestartSource(DataFlow flow, int generation)
    {
        bool loopback = flow == DataFlow.Render;
        var revisions = loopback ? _renderRevision : _captureRevision;
        lock (_deviceWakeSync)
        {
            if (!_running || generation != Generation || (loopback && ProcessMode)) return;
            if (!revisions.Request(generation))
            {
                Monitor.PulseAll(_deviceWakeSync);
                return;
            }
        }
        _ = Task.Run(() => RecoverSource(flow, generation, revisions));
    }

    private void RecoverSource(DataFlow flow, int generation, AudioSourceRevision revisions)
    {
        bool loopback = flow == DataFlow.Render;
        long observed = revisions.Current;
        WasapiSource? published = null;
        bool failed = false;
        try
        {
            int attempt = 0;
            foreach (int delay in RecoveryDelays())
            {
                if (attempt++ == InitialRecoveryAttempts)
                    Log.Warn("Audio", $"{(loopback ? "Звук игры" : "Микрофон")}: устройство пока недоступно");
                lock (_deviceWakeSync)
                {
                    if (!_running || generation != Generation) return;
                    if (observed == revisions.Current) Monitor.Wait(_deviceWakeSync, delay);
                    observed = revisions.Current;
                }
                if (!_running || generation != Generation) return;

                // До подтверждения цели новый источник не пишет в активную шкалу.
                var timeline = new AudioTimeline(StartedAtTicks, loopback ? 2 : 1);
                var next = OpenSource(loopback, generation, announceFailure: false, timeline);
                if (next == null) continue;
                WasapiSource? previous = null;
                try
                {
                    if (!MatchesTarget(next, loopback)) continue;
                    lock (_sync)
                    {
                        if (!_running || generation != _generation) return;
                        if (next.HasFailed || observed != revisions.Current) continue;
                        if (loopback)
                        {
                        timeline.InheritPending(_gameLine, MixedUpToTicks);
                            previous = _game;
                            _game = next;
                            _gameLine = timeline;
                        }
                        else
                        {
                        timeline.InheritPending(_micLine, MixedUpToTicks);
                            previous = _mic;
                            _mic = next;
                            _micLine = timeline;
                        }
                        published = next;
                    }
                }
                finally { if (published != next) next.Dispose(); }

                previous?.Dispose();
                Log.Info("Audio", loopback ? "Переключён источник звука игры" : "Переключён микрофон");
                return;
            }
        }
        catch (Exception ex)
        {
            failed = published == null;
            Log.Error("Audio", $"Ошибка при смене устройства {flow}: {ex.Message}");
        }
        finally
        {
            lock (_deviceWakeSync)
                if (revisions.Finish(generation, observed, failed || published?.HasFailed == true))
                    RestartSource(flow, generation);
        }
    }

    private const int InitialRecoveryAttempts = 7;

    /// <summary>Паузы между попытками: сначала быстро, потом раз в минуту без конца.</summary>
    private static IEnumerable<int> RecoveryDelays()
    {
        foreach (int delay in new[] { 300, 1000, 2000, 4000, 8000, 15000, 30000 }) yield return delay;
        while (true) yield return 60_000;
    }

    private sealed class DefaultDeviceWatcher(
        Action<DataFlow> onDefaultChanged,
        Action onDeviceArrived,
        Action<string> onFormatChanged) : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role == Role.Multimedia) onDefaultChanged(flow);
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            if (newState == DeviceState.Active) onDeviceArrived();
        }
        public void OnDeviceAdded(string pwstrDeviceId) => onDeviceArrived();
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            if (AudioCaptureHealth.IsFormatProperty(key.formatId, key.propertyId))
                onFormatChanged(pwstrDeviceId);
        }
    }

    private static long NowTicks() => (long)(System.Diagnostics.Stopwatch.GetTimestamp()
        * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private void MixLoop(long origin, int generation)
    {
        // Поток микшера фоновый, и необработанное исключение в нём завершает процесс
        // без единой строки в логе.
        try { MixLoopCore(origin, generation); }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (generation != _generation || !_running) return;
                _running = false;
                GamePeak = MicPeak = 0;
            }
            Log.Error("Audio", $"Микшер остановлен: {ex}");
            try
            {
                if (Faulted is { } failed) failed(generation, ex.Message);
                else Warning?.Invoke(Loc.Text("Запись звука прервалась", "Audio recording stopped"));
            }
            catch (Exception notifyError) { Log.Error("Audio", notifyError); }
        }
    }

    private void MixLoopCore(long origin, int generation)
    {
        using var timer = new Interop.PreciseTimer();
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.ProAudio, "AudioMixer");

        using var audio = new MixBlock();
        long block = 0;
        int report = 0;

        while (_running && generation == Volatile.Read(ref _generation))
        {
            long blockStart = origin + block * 100_000;        // ровно 10 мс на блок
            long finish = Interlocked.Read(ref _finishAt);
            if (blockStart >= finish)
            {
                if (TryReadInputs(generation, out var end))
                {
                    CompleteTrack(end.GameEncoder, AudioTrackKind.Game);
                    CompleteTrack(end.MicEncoder, AudioTrackKind.Mic);
                    CompleteTrack(end.MixEncoder, AudioTrackKind.Mixed);
                }
                return;
            }
            long due = blockStart + 100_000 + MixLagTicks;
            long wait = finish == long.MaxValue ? due - NowTicks() : 0;
            if (wait > 5_000) { timer.Wait(wait); continue; }

            // Сильно отстали (система засыпала, поток не получал процессор): не
            // догоняем секунды звука залпом, а перескакиваем к настоящему. В AAC это
            // станет разрывом, после которого кодер начнёт отсчёт заново.
            if (wait < -10_000_000)
            {
                long skipTo = (NowTicks() - origin - MixLagTicks) / 100_000 - 1;
                Log.Warn("Audio", $"Микшер отстал на {-wait / 10_000} мс — пропускаю вперёд");
                block = Math.Max(block + 1, skipTo);
                continue;
            }

            if (!TryReadInputs(generation, out var inputs)) return;
            audio.Render(this, inputs, block * BlockFrames, blockStart);
            lock (_sync)
            {
                if (!_running || generation != _generation) return;
                GamePeak = inputs.GameEncoder == null ? 0 : Peak(audio.Game);
                MicPeak = inputs.Mic == null ? 0 : Peak(audio.Mic);
                if (GamePeak >= LoopbackSilenceWatchdog.CapturedSilentThreshold && _silentRecoveryActive)
                {
                    _silentLoopbackPolicy.NoteAudible();
                    _silentLoopbackExhaustedLogged = false;
                    _silentRecoveryActive = false;
                }
                Interlocked.Exchange(ref _mixedUpTo, blockStart + 100_000);
            }

            if (++report >= 6000)
            {
                report = 0;
                ReportMix(inputs, audio);
            }
            block++;
        }
    }

    private readonly record struct MixInputs(AudioTimeline? Game, AudioTimeline? Mic, AudioTimeline[] Processes,
        AacEncoder? GameEncoder, AacEncoder? MicEncoder, AacEncoder? MixEncoder);

    private bool TryReadInputs(int generation, out MixInputs inputs)
    {
        lock (_sync)
        {
            inputs = new MixInputs(_gameLine, _micLine, _processLines, _gameEncoder, _micEncoder, _mixEncoder);
            return _running && generation == _generation;
        }
    }

    /// <summary>Буферы и состояние фильтров принадлежат конкретному потоку до его выхода.</summary>
    private sealed class MixBlock : IDisposable
    {
        internal readonly float[] Game = new float[BlockFrames * 2];
        internal readonly float[] Mic = new float[BlockFrames];
        private readonly float[] _programme = new float[BlockFrames * 2];
        private readonly float[] _mixed = new float[BlockFrames * 2];
        internal readonly Limiter GameLimiter = new(2);
        internal readonly Limiter MicLimiter = new(1);
        internal readonly Limiter MixLimiter = new(2);
        private readonly NoiseGate _gate = new();
        private readonly MicrophoneFilter _denoiser = new();
        private float? _micGain;

        public void Render(AudioMixerEngine engine, in MixInputs inputs, long position, long start)
        {
            if (inputs.Game != null) inputs.Game.Read(position, Game, BlockFrames);
            else ProcessAudioPlan.Read(inputs.Processes, position, Game, _programme);
            float volume = Math.Clamp(engine.GameVolume, 0f, 2f);
            if (inputs.GameEncoder != null && volume != 1f)
                for (int i = 0; i < Game.Length; i++) Game[i] *= volume;
            if (inputs.Mic != null) ReadMic(engine, inputs.Mic, position, start);
            else { Array.Clear(Mic); _micGain = null; }

            // Суммируем до лимитеров одиночных дорожек. У смеси свой лимитер с
            // той же задержкой, поэтому ни одна дорожка не сдвигается дважды.
            if (inputs.MixEncoder != null)
            {
                for (int f = 0; f < BlockFrames; f++)
                {
                    _mixed[2 * f] = Game[2 * f] + Mic[f];
                    _mixed[2 * f + 1] = Game[2 * f + 1] + Mic[f];
                }
                MixLimiter.Process(_mixed, BlockFrames);
            }
            if (inputs.GameEncoder != null) GameLimiter.Process(Game, BlockFrames);
            if (inputs.Mic != null) MicLimiter.Process(Mic, BlockFrames);
            long pts = start - Limiter.LookaheadFrames * TimeSpan.TicksPerSecond / AudioTimeline.Rate;
            EncodeTrack(inputs.GameEncoder, AudioTrackKind.Game, Game, pts);
            EncodeTrack(inputs.MicEncoder, AudioTrackKind.Mic, Mic, pts);
            EncodeTrack(inputs.MixEncoder, AudioTrackKind.Mixed, _mixed, pts);
        }

        private void ReadMic(AudioMixerEngine engine, AudioTimeline line, long position, long start)
        {
            _denoiser.Read(line, position, Mic, engine.MicNeuralDenoise);
            float gain = Math.Clamp(engine.MicVolume, 0f, 2f);
            if (engine.MicNoiseGate) gain *= _gate.Process(Mic, engine.MicGateThresholdDb);
            if (engine.PushToTalkEnabled && !engine.PushToTalk.IsOpenAt(start)) gain = 0;
            // У первого блока нет предыдущего усиления. Закрытая клавиша и нулевая
            // громкость означают тишину с первого отсчёта, включая уже заполненную шкалу.
            float previous = _micGain ?? gain;
            if (gain == 0f) Array.Clear(Mic);
            else if (gain != 1f || previous != 1f)
            {
                float step = (gain - previous) / Mic.Length;
                for (int i = 0; i < Mic.Length; i++) Mic[i] *= previous + step * (i + 1);
            }
            _micGain = gain;
        }

        public void Dispose() => _denoiser.Dispose();
    }

    private void ReportMix(in MixInputs inputs, MixBlock audio)
    {
        WasapiSource? gameSource, micSource;
        (WasapiSource? Source, AudioTimeline Line, string Name)[] slots;
        lock (_sync)
        {
            gameSource = _game;
            micSource = _mic;
            slots = _slots.Where(s => s.Line != null).Select(s => (s.Source, s.Line!, s.Label)).ToArray();
        }
        string game = slots.Length == 0 ? Describe(inputs.Game, gameSource)
            : string.Join(", ", slots.Select(slot => $"{slot.Name} {Describe(slot.Line, slot.Source)}"));
        Log.Info("Audio", $"Шкала звука: игра {game}, микрофон {Describe(inputs.Mic, micSource)}; " +
            $"лимитер: игра {Db(audio.GameLimiter)}, микрофон {Db(audio.MicLimiter)}, смесь {Db(audio.MixLimiter)}");
    }

    private static void CompleteTrack(AacEncoder? encoder, AudioTrackKind kind)
    {
        if (encoder is null) return;
        try { encoder.Complete(); }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"Завершение AAC {kind}, последняя граница {encoder.LastOutputEndTicks}: {ex.Message}", ex);
        }
    }

    private static void EncodeTrack(AacEncoder? encoder, AudioTrackKind kind, float[] samples, long pts)
    {
        if (encoder is null) return;
        try { encoder.Encode(samples, BlockFrames, pts); }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                $"AAC {kind}, PCM {pts}, последняя граница {encoder.LastOutputEndTicks}: {ex.Message}", ex);
        }
    }

    private static string Describe(AudioTimeline? line, WasapiSource? source)
    {
        if (line is null) return "нет";
        var (late, evicted, lateFrames, evictedFrames) = line.TakeReadStatistics();
        string text = $"поправка темпа {line.Correction * 1e6:+0;-0;0} ppm, разрывов {line.Resyncs}";
        if (source is not null)
        {
            var stats = source.TakeMinuteStats();
            string peakText = stats.Peak < 1e-4f ? "пик тихо" : $"пик {20 * MathF.Log10(stats.Peak):F1} дБ";
            text += $", {peakText}, QPC {stats.LastQpcSkewMs:+0;-0;0} мс";
            if (stats.QpcOffsetMs != 0) text += $", сдвиг {stats.QpcOffsetMs:+0;-0;0} мс";
            if (stats.QpcRebases > 0) text += $", поправок QPC {stats.QpcRebases}";
            text += $", пакетов {stats.Packets}";
            if (stats.SilentPackets > 0) text += $", тихих {stats.SilentPackets}";
        }
        if (lateFrames != 0 || evictedFrames != 0)
            text += $", за границами шкалы: не поступило {lateFrames}, вытеснено {evictedFrames} отсчётов на канал " +
                    $"(целых блоков {late}/{evicted})";
        return text;
    }

    private static string Db(Limiter limiter)
    {
        float min = limiter.MinGain;
        limiter.MinGain = 1f;
        return min >= 0.999f ? "не срабатывал" : $"до {20 * MathF.Log10(min):F1} дБ";
    }

    private static float Peak(ReadOnlySpan<float> block)
    {
        float peak = 0;
        foreach (float v in block) { float a = MathF.Abs(v); if (a > peak) peak = a; }
        return Math.Min(1f, peak);
    }

    /// <summary>Перед сменой устройства дочитать уже захваченный PCM и
    /// задержанные пакеты AAC. Граница фиксируется до отключения источников.</summary>
    internal void FinishInput()
    {
        if (_running && _thread is { } mixer && Thread.CurrentThread != mixer)
        {
            Interlocked.Exchange(ref _finishAt, NowTicks());
            if (!mixer.Join(500)) Log.Warn("Audio", "Не удалось дочитать звук до смены устройства за 500 мс");
        }
        Stop();
    }

    public void Stop()
    {
        lock (_sync)
        {
            Interlocked.Increment(ref _generation);
            _running = false;
        }
        PulseDeviceArrived();
        _processWatch?.Dispose();
        _processWatch = null;
        try
        {
            if (_deviceWatcher is not null && _deviceWatchEnumerator is not null)
                _deviceWatchEnumerator.UnregisterEndpointNotificationCallback(_deviceWatcher);
        }
        catch (Exception ex) { Log.Warn("Audio", $"Снятие подписки устройств: {ex.Message}"); }
        _deviceWatcher = null;
        _deviceWatchEnumerator?.Dispose();
        _deviceWatchEnumerator = null;

        var worker = _thread;
        if (worker is not null && worker != Thread.CurrentThread && !worker.Join(1000))
            Log.Warn("Audio", "Микшер не завершился за секунду, его кодеры будут освобождены при выходе потока");
        _thread = null;
        ProcessSlot[] slots;
        WasapiSource? game, mic;
        lock (_sync)
        {
            game = _game; _game = null;
            mic = _mic; _mic = null;
            slots = _slots;
            _slots = [];
            _gameProcesses = [];
            RefreshProcessInputs();
            // Если открытие источника сорвалось раньше запуска, владельца ещё нет.
            if (worker is null) ReleaseEncoders([_gameEncoder, _micEncoder, _mixEncoder]);
            _gameEncoder = null; _micEncoder = null; _mixEncoder = null;
            _gameLine = null; _micLine = null;
            _silentLoopbackPolicy.Reset();
            _silentLoopbackExhaustedLogged = false;
            _silentRecoveryActive = false;
        }
        // Обработчик Failed берёт _sync, поэтому ждём потоки захвата без этого замка.
        game?.Dispose();
        mic?.Dispose();
        foreach (var slot in slots) slot.Source?.Dispose();
        GamePeak = MicPeak = 0;
    }

    public void Dispose() => Stop();
}
