using Vortice.MediaFoundation;
using Aura.Core.Audio;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Encoding;
using Aura.Core.GameDetection;
using Aura.Core.Logging;
using Aura.Core.Saving;
using Aura.Core.Settings;
using Aura.Core.Storage;
using Aura.Core.SystemIntegration;

namespace Aura.Core.Engine;

/// <summary>
/// Состояние конвейера. <see cref="CaptureBlocked"/> — терминальное: захват не
/// восстановился в этом процессе, но накопленный RAM-повтор цел и доступен для
/// сохранения. Из него не начинается автоматическое восстановление: выход,
/// который удерживает незавершившаяся сессия DDA, освободит только выход из
/// процесса (см. <see cref="Capture.HeldCaptureOutputs"/>).
/// </summary>
public enum EngineState { Stopped, Running, Saving, Recovering, CaptureBlocked }

/// <summary>
/// Главный движок Instant Replay: конвейер
/// WGC (BGRA, VRAM) → VideoProcessor (NV12, VRAM) → HW MFT (NVENC/AMF/QSV)
/// → кольцевой RAM-буфер сжатых кадров; параллельно AudioMixer → аудиобуфер.
/// SaveReplay() делает мгновенный снимок буферов и в фонеремуксит в MP4.
/// </summary>
public sealed partial class ReplayEngine : IDisposable
{
    private static readonly TimeSpan ScreenshotFreshFrameWait = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Предельный возраст кадра, который скриншот согласен взять у буфера.
    ///
    /// Полсекунды — граница, за которой картинка перестаёт быть «тем, что на экране».
    /// Выше — уже другое содержимое: человек успел переключить окно, закрыть меню,
    /// свернуть игру. Такой кадр отдавать нельзя, лучше открыть свою сессию захвата.
    /// </summary>
    private static readonly TimeSpan ScreenshotMaxFrameAge = TimeSpan.FromMilliseconds(500);

    private readonly SettingsManager _settings;
    private readonly StorageManager _storage;

    /// <summary>
    /// Текущий видеоконвейер целиком (см. <see cref="PipelineSession"/>). Пересборка
    /// ставит сюда новый объект; старый разбирается или бросается целиком.
    /// </summary>
    private volatile PipelineSession _pipeline = new(0);

    /// <summary>
    /// Монитор и его размер, под которые собран текущий конвейер. По ним смена
    /// набора дисплеев отличает «наш экран пропал или сменился» от «что-то поменялось
    /// где-то ещё».
    /// </summary>
    private int _pipelineMonitorIndex;
    private string? _pipelineMonitorIdentity;
    public bool IsCapturingMonitor(int monitorIndex) => _pipelineOpen &&
        string.Equals(MonitorLayout.IdentityFor(monitorIndex), _pipelineMonitorIdentity, StringComparison.OrdinalIgnoreCase);
    private (int Width, int Height)? _pipelineCanvas;
    private readonly RecordingOutputLock _outputLock = new();
    private readonly AudioMixerEngine _audio = new();
    private readonly CaptureHealthPolicy _captureHealth = new();
    private readonly GameCaptureRecoveryCoordinator _gameCaptureRecovery;
    private CaptureBackend _captureBackend;
    private readonly CaptureBackend _preferredCaptureBackend;
    private readonly bool _captureBackendForced;
    private long _captureGeneration;
    private Action<CapturedSurface>? _captureFrameHandler;
    private Action<CaptureFailure>? _captureFailureHandler;
    private CancellationTokenSource? _recoveryCancellation;
    private DateTimeOffset _pipelineStartedAt;
    private long _lastSizeMismatchRestartMs = long.MinValue / 2;
    private const long SizeMismatchRestartIntervalMs = 5_000;
    private VideoCodec _bufferCodec;
    private int _bufferWidth, _bufferHeight, _bufferFps;
    private byte[]? _bufferSequenceHeader;
    private volatile bool _encodedStreamReady;
    private readonly object _captureTargetSync = new();
    private GameCaptureTarget? _lastVerifiedCaptureTarget;
    private GameCaptureTarget? _activeCaptureTarget;
    private long _ddaStormCount;

    private readonly ReplayVideoBuffer _videoBuffer = new();
    private readonly ReplayAudioBuffer _audioBuffer = new();

    /// <summary>
    /// Один замок на весь жизненный цикл: <see cref="Start"/>, <see cref="Stop"/> и
    /// снимок в <see cref="SaveReplay"/> взаимно исключают друг друга.
    ///
    /// ЗАЧЕМ. Звать эти три метода могут четверо: поток интерфейса, обработчик
    /// изменения настроек, вотчдог захвата и восстановление после потери устройства.
    /// Проверка «if (State != Stopped) return» без замка их не разводит: два Start
    /// подряд собирают два конвейера, два Stop освобождают энкодер дважды.
    /// Monitor реентерантен, поэтому Stop() из catch внутри Start() работает.
    /// </summary>
    private readonly object _lifecycle = new();

    /// <summary>
    /// Ворота «кадров в полёте». Обработчик кадра держит читательский замок на
    /// время работы с D3D, снос конвейера берёт писательский — и тем самым ждёт,
    /// пока текущий кадр досчитается.
    ///
    /// Без этого Stop() освобождал текстуры и контекст прямо под работающим
    /// Convert/SubmitFrame. Такое падение — access violation внутри драйвера,
    /// его не ловит ни try/catch в OnFrame, ни глобальный обработчик.
    /// </summary>
    private readonly ReaderWriterLockSlim _frameGate = new(LockRecursionPolicy.NoRecursion);
    private AutoResetEvent? _frameReady;
    private Thread? _frameWorker;
    private FrameWorkerToken? _frameWorkerToken;

    /// <summary>Конвейер собран и кадры можно обрабатывать. Гасится первым при сносе.</summary>
    private volatile bool _pipelineOpen;

    /// <summary>
    /// Остановку попросили снаружи — восстанавливать конвейер больше нельзя.
    ///
    /// ЗАЧЕМ. Задача восстановления после потери устройства делает до десяти
    /// попыток Start с паузами, то есть живёт около полуминуты. Если за это время
    /// человек выключил запись, она включала её обратно. Тот же флаг проверяют
    /// таймеры: Timer.Dispose не дожидается уже начатого колбэка, а SetState(Stopped)
    /// стоит в самом конце сноса — то есть проверки «State == Stopped» им мало.
    /// </summary>
    private volatile bool _stopRequested;
    private int _disposed;

    /// <summary>Идущее сохранение — Stop() обязан его дождаться, а не сносить буферы под ним.</summary>
    private Task? _saveTask;
    // После await у Task.CurrentId может не быть значения. Не ждём сами
    // себя, если обработчик публикации синхронно инициирует остановку.
    [ThreadStatic] private static ReplayEngine? _saveWorker;
    private readonly object _writerTasksSync = new();
    private readonly HashSet<Task> _writerTasks = [];
    private readonly object _pathSync = new();
    private readonly HashSet<string> _reservedPaths = new(StringComparer.OrdinalIgnoreCase);

    private volatile EngineState _state = EngineState.Stopped;
    private readonly object _stateSync = new();
    public EngineState State => _state;
    public event Action<EngineState>? StateChanged;

    /// <summary>
    /// Терминальная блокировка захвата. <see cref="_captureBlockRequested"/> не
    /// даёт сторожу и восстановлению запустить переход дважды; причина нужна
    /// интерфейсу, чтобы объяснить, что случилось.
    /// </summary>
    private volatile string? _captureBlockedReason;
    private int _captureBlockRequested;
    private int _captureBlockedNotified;
    /// <summary>
    /// Снимок буфера сделан — клип уже гарантирован, дальше только запись файла.
    /// Аргумент — длительность клипа в секундах. Именно по этому событию показывается
    /// уведомление: ждать конца записи, чтобы сказать «сохранено», незачем.
    /// </summary>
    public event Action<int>? ReplayCaptured;
    /// <summary>Файл дописан на диск: путь + фактическая длительность (сек).</summary>
    public event Action<string, int>? ReplaySaved;
    public event Action<string>? SaveFailed;
    /// <summary>Сообщение о нештатной ситуации для пользователя (потеря GPU, восстановление).</summary>
    public event Action<string>? Warning;

    public TimeSpan BufferedDuration => TimeSpan.FromTicks(_videoBuffer.BufferedDurationTicks);
    public long BufferedBytes => _videoBuffer.TotalBytes;

    /// <summary>Сколько видеопамяти занимает запись (МБ) и бюджет Windows. null — повтор выключен.</summary>
    public (long UsedMb, long BudgetMb)? VideoMemory
    {
        get
        {
            if (!_pipelineOpen || !_frameGate.TryEnterReadLock(0)) return null;
            try
            {
                return _pipelineOpen && _pipeline.Capture is { } capture
                    ? GpuInfo.Usage(capture.D3DDevice) : null;
            }
            finally { _frameGate.ExitReadLock(); }
        }
    }

    /// <summary>Метка активного энкодера для шапки UI, напр. "h264_nvenc".</summary>
    public string EncoderLabel => _pipeline.Encoder?.EncoderLabel ?? "";
    /// <summary>Вендор активного энкодера (NVIDIA/AMD/Intel).</summary>
    public string EncoderVendor => _pipeline.Encoder?.EncoderVendor ?? "";
    public CaptureBackend ActiveCaptureBackend => _captureBackend;
    /// <summary>Живые пиковые уровни аудио (0..1) — для индикаторов.</summary>
    public (float Game, float Mic) AudioLevels => (_audio.GamePeak, _audio.MicPeak);
    internal string AudioProcessTargets => _audio.ProcessTargets;

    /// <summary>Счётчики конвейера для панели «Обзор»: сколько кадров прошло каждую стадию.</summary>
    public (long Received, long Accepted, long Encoded, long Dropped, long Duplicated) FrameCounters =>
        (_pipeline.Capture?.FramesReceived ?? 0, _pipeline.Capture?.FramesAccepted ?? 0,
         _pipeline.Encoder?.FramesEncoded ?? 0, _pipeline.Encoder?.FramesDroppedRealQueue ?? 0, _pipeline.Encoder?.FramesDuplicated ?? 0);

    /// <summary>Размер кадра, который реально уходит в энкодер (после масштабирования).</summary>
    public (int Width, int Height) OutputSize => (_pipeline.Processor?.OutWidth ?? 0, _pipeline.Processor?.OutHeight ?? 0);

    /// <summary>Сколько занимает звуковая часть буфера повтора.</summary>
    public long BufferedAudioBytes => _audioBuffer.TotalBytes;

    /// <summary>Готовность текущего сохранения, 0..1 — для показа в UI вместо немой паузы.</summary>
    public double SaveProgress { get; private set; }

    /// <summary>
    /// Отдать последний захваченный кадр (для скриншота), не создавая вторую
    /// сессию захвата. На Windows 10 это единственный рабочий путь при включённом
    /// буфере: DXGI не даёт второй дупликации того же монитора.
    /// false — буфер выключен, вызывающий сделает свою одноразовую сессию.
    /// </summary>
    public bool TryUseLiveFrame(UseFrame use, bool allowStale) =>
        TryUseLiveFrame(use, withoutCursor: false, allowStale);

    /// <summary>Живой кадр без дорисованного курсора — для оверлея выделения области.</summary>
    public bool TryUseLiveFrameWithoutCursor(UseFrame use, bool allowStale) =>
        TryUseLiveFrame(use, withoutCursor: true, allowStale);

    private bool TryUseLiveFrame(UseFrame use, bool withoutCursor, bool allowStale)
    {
        // Те же ворота, что и у OnFrame: скриншот берёт кадр с живого устройства
        // захвата, и Stop() не должен освободить это устройство прямо во время чтения.
        // Причина отказа уходит в лог. Раньше false возвращался молча, и по логу
        // нельзя было отличить «конвейер пересобирается» от «все слоты кадров заняты».
        if (!_frameGate.TryEnterReadLock(TimeSpan.FromMilliseconds(50)))
        {
            Log.Info("Screenshot", "Живой кадр не отдан: конвейер пересобирается");
            return false;
        }
        try
        {
            var cap = _pipeline.Capture;
            var broker = _pipeline.FrameBroker;
            long generation = Interlocked.Read(ref _captureGeneration);
            if (cap is null || broker is null || !_pipelineOpen)
            {
                Log.Info("Screenshot", "Живой кадр не отдан: конвейер не запущен");
                return false;
            }
            bool used = broker.TryUseFreshestMonitor(
                generation,
                ScreenshotFreshFrameWait,
                allowStale ? TimeSpan.MaxValue : ScreenshotMaxFrameAge,
                texture => use(cap.D3DDevice, cap.D3DContext, texture),
                withoutCursor,
                out string rejection);
            if (!used)
                Log.Info("Screenshot", $"Живой кадр не отдан: {rejection} (источник {_captureBackend})");
            return used;
        }
        finally { _frameGate.ExitReadLock(); }
    }

    // ---- Обычная запись в файл («Начать запись») ----
    private ManualRecorder? _recorder;
    // Это именно желание человека, а не факт наличия текущего writer.
    // Во время recovery writer закрывается, но intent остаётся true; явная
    // команда «остановить» меняет его даже в промежутке между сегментами.
    private bool _continuousRecordingRequested;
    public bool IsRecordingToFile => _recorder is not null || _continuousRecordingRequested;

    /// <summary>Включает передачу записи фоновому писателю и закрытие предыдущей части.
    /// При занятом конвейере выход для обновления откладывается без блокировки UI.</summary>
    public bool HasPendingWrites
    {
        get
        {
            if (!Monitor.TryEnter(_lifecycle)) return true;
            try
            {
                if (_recorder is not null || _continuousRecordingRequested ||
                    Volatile.Read(ref _deferredSaves) != 0 || Volatile.Read(ref _saveCount) != 0 ||
                    _saveTask is { IsCompleted: false }) return true;
                lock (_writerTasksSync) return _writerTasks.Any(t => !t.IsCompleted);
            }
            finally { Monitor.Exit(_lifecycle); }
        }
    }

    /// <summary>Когда началась текущая запись в файл (UTC); null — не пишем.</summary>
    public DateTime? RecordingStartedUtc { get; private set; }

    /// <summary>
    /// Конвейер поднят только ради записи в файл: повтор человек не включал. Как
    /// только запись остановят, конвейер гасится сам.
    /// </summary>
    private volatile bool _recordingOnly;

    /// <summary>
    /// Повтор включён по-настоящему и кадры сейчас копятся. В терминальной
    /// блокировке <see cref="EngineState.CaptureBlocked"/> это false: захват
    /// остановлен, хотя накопленный буфер ещё доступен для сохранения — его
    /// отдаёт отдельное свойство <see cref="ReplayBufferAvailable"/>.
    /// </summary>
    public bool ReplayActive => _state is not (EngineState.Stopped or EngineState.CaptureBlocked) &&
                                !_recordingOnly;

    /// <summary>
    /// В памяти (или на диске) лежит повтор, который можно сохранить. Это так и
    /// после терминальной блокировки: пользователь обязан успеть сохранить клип
    /// до перезапуска приложения.
    /// </summary>
    public bool ReplayBufferAvailable => !_recordingOnly && (_state != EngineState.Stopped || _hasRescuedParts);

    /// <summary>Захват не восстановился в этом процессе; повтор сохранён и ждёт решения человека.</summary>
    public bool CaptureBlocked => _state == EngineState.CaptureBlocked;

    /// <summary>Почему захват заблокирован — для интерфейса и лога.</summary>
    public string? CaptureBlockedReason => _captureBlockedReason;

    /// <summary>Сколько идёт обычная запись; null — не пишем.</summary>
    public TimeSpan? RecordingElapsed => _recorder is { } r ? r.Elapsed.Elapsed : null;
    /// <summary>Номер текущей части файла (файл режется по достижении предела MP4).</summary>
    public int RecordingPart => _recorder?.PartCount ?? 0;
    public event Action<bool>? RecordingChanged;
    /// <summary>Успешное завершение обычной записи: путь + длительность (сек).</summary>
    public event Action<string, int>? RecordingSaved;

    /// <summary>
    /// Закрыта часть записи, которая продолжается следующим файлом (сменился
    /// формат видео или поток кодека). Уведомлять человека не о чем: запись для
    /// него одна и идёт дальше. Нужна только библиотеке.
    /// </summary>
    public event Action<string>? RecordingPartSaved;
    public event Action<string>? RecordingPartiallySaved;

    public ReplayEngine(SettingsManager settings, StorageManager storage)
        : this(settings, storage, RescueDirectories) { }

    internal ReplayEngine(SettingsManager settings, StorageManager storage, Func<IEnumerable<string>> backupDirectories)
    {
        _backupDirectories = backupDirectories;
        _settings = settings;
        _storage = storage;
        var selection = ScreenCaptureFactory.Selection;
        _captureBackend = selection.Backend;
        _preferredCaptureBackend = selection.Backend;
        _captureBackendForced = selection.Forced;
        _gameCaptureRecovery = new GameCaptureRecoveryCoordinator(
            _preferredCaptureBackend,
            _captureBackendForced,
            ScreenCaptureFactory.WgcAllowed,
            _captureHealth);
        // Проблемы со звуком должны доходить до человека сразу: немой клип
        // обнаруживается уже после того, как момент упущен
        _audio.Warning += ReportWarning;
        _audio.Faulted += ScheduleAudioRecovery;
        // Кадры AAC идут в кольцо звука всё время работы; выключенная дорожка там
        // просто не заведена.
        _audio.FrameEncoded += BufferReplayAudio;
        // Буфер потерял кадр (или начался заново после сохранения) и ждёт ключевой —
        // просим его у энкодера сразу, а не через две секунды штатной группы.
        _videoBuffer.KeyframeNeeded += () => _pipeline.Encoder?.RequestKeyframe();
        // Реакция на изменение настроек записи (см. ReplayEngine.Settings.cs)
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>Счётчики NVENC при включении повтора: при выключении печатаем разницу.</summary>
    private NvencStats.Snapshot? _replayNvencStats;

    public void Start()
    {
        lock (_lifecycle)
        {
            if (_state == EngineState.CaptureBlocked) throw CaptureBlockedStartException();
            // Человек включил повтор сам — значит спор о том, надо ли писать,
            // решён в его пользу, и накопленные системные причины паузы больше не
            // действуют. Без этой строки оставшаяся причина держала бы
            // _suspendedBySystem поднятым при работающем конвейере, и следующая
            // пауза не сработала бы вовсе: она выходит сразу, если считает, что уже
            // приостановила нас.
            ForgetSystemSuspend();
            if (_state == EngineState.Stopped) _replayNvencStats = NvencStats.Take();
            // Повтор включили во время записи «без повтора»: конвейер уже работает,
            // и после записи он теперь должен остаться включённым.
            if (_recordingOnly && _state != EngineState.Stopped)
            {
                EnableReplayDuringRecording();
                ReportState(_state);
                return;
            }
            _recordingOnly = false;
            StartWithFallbackLocked(preserveBuffers: false);
        }
    }

    /// <summary>
    /// Старт по автозапуску: дополнительно проверяет, что интерактивный рабочий
    /// стол активен и не заперт. Если сеанс ещё на экране блокировки (ARSO) или
    /// сработала системная пауза, запуск откладывается до разблокировки/возобновления.
    /// </summary>
    /// <returns>
    /// <see langword="true"/>, если конвейер уже работал или запущен;
    /// <see langword="false"/>, если запуск отложен до готовности рабочего стола.
    /// </returns>
    public bool StartFromAutostart()
    {
        lock (_lifecycle)
        {
            if (_state == EngineState.CaptureBlocked) throw CaptureBlockedStartException();
            if (_state != EngineState.Stopped) return true;

            DesktopSessionSnapshot snapshot = ProbeDesktop();
            if (!snapshot.InteractiveDesktopActive)
            {
                _stopRequested = false;
                _suspendedBySystem = true;
                _resumeNeedsDesktopSettle = true;
                if (snapshot.SessionLocked == true)
                {
                    _systemSuspendReasons.Add(SystemActivityWatcher.ReasonLocked);
                    _hasSystemSuspendReasons = true;
                    Log.Info("Engine", "Автозапуск при запертом сеансе — откладываю включение повтора до разблокировки");
                }
                else
                {
                    Log.Info("Engine", "Автозапуск на защищённом рабочем столе — откладываю включение повтора до возврата рабочего стола");
                    if (_systemSuspendReasons.Count == 0)
                        StartDeferredResumeLocked("Защищённый рабочий стол", requireSettle: true);
                }
                return false;
            }

            _systemSuspendReasons.Remove(SystemActivityWatcher.ReasonLocked);
            _hasSystemSuspendReasons = _systemSuspendReasons.Count > 0;
            if (_systemSuspendReasons.Count > 0)
            {
                _stopRequested = false;
                _suspendedBySystem = true;
                Log.Info("Engine", $"Автозапуск при активной системной паузе ({string.Join(", ", _systemSuspendReasons)}) — откладываю включение повтора");
                return false;
            }

            ForgetSystemSuspend();
            _replayNvencStats = NvencStats.Take();
            StartWithFallbackLocked(preserveBuffers: false);
            return true;
        }
    }

    private void StartWithFallbackLocked(bool preserveBuffers)
    {
        if (_state == EngineState.CaptureBlocked) throw CaptureBlockedStartException();
        if (_state != EngineState.Stopped) return;
        // Нет места на диске — повтор не включаем вовсе: копить в памяти клип,
        // который потом не поместится в файл, значит обмануть человека.
        if (!preserveBuffers && !_recordingOnly) RequireDiskSpaceForReplay(_settings.Current);
        if (!preserveBuffers)
        {
            _gameCaptureRecovery.Resume();
            Interlocked.Exchange(ref _ddaStormCount, 0);
            // Новая попытка человека: терминальные пометки сбрасываются, но
            // реестр удерживаемых выходов — нет, его снимает только освобождение
            // дупликации или выход из процесса.
            Interlocked.Exchange(ref _captureBlockRequested, 0);
            Interlocked.Exchange(ref _captureBlockedNotified, 0);
            _captureBlockedReason = null;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CaptureBackend desired = preserveBuffers ? _captureBackend : _preferredCaptureBackend;
        GameCaptureTarget? desiredTarget = preserveBuffers ? ActiveCaptureTarget() : RefreshCaptureTarget();
        if (!preserveBuffers)
        {
            CaptureBackendTargetSelection proactive = CaptureBackendPolicy.SelectForForeground(
                desired,
                activeTarget: null,
                desiredTarget,
                _captureBackendForced,
                foregroundUsesOpenGl: !_captureBackendForced && desired == CaptureBackend.Wgc &&
                                      OpenGlProcessProbe.UsesOpenGl(desiredTarget));
            // Стартуем сразу на дупликации ради OpenGL-игры — и дальше WGC не берём
            if (desired == CaptureBackend.Wgc && proactive.Backend == CaptureBackend.DesktopDuplication &&
                desiredTarget is GameCaptureTarget openGlGame)
                AvoidWgcFor(openGlGame);
            desired = proactive.Backend;
            desiredTarget = proactive.Target;
        }
        CaptureBackend candidate = _captureHealth.CanUse(desired, now)
            ? desired
            : MonitorFallbackFor(desired);

        try
        {
            StartLocked(
                preserveBuffers,
                candidate,
                candidate == CaptureBackend.MinecraftOpenGl
                    ? desiredTarget
                    : null);
        }
        catch (Exception ex) when (!_captureBackendForced)
        {
            CaptureBackend alternative = MonitorFallbackFor(candidate);
            if (!_captureHealth.TryStartupFallback(candidate, alternative, now,
                    DesktopDuplicationSource.IsTemporaryDuplicationFailure(ex))) throw;

            Log.Warn("Engine", $"Захват {candidate} не запустился — пробую {alternative}");
            // Неудачный Start очистил частично собранный pipeline как UserStop и
            // остановил coordinator. Это внутренний fallback, а не команда человека.
            _stopRequested = false;
            _gameCaptureRecovery.Resume();
            StartLocked(preserveBuffers, alternative);
        }
    }

    /// <summary>Про какой монитор уже сказали про HDR — повторять на каждом рестарте незачем.</summary>
    private int _hdrWarnedMonitor = -1;

    /// <summary>
    /// Сказать человеку, что монитор в HDR, а запись будет выцветшей.
    ///
    /// ЗАЧЕМ ГОВОРИТЬ, А НЕ ЧИНИТЬ НА МЕСТЕ. Весь тракт захвата восьмибитный, и
    /// система свёртывает HDR-рабочий стол в восемь бит без тональной компрессии.
    /// Настоящее лечение — свой HDR-тракт, это отдельная работа. Но человек, увидев
    /// блёклую запись, идёт крутить битрейт и кодек, где причины нет вовсе; одна
    /// строка в уведомлении экономит ему этот вечер.
    ///
    /// Говорим один раз на монитор: конвейер пересобирается при каждой смене режима
    /// экрана, и повторять это на каждый Alt-Tab нельзя.
    /// </summary>
    private void WarnIfMonitorIsHdr(int monitorIndex)
    {
        if (MonitorColorSpace.Detect(monitorIndex) is not { } state) return;

        Log.Info("Capture", $"Монитор #{monitorIndex}: {state.Description}");
        if (!state.Hdr || _hdrWarnedMonitor == monitorIndex) return;

        _hdrWarnedMonitor = monitorIndex;
        Log.Warn("Capture", "Монитор работает в HDR — запись будет бледнее картинки на экране");
        ReportWarning(Loc.Text("На мониторе включён HDR. Запись выйдет бледной и тёмной: " +
                        "захват идёт в восьми битах. Отключите HDR в Windows на время записи.", "HDR is on. The 8-bit recording will look dim and washed out. Turn off HDR in Windows while recording."));
    }

    private CaptureBackend MonitorFallbackFor(CaptureBackend backend) =>
        backend == CaptureBackend.MinecraftOpenGl
            ? _preferredCaptureBackend
            // На Windows 10 запасного мониторного источника нет: WGC дал бы рамку.
            : !ScreenCaptureFactory.WgcAllowed || _gameCaptureRecovery.AvoidWgc
            ? CaptureBackend.DesktopDuplication
            : CaptureBackendPolicy.Alternative(backend);

    private Exception CaptureBlockedStartException()
    {
        try
        {
            var s = _settings.Current;
            int index = MonitorLayout.Resolve(s.MonitorIndex, s.MonitorDeviceId);
            string identity = MonitorLayout.IdentityFor(index);
            if (HeldCaptureOutputs.IsHeld(identity, out HeldCaptureOutput held))
                return new CaptureOutputHeldException(held);
        }
        catch (Exception ex)
        {
            Log.Warn("Engine", $"Не удалось проверить удерживаемый выход: {ex.Message}");
        }

        return new InvalidOperationException(
            Loc.Text("Захват не восстановился после зависания. Накопленный повтор можно сохранить. " +
            "Для продолжения перезапустите Aura.", "Capture did not recover after freezing. You can save the buffered replay. Restart Aura to continue."));
    }

    private static bool BackendUsesHeldDdaOutput(
        CaptureBackend backend,
        int monitorIndex,
        out HeldCaptureOutput held)
    {
        held = null!;
        bool usesDdaOutput = backend == CaptureBackend.DesktopDuplication ||
                             (backend == CaptureBackend.MinecraftOpenGl && !ScreenCaptureFactory.WgcAllowed);
        if (!usesDdaOutput) return false;
        // Изолированный воркер работает в другом процессе: пометка «выход занят
        // незавершившейся сессией этого процесса» к нему не относится — воркер
        // можно убить и поднять заново, Windows освободит дупликацию.
        if (CaptureHostPolicy.UseRemoteDda) return false;
        try
        {
            return HeldCaptureOutputs.IsHeld(MonitorLayout.IdentityFor(monitorIndex), out held);
        }
        catch (Exception ex)
        {
            Log.Warn("Capture", $"Не удалось проверить удерживаемый выход монитора #{monitorIndex}: {ex.Message}");
            return false;
        }
    }

    private void StartLocked(
        bool preserveBuffers,
        CaptureBackend backend,
        GameCaptureTarget? requestedTarget = null)
    {
        if (_state != EngineState.Stopped && !(preserveBuffers && _state == EngineState.Recovering))
            throw new InvalidOperationException("Видеоконвейер ещё не остановлен");
        if (preserveBuffers && _stopRequested)
            throw new OperationCanceledException("Автовосстановление отменено человеком");
        if (!preserveBuffers) _stopRequested = false;
        var s = preserveBuffers ? ActivePipelineSettings : _settings.Current;
        try
        {
            var (monitorIndex, sourceTarget) = ResolveCaptureSource(s, backend, requestedTarget);
            var applied = PipelineConfig.From(s);
            _captureBackend = backend;
            InitializeReplayBuffers(s, preserveBuffers);
            if (!preserveBuffers) _profileBeforeRejectedChange = null;

            // Единственный владелец назначается до первого нативного вызова.
            // StopLocked видит даже частично собранный сеанс и освобождает его по порядку.
            var session = BeginCaptureSession();
            var capture = PrepareCaptureSource(session, s, monitorIndex, sourceTarget);
            var geometry = ResolveCaptureGeometry(s, capture, monitorIndex);
            var processor = ConfigureVideoProcessor(session, s, capture, geometry, sourceTarget);
            var (validateHeader, previousHeader) = PrepareReplayRestart(s, processor, preserveBuffers);
            var encoder = ConfigureVideoEncoder(session, s, capture, processor, geometry);
            ConnectEncodedFrames(session, s, (processor.OutWidth, processor.OutHeight), encoder,
                validateHeader, previousHeader);
            StartCaptureSource(session, capture);
            StartLiveAudio(s, preserveBuffers);

            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            SetState(EngineState.Running);
            StartStatsTimer();
            StartCaptureWatchdog();
            StartCaptureProbe();
            StartGameTracker(preserveHistory: preserveBuffers);
            _appliedConfig = applied;
            _requiresRestart = false;
            Log.Info("Engine", "Instant Replay включен");
        }
        catch (Exception ex)
        {
            RollbackFailedStart(ex, preserveBuffers);
            throw;
        }
    }

    private void RollbackFailedStart(Exception startupFailure, bool preserveBuffers)
    {
        Log.Error("Engine", startupFailure);
        try { StopLocked(preserveBuffers ? PipelineStopIntent.CaptureRestart : PipelineStopIntent.UserStop); }
        catch (Exception rollbackFailure)
        {
            // Сохраняем исходный тип ошибки для политики восстановления.
            Log.Error("Engine", $"Не удалось завершить откат запуска конвейера #{_pipeline.Id}: {rollbackFailure}");
        }
    }

    private (int MonitorIndex, GameCaptureTarget? SourceTarget) ResolveCaptureSource(
        AppSettings s, CaptureBackend backend, GameCaptureTarget? requestedTarget)
    {
        int monitorIndex = MonitorLayout.Resolve(s.MonitorIndex, s.MonitorDeviceId);
        if (string.IsNullOrEmpty(s.MonitorDeviceId))
        {
            string identity = MonitorLayout.IdentityFor(monitorIndex);
            _settings.Update(x => x.MonitorDeviceId = identity, "monitor-identity");
        }

        // Выход, который удерживает незавершившаяся сессия DDA, нельзя открывать
        // заново ни при обычном старте, ни при автовосстановлении, ни при
        // мониторной части Minecraft. Проверка стоит до создания любых
        // GPU-объектов, чтобы не тратить нативный вызов и не плодить
        // E_INVALIDARG — цикл восстановления распознаёт это исключение и
        // переходит в терминальное состояние с сохранённым повтором.
        if (BackendUsesHeldDdaOutput(backend, monitorIndex, out HeldCaptureOutput heldOutput))
            throw new CaptureOutputHeldException(heldOutput);
        GameCaptureTarget? sourceTarget = null;
        if (backend == CaptureBackend.MinecraftOpenGl)
        {
            GameCaptureTarget target = requestedTarget ?? _gameCaptureRecovery.Target ??
                throw new InvalidOperationException("Для игрового capture нет проверенного окна");
            GameCaptureTarget? verified = ForegroundGameWindowProbe.TrySelect(
                monitorIndex,
                target);
            if (verified is not GameCaptureTarget current ||
                !current.HasSameIdentity(target) ||
                current.Revision != target.Revision)
            {
                throw new InvalidOperationException("Игровое окно изменилось перед запуском capture");
            }
            if (!CaptureBackendPolicy.IsMinecraftOpenGlTarget(current))
                throw new InvalidOperationException("OpenGL capture разрешён только для Minecraft javaw");
            sourceTarget = current;
            _gameCaptureRecovery.ObserveTarget(current);
        }
        return (monitorIndex, sourceTarget);
    }

    private PipelineSession BeginCaptureSession()
    {
        if (!_pipeline.IsEmpty && _pipeline.Encoder?.ResourcesAbandoned != true)
            throw new InvalidOperationException($"Не завершена разборка перед запуском: {_pipeline}");
        var session = new PipelineSession(Interlocked.Increment(ref _captureGeneration));
        _pipeline = session;
        return session;
    }

    private IScreenCapture PrepareCaptureSource(PipelineSession session, AppSettings s, int monitorIndex,
                                                GameCaptureTarget? sourceTarget)
    {
        var capture = session.Capture = ScreenCaptureFactory.Create(CaptureSourceRequest.Create(
            _captureBackend, monitorIndex, sourceTarget) with { MonitorIdentity = s.MonitorDeviceId });
        capture.Prepare(monitorIndex, s.Fps, s.RecordCursor, session.Id);
        session.CaptureAdapter = GpuInfo.Of(capture.D3DDevice);
        lock (_captureTargetSync) _activeCaptureTarget = sourceTarget;
        WarnIfMonitorIsHdr(monitorIndex);
        return capture;
    }

    private readonly record struct CaptureGeometry(int CanvasWidth, int CanvasHeight, (int Width, int Height) Output);

    private CaptureGeometry ResolveCaptureGeometry(AppSettings s, IScreenCapture capture, int monitorIndex)
    {
        var monitorCanvas = MonitorLayout.For(monitorIndex);
        _pipelineMonitorIndex = monitorIndex;
        _pipelineMonitorIdentity = s.MonitorDeviceId;
        _pipelineCanvas = monitorCanvas is { } mc ? (mc.Width, mc.Height) : null;
        // Кадры Desktop Duplication ровно того размера, что дупликация прочитала у
        // выхода. Границы монитора читаются отдельным вызовом и посреди смены режима
        // экрана могут уже (или ещё) показывать другой размер — тогда брокер и
        // видеопроцессор собирались под чужие кадры, и запись выходила чёрной.
        bool canvasFromCapture = _captureBackend == CaptureBackend.DesktopDuplication;
        int canvasWidth = canvasFromCapture ? capture.Width : monitorCanvas?.Width ?? capture.Width;
        int canvasHeight = canvasFromCapture ? capture.Height : monitorCanvas?.Height ?? capture.Height;
        if (canvasFromCapture && monitorCanvas is { } bounds &&
            (bounds.Width != canvasWidth || bounds.Height != canvasHeight))
            Log.Info("Capture", $"Границы монитора {bounds.Width}x{bounds.Height}, дупликация " +
                                $"{canvasWidth}x{canvasHeight} — конвейер собираю под дупликацию");

        // Размер записи закреплён на весь сеанс (см. RecordingOutputLock): берётся
        // из разрешения рабочего стола при первом старте и не перечитывается на
        // пересборках, когда система посреди смены режима может показывать чужой
        // размер. Кадр другого размера или пропорции растягивается на весь выход.
        var desktopMode = MonitorLayout.DesktopModeFor(monitorIndex);
        var outputBase = _outputLock.Resolve(
            s.MonitorDeviceId!, s.VerticalResolution, desktopMode, (canvasWidth, canvasHeight), out bool outputReused);
        Log.Info("Capture", $"Размеры: {_captureBackend}, монитор #{monitorIndex}; источник {canvasWidth}x{canvasHeight}, " +
                            $"границы {(monitorCanvas is { } b ? $"{b.Width}x{b.Height}" : "?")}, " +
                            $"рабочий стол {(desktopMode is { } d ? $"{d.Width}x{d.Height}" : "?")}; база записи " +
                            $"{outputBase.Width}x{outputBase.Height} " +
                            (outputReused ? "(закреплена в сеансе)" : "(закреплена сейчас)") +
                            $", вертикаль в настройках {s.VerticalResolution}");
        return new CaptureGeometry(canvasWidth, canvasHeight, outputBase);
    }

    private VideoProcessorNv12 ConfigureVideoProcessor(PipelineSession session, AppSettings s, IScreenCapture capture,
                                                     CaptureGeometry geometry, GameCaptureTarget? sourceTarget)
    {
        var (canvasWidth, canvasHeight, outputBase) = geometry;
        bool wantTenBit = VideoEncoder.SupportsTenBit(s.Codec) &&
                          s.BitDepth is VideoBitDepth.Auto or VideoBitDepth.Ten;

        session.GpuTimer = new Diagnostics.GpuStageTimer(capture.D3DDevice);

        var processor = session.Processor = new VideoProcessorNv12(capture.D3DDevice, capture.D3DContext);
        try
        {
            processor.Configure(canvasWidth, canvasHeight, s.VerticalResolution, s.Fps, wantTenBit,
                                 outputBase);
        }
        catch (Exception ex) when (wantTenBit)
        {
            // Последняя страховка десяти бит. Всё, что можно было спросить у
            // драйвера, мы спросили, но отказать он вправе и на любом другом
            // шаге. Запись важнее глубины цвета, поэтому молча берём восемь бит
            // вместо того, чтобы не включиться вовсе.
            Log.Warn("Capture", $"Десять бит не настроились ({ex.Message}) — беру восемь");
            processor.Configure(canvasWidth, canvasHeight, s.VerticalResolution, s.Fps,
                                 preferTenBit: false, outputBase);
        }

        // Уменьшение — своим фильтром Ланцоша, а видеопроцессору остаётся только
        // перевод цвета в том же размере (см. LanczosScaler).
        session.Scaler = LanczosScaler.TryCreate(capture.D3DDevice, capture.D3DContext,
                                          canvasWidth, canvasHeight, processor.OutWidth, processor.OutHeight);
        if (session.Scaler is not null)
        {
            bool tenBit = processor.TenBit;
            try
            {
                processor.Configure(session.Scaler.OutWidth, session.Scaler.OutHeight, session.Scaler.OutHeight, s.Fps, tenBit,
                                     (session.Scaler.OutWidth, session.Scaler.OutHeight));
            }
            catch (Exception ex)
            {
                Log.Warn("Capture", $"Видеопроцессор не принял уменьшенный кадр ({ex.Message}) — масштабирует он сам");
                session.Scaler.Dispose();
                session.Scaler = null;
                processor.Configure(canvasWidth, canvasHeight, s.VerticalResolution, s.Fps, tenBit, outputBase);
            }
        }

        session.FrameBroker = new GpuCaptureFrameBroker(
            capture.D3DDevice,
            capture.D3DContext,
            canvasWidth,
            canvasHeight,
            separateCursor: _captureBackend is
                CaptureBackend.DesktopDuplication or
                CaptureBackend.MinecraftOpenGl,
            session.Id,
            targetRevision: sourceTarget?.Revision ?? 0,
            hybridEpisode: _captureBackend == CaptureBackend.MinecraftOpenGl);
        return processor;
    }

    private (bool ValidateHeader, byte[]? PreviousHeader) PrepareReplayRestart(
        AppSettings s, VideoProcessorNv12 processor, bool preserveBuffers)
    {
        if (!preserveBuffers || _recordingOnly) return default;
        bool compatible = _bufferCodec == s.Codec && _bufferWidth == processor.OutWidth &&
                          _bufferHeight == processor.OutHeight && _bufferFps == s.Fps;
        if (!compatible)
        {
            RescuePreviousFormat();
            return default;
        }
        return _videoBuffer.TotalBytes > 0 ? (true, _bufferSequenceHeader) : default;
    }

    private VideoEncoder ConfigureVideoEncoder(PipelineSession session, AppSettings s, IScreenCapture capture,
                                               VideoProcessorNv12 processor, CaptureGeometry geometry)
    {
        var (canvasWidth, canvasHeight, outputBase) = geometry;
        long generation = session.Id;
        var encoder = session.Encoder = new VideoEncoder();
        // Неисправимая ошибка энкодера: захват ни при чём, поэтому вид сбоя
        // DeviceLost — пересборка на том же захвате, энкодер будет уже MFT.
        encoder.Failed += reason => OnCaptureFailed(new CaptureFailure(
            CaptureFailureKind.DeviceLost,
            new InvalidOperationException(reason),
            $"энкодер: {reason}",
            generation,
            ActiveCaptureTarget()?.Revision ?? 0), generation);
        encoder.BitrateMode = s.BitrateMode;
        encoder.Initialize(capture.D3DDevice, processor.OutWidth, processor.OutHeight,
                           s.Fps, s.BitrateBps, s.Codec, processor.TenBit);
        session.EncoderAdapter = GpuInfo.ForEncoder(session.CaptureAdapter, encoder.DirectNvenc, encoder.MftAdapterLuid);

        // Видеопроцессор согласился писать десять бит, а энкодер их не принял.
        // Форматы обязаны совпадать, поэтому переводим процессор обратно на NV12.
        // Случай редкий, но молча отдавать P010 в восьмибитный вход нельзя.
        if (processor.TenBit && !encoder.TenBit)
        {
            Log.Info("Capture", "Возвращаю видеопроцессор на восемь бит вслед за энкодером");
            if (session.Scaler is not null)
                processor.Configure(session.Scaler.OutWidth, session.Scaler.OutHeight, session.Scaler.OutHeight, s.Fps,
                                     preferTenBit: false, (session.Scaler.OutWidth, session.Scaler.OutHeight));
            else
                processor.Configure(canvasWidth, canvasHeight, s.VerticalResolution, s.Fps,
                                     preferTenBit: false, outputBase);
        }
        return encoder;
    }

    private void ConnectEncodedFrames(PipelineSession session, AppSettings s, (int Width, int Height) dimensions,
                                      VideoEncoder encoder, bool validateSequenceHeader, byte[]? previousSequenceHeader)
    {
        bool awaitingRestartKeyframe = validateSequenceHeader;
        // Параметры старой части буфера: ниже поля переписываются под новый энкодер
        var (previousCodec, previousWidth, previousHeight, previousFps) =
            (_bufferCodec, _bufferWidth, _bufferHeight, _bufferFps);
        var previousTracks = _trackModeAtRestart ?? _appliedConfig?.TrackMode ?? s.TrackMode;
        if (!awaitingRestartKeyframe) _trackModeAtRestart = null;
        _encodedStreamReady = !awaitingRestartKeyframe;
        encoder.FrameEncoded += frame =>
        {
            // Пакет брошенного энкодера: после пересборки зависшая цепочка
            // остаётся жить (см. AbandonWedgedPipeline) и может выдать кадр уже
            // в новый повтор, подменив заголовок кодека. В буфер пишет только
            // текущий энкодер.
            if (!ReferenceEquals(_pipeline, session) || !ReferenceEquals(Volatile.Read(ref session.Encoder), encoder)) return;
            // До первого keyframe нового MFT кадры не добавляем: их
            // нельзя декодировать от старого GOP. На keyframe уже доступен
            // sequence header и можно безопасно решить, сохранять ли хвост.
            if (awaitingRestartKeyframe)
            {
                if (!frame.IsKeyframe) return;
                byte[]? currentSequenceHeader = encoder.TryGetSequenceHeader();
                lock (_rescueSync)
                {
                    if (!ReferenceEquals(_pipeline, session) || !ReferenceEquals(Volatile.Read(ref session.Encoder), encoder)) return;
                    if (!EncodedStreamCompatibility.SameSequenceHeader(
                            previousSequenceHeader, currentSequenceHeader))
                    {
                        // Склеить со старыми кадрами нельзя, но и стирать их незачем:
                        // см. ReplayEngine.Rescue.cs
                        Log.Warn("Engine", "Параметры новой сессии энкодера отличаются — " +
                                           "старая часть повтора уходит в отдельный файл");
                        RescueBufferBeforeFormatChange(previousSequenceHeader, previousCodec,
                                                       previousWidth, previousHeight, previousFps, previousTracks);
                    }
                    _trackModeAtRestart = null;
                    _bufferSequenceHeader = currentSequenceHeader;
                    awaitingRestartKeyframe = false;
                    _encodedStreamReady = true;
                    if (!_recordingOnly) _videoBuffer.Add(frame);
                }
                return;
            }
            if (frame.IsKeyframe)
            {
                byte[]? currentSequenceHeader = encoder.TryGetSequenceHeader();
                lock (_rescueSync)
                {
                    _bufferSequenceHeader = currentSequenceHeader;
                }
            }
            if (!_recordingOnly) _videoBuffer.Add(frame);
        };
        _bufferCodec = s.Codec;
        _bufferWidth = dimensions.Width;
        _bufferHeight = dimensions.Height;
        _bufferFps = s.Fps;
    }

    private void StartCaptureSource(PipelineSession session, IScreenCapture capture)
    {
        long generation = session.Id;
        // Сначала подписываем полностью готовый конвейер и только потом запускаем
        // источник: так не теряется единственный первый кадр статичного DDA-экрана.
        _captureFrameHandler = frame => OnCapturedSurface(frame, generation);
        _captureFailureHandler = failure => OnCaptureFailed(failure, generation);
        capture.FrameArrived += _captureFrameHandler;
        capture.Failed += _captureFailureHandler;
        _pipelineOpen = true;
        StartFrameWorker(generation);
        capture.Start();
        // Источник сам не оживёт после потери устройства — пересобираем конвейер.
        // Для WGC это единственный путь: там кадры приходят в колбэк WinRT, из
        // которого исключение не выпустить, не уронив процесс.
        _pipelineStartedAt = DateTimeOffset.UtcNow;
    }

    private void StartLiveAudio(AppSettings s, bool preserveBuffers)
    {
        ApplyLiveAudioSettings(s);
        if (!preserveBuffers && (s.CaptureGameAudio || s.CaptureMicrophone))
        {
            _audio.Start(s.CaptureGameAudio, s.CaptureMicrophone, s.RenderDeviceId, s.CaptureDeviceId, s.GameAudioProcess, s.TrackMode == AudioTrackMode.Mixed);
            if (!_recordingOnly) _audioBuffer.NoteSourceChange(_audio.StartedAtTicks);
        }
    }

    private void OnCapturedSurface(in CapturedSurface surface, long observedGeneration)
    {
        if (surface.Generation != observedGeneration ||
            observedGeneration != Interlocked.Read(ref _captureGeneration)) return;
        // Идёт снос конвейера — кадр уже некуда девать. Ждать нельзя: поток захвата
        // заблокировал бы сам снос, которого он дожидается.
        if (!_frameGate.TryEnterReadLock(0)) return;
        try
        {
            if (!_pipelineOpen || _pipeline.FrameBroker is null) return;
            long copyStart = Diagnostics.PipelineProbe.Now();
            if (!_pipeline.FrameBroker.Publish(surface)) return;
            long copyEnd = Diagnostics.PipelineProbe.Now();
            Diagnostics.PipelineProbe.CaptureCopy.Add(copyStart, copyEnd);
            _pipeline.CapturePublishTime.Add(System.Diagnostics.Stopwatch.GetElapsedTime(copyStart, copyEnd).TotalMilliseconds);
            _frameReady?.Set();
        }
        catch (CaptureFrameSizeMismatchException ex)
        {
            // Кадр другого размера в брокер не скопировать: без пересборки запись
            // так и останется чёрной. Пересборка — не чаще раза в несколько секунд:
            // если размеры не сошлись и после неё, лучше застывший кадр, чем шторм
            // перезапусков на каждом кадре.
            long nowMs = Environment.TickCount64;
            if (nowMs - Interlocked.Read(ref _lastSizeMismatchRestartMs) < SizeMismatchRestartIntervalMs) return;
            Interlocked.Exchange(ref _lastSizeMismatchRestartMs, nowMs);
            Log.Warn("Engine", $"Кадр не того размера ({ex.Message}) — пересобираю конвейер");
            OnCaptureFailed(new CaptureFailure(
                CaptureFailureKind.CaptureFormatChanged, ex, $"размер кадра изменился: {ex.Message}",
                observedGeneration, surface.TargetRevision), observedGeneration);
        }
        catch (Exception ex)
        {
            // Сброс/пропажа устройства — единственная ошибка кадра, из которой конвейер
            // сам не выберется: все объекты D3D мертвы, нужно пересобирать с нуля.
            if (DeviceLoss.IsDeviceLost(ex))
            {
                OnCaptureFailed(new CaptureFailure(
                    CaptureFailureKind.DeviceLost, ex, $"ошибка кадра: {ex.Message}",
                    observedGeneration, surface.TargetRevision), observedGeneration);
                return;
            }
            Log.Error("Engine", $"Кадр пропущен: {ex.Message}\n{ex}");
        }
        finally { _frameGate.ExitReadLock(); }
    }

    private sealed class FrameWorkerToken
    {
        public volatile bool Running = true;
        public long LastConvertedTicks = long.MinValue;
    }

    private void StartFrameWorker(long generation)
    {
        if (_frameWorkerToken is not null)
            throw new InvalidOperationException("Обработчик кадров уже запущен");

        var token = new FrameWorkerToken();
        _frameWorkerToken = token;
        if (PullPacing.Enabled)
        {
            _pipeline.Encoder!.PreparePullFrame = () =>
            {
                if (token.Running) ProcessLatestFrame(generation, token);
            };
            return;
        }
        var ready = _frameReady = new AutoResetEvent(false);
        _frameWorker = new Thread(() => FrameWorkerLoop(token, generation, ready))
        {
            IsBackground = true,
            Name = "AuraFrameWorker",
            Priority = ThreadPriority.AboveNormal
        };
        _frameWorker.Start();
    }

    private void FrameWorkerLoop(FrameWorkerToken token, long generation, AutoResetEvent ready)
    {
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "AuraFrameWorker");
        while (token.Running)
        {
            // В режиме push у статичного рабочего стола нет сигнала от захвата.
            var overlays = Services.Plugins.Overlays;
            if (!ready.WaitOne(overlays.Layers.Length > 0 ? 16 : 100) &&
                Services.Plugins.Overlays.ChangedAt <= token.LastConvertedTicks) continue;
            if (!token.Running) break;
            ProcessLatestFrame(generation, token);
        }
    }

    private void ProcessLatestFrame(long generation, FrameWorkerToken token)
    {
        if (generation != Interlocked.Read(ref _captureGeneration) ||
            !_frameGate.TryEnterReadLock(0)) return;

        try
        {
            // Брошенный worker может проснуться после пересборки: все стадии — из его сессии.
            var pipeline = _pipeline;
            if (!_pipelineOpen || pipeline.Id != generation || pipeline.FrameBroker is null) return;
            var overlays = Services.Plugins.Overlays;
            if (overlays.TimestampFor(pipeline.FrameBroker.LatestTimestamp) <= token.LastConvertedTicks ||
                !pipeline.FrameBroker.TryLeaseLatest(generation, out GpuCaptureFrameLease? lease)) return;

            GpuCaptureFrameLease current = lease!;
            using (current)
            {
                long timestamp = overlays.TimestampFor(current.Timestamp);
                if (timestamp <= token.LastConvertedTicks) return;
                if (pipeline.Encoder is { } saturatedCheck && saturatedCheck.ShouldDeferConversion)
                {
                    saturatedCheck.NoteSaturatedInput(current.Timestamp);
                    return;
                }

                // Слот сетки уже занят прошлым кадром: см. VideoEncoder.SameSlotAsLastFrame
                if (pipeline.Encoder is { } slotCheck && slotCheck.SameSlotAsLastFrame(timestamp))
                {
                    Interlocked.Increment(ref slotCheck.FramesSkippedSameSlot);
                    return;
                }

                // Метки видеокарты ставятся вокруг тех же двух стадий, что и
                // секундомер потока. Сравнение этих двух цифр и есть весь смысл:
                // процессор здесь только ставит команды в очередь.
                var context = pipeline.Capture!.D3DContext;
                bool timed = pipeline.GpuTimer?.BeginFrame(context) == true;

                try
                {
                    long t0 = Diagnostics.PipelineProbe.Now();
                    var input = pipeline.Scaler?.Scale(current.Texture) ?? current.Texture;
                    var nv12 = pipeline.Processor!.Convert(input, overlays.Layers);
                    long t1 = Diagnostics.PipelineProbe.Now();
                    if (timed) pipeline.GpuTimer!.Mark(context);

                    pipeline.Encoder!.SubmitFrame(nv12, timestamp, context, timed ? pipeline.GpuTimer : null);
                    token.LastConvertedTicks = timestamp;
                    Interlocked.Increment(ref pipeline.FramesProcessed);

                    Diagnostics.PipelineProbe.Convert.Add(t0, t1);
                    Diagnostics.PipelineProbe.Submit.Add(t1, Diagnostics.PipelineProbe.Now());
                }
                finally
                {
                    if (timed) pipeline.GpuTimer!.EndFrame(context);
                }
            }
        }
        catch (Exception ex)
        {
            if (DeviceLoss.IsDeviceLost(ex))
            {
                OnCaptureFailed(new CaptureFailure(
                    CaptureFailureKind.DeviceLost, ex, $"ошибка кадра: {ex.Message}",
                    generation, ActiveCaptureTarget()?.Revision ?? 0), generation);
            }
            else
            {
                Log.Error("Engine", $"Кадр пропущен: {ex.Message}\n{ex}");
            }
        }
        finally
        {
            _frameGate.ExitReadLock();
        }
    }

    /// <summary>Остановить обработчик кадров. false — он не вышел и может ещё работать.</summary>
    private bool StopFrameWorker()
    {
        FrameWorkerToken? token = _frameWorkerToken;
        _frameWorkerToken = null;
        if (token is not null) token.Running = false;
        if (_pipeline.Encoder is { } encoder) encoder.PreparePullFrame = null;
        _frameReady?.Set();

        Thread? worker = _frameWorker;
        _frameWorker = null;
        bool stopped = worker is null || worker.Join(5000);
        if (!stopped)
        {
            Log.Warn("Engine", "Обработчик кадра не завершился за 5 секунд");
            return false;
        }

        _frameReady?.Dispose();
        _frameReady = null;
        return true;
    }

    /// <summary>Источник остановился или подтверждённо голодает.</summary>
    private void OnCaptureFailed(CaptureFailure failure, long observedGeneration)
    {
        if (failure.Generation != observedGeneration ||
            observedGeneration != Interlocked.Read(ref _captureGeneration) ||
            _stopRequested) return;
        // Терминальная блокировка: восстановление уже остановлено, новые
        // пересборки не начинаем. Запоздавшие колбэки старой сессии игнорируем.
        if (_state == EngineState.CaptureBlocked || Volatile.Read(ref _captureBlockRequested) != 0) return;
        if (failure.TargetRevision != 0)
        {
            GameCaptureTarget? active = ActiveCaptureTarget();
            if (active is not GameCaptureTarget target ||
                target.Revision != failure.TargetRevision)
                return;
        }
        // Источник, probe и watchdog могут одновременно увидеть один и тот же
        // обрыв. Забираем право на восстановление ДО изменения health-policy,
        // иначе дубль зря карантинил backend и съедал второй switch-slot.
        if (!TryBeginCaptureRecovery(failure)) return;
        if (failure.Kind == CaptureFailureKind.BackendTransitionStorm)
            Interlocked.Increment(ref _ddaStormCount);

        try
        {
            // Между первой проверкой и CompareExchange человек мог успеть
            // выключить replay. В таком случае ничего не перезапускаем.
            if (observedGeneration != Interlocked.Read(ref _captureGeneration) || _stopRequested)
            {
                FinishCaptureRecovery();
                return;
            }

            RefreshCaptureTarget();
            if (!_gameCaptureRecovery.TryDecide(
                    _captureBackend,
                    failure.Kind,
                    out CaptureRecoveryDecision decision))
            {
                FinishCaptureRecovery();
                return;
            }

            RequestCaptureRestart(
                decision,
                $"{failure.Reason}: {failure.Error.Message}",
                failure.Kind,
                observedGeneration);
        }
        catch
        {
            FinishCaptureRecovery();
            throw;
        }
    }

    /// <summary>
    /// Выключить повтор по кнопке человека. Если при этом идёт запись в файл, она
    /// продолжается: конвейер остаётся жить ради неё, как у записи, начатой без
    /// повтора, и гаснет вместе с её остановкой. Раньше переключатель повтора
    /// обрывал и запись, хотя человек выключал только повтор.
    /// </summary>
    /// <summary>Проверка в --dev: снять второй проход и AQ у NVENC посреди работы.</summary>
    internal void ReconfigureNvencForTest(int multipass, bool aq) => _pipeline.Encoder?.RequestReconfigureForTest(multipass, aq);

    /// <summary>Push-to-talk зажата или отпущена в момент <paramref name="ticks"/> (QPC, 100 нс).</summary>
    public void SetPushToTalk(bool held, long ticks)
    {
        if (held && _settings.Current.InvalidPushToTalk) return;
        _audio.PushToTalk.Set(held, ticks);
    }

    public void StopReplay()
    {
        lock (_lifecycle)
        {
            if (!_recordingOnly && _state != EngineState.Stopped &&
                (_recorder is not null || _continuousRecordingRequested))
            {
                DisableReplayDuringRecording();
                Log.Info("Engine", "Повтор выключен, запись в файл продолжается");
                ReportState(_state);
                return;
            }
        }
        Stop();
    }

    public void Stop()
    {
        _stopRequested = true;
        Volatile.Read(ref _recorder)?.LimitVideoThrough(_pipeline.Encoder?.LastQueuedPts ?? long.MinValue, NowTicks());
        CancelCaptureRecovery();
        Task[] pending;
        lock (_lifecycle)
        {
            _requiresRestart = false;
            _continuousRecordingRequested = false;
            _recordingOnly = false;
            // Выключил человек — системной паузе тут больше нечего держать.
            ForgetSystemSuspend();
            StopLocked();
            ExpireRescued(force: true);
            pending = PendingWritesLocked();
        }
        WaitForPendingWrites(pending);
    }

    /// <summary>
    /// Повторить попытку паузы, когда сохранение закончится.
    ///
    /// Повторов не накопится: причина попадает в множество один раз, а попытка
    /// выходит сразу, если причину уже сняли.
    /// </summary>
    private void ScheduleSuspendRetry(string reason)
    {
        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
        {
            if (_stopRequested) return;
            // Проверка и пауза под одним замком: иначе между ними возвращение
            // человека снимало причину, а повтор создавал её заново уже после
            // закончившегося события, и повтор вставал на паузу без причины
            lock (_lifecycle)
            {
                if (!_systemSuspendReasons.Contains(reason)) return;   // причину уже сняли
                SuspendForSystem(reason);
            }
        }, TaskScheduler.Default);
    }

    /// <summary>Забыть, что конвейер стоит по системной причине.</summary>
    private void ForgetSystemSuspend()
    {
        _systemSuspendReasons.Clear();
        _hasSystemSuspendReasons = false;
        _suspendedBySystem = false;
        _resumeNeedsDesktopSettle = false;
        CancelDesktopWaitLocked();
    }

    /// <summary>
    /// Контейнер MP4 не принял десятибитный поток — переводим настройку на восемь
    /// бит навсегда.
    ///
    /// ЗАЧЕМ. Готовность энкодера принять P010 мы проверяем при запуске, а вот
    /// согласие MP4-мультиплексора Windows собрать из этого файл выясняется только
    /// на финализации, то есть уже после того, как клип записан. Проверить это
    /// заранее можно было бы только пробной записью на каждом запуске, и цена такой
    /// проверки выше выигрыша.
    ///
    /// Поэтому ловим отказ один раз и запоминаем его. Пользователь теряет один клип
    /// вместо каждого следующего, и делать ему ничего не нужно.
    /// </summary>
    private void FallBackToEightBitIfContainerRefused(Exception error)
    {
        if (error is not NotSupportedException) return;
        if (_pipeline.Encoder is not { TenBit: true }) return;
        if (_settings.Current.BitDepth == VideoBitDepth.Eight) return;

        // ГРУППА ОБЯЗАНА БЫТЬ "stats". Обработчик Changed на группу video берёт
        // _lifecycle и перезапускает конвейер, а мы находимся в потоке сохранения,
        // завершения которого этот же перезапуск дожидается под тем же замком.
        // Получился бы дедлок. Новая глубина цвета применится при следующем старте
        // конвейера, и этого достаточно.
        _settings.Update(x => x.BitDepth = VideoBitDepth.Eight, "stats");
        Log.Warn("Engine", "MP4 не принял десятибитный поток — запись переведена на восемь бит");
        ReportWarning(Loc.Text("Windows не собрала MP4 из десятибитной записи. " +
                        "Глубина цвета переключена на восемь бит, следующие клипы сохранятся.", "Windows could not create an MP4 from the 10-bit recording. Aura switched to 8-bit for future clips."));
    }

    /// <summary>
    /// Набор дисплеев изменился — пересобрать захват, не дожидаясь сторожа тишины.
    ///
    /// ЗАЧЕМ. Монитор, выключенный собственной кнопкой, исчезает с шины, и события
    /// питания при этом нет. Захват просто перестаёт отдавать кадры. Сторож тишины
    /// это заметит, но только по истечении своего порога, и всё это время буфер
    /// копит пустоту. Здесь мы знаем причину сразу и пересобираем конвейер по тому
    /// же пути, что и при зависании источника.
    ///
    /// Ничего не делаем, если конвейер и так стоит: событие приходит и при обычной
    /// смене разрешения, когда повтор выключен.
    /// </summary>
    public void RebuildAfterDisplayChange(string reason)
    {
        if (!_pipelineOpen || _stopRequested || _state != EngineState.Running) return;

        // Desktop Duplication чинит себя сам: смена режима экрана приходит к нему
        // как ACCESS_LOST, и дупликация пересоздаётся на лету без остановки записи.
        // Пересобирать поверх этого весь конвейер значило чистить буфер повтора на
        // каждой смене режима. В логе у пользователя с игрой в растянутом 4:3 это
        // выглядело как generation 43: игра переключала рабочий стол между 1280x1024
        // и 1920x1080, каждое переключение давало событие, каждое событие — пересборку
        // и сброс буфера, и сама пересборка успевала попасть под следующее событие.
        if (_captureBackend == CaptureBackend.DesktopDuplication) return;

        // WGC ломается, только если монитор, который мы снимаем, пропал или сменил
        // размер. Любая другая перестройка дисплеев — второй монитор, масштаб на
        // соседнем экране — захвату не мешает, и трогать работающий конвейер незачем.
        (int X, int Y, int Width, int Height, double Scale)? now = null;
        try
        {
            _pipelineMonitorIndex = MonitorLayout.Resolve(_pipelineMonitorIndex, _pipelineMonitorIdentity);
            now = MonitorLayout.For(_pipelineMonitorIndex);
        }
        catch (InvalidOperationException) { }
        if (now is { } m && _pipelineCanvas is { } was && m.Width == was.Width && m.Height == was.Height)
            return;

        long generation = Interlocked.Read(ref _captureGeneration);
        Log.Info("Engine", $"{reason} — пересобираю захват");
        OnCaptureFailed(new CaptureFailure(
            CaptureFailureKind.CaptureFormatChanged,
            new InvalidOperationException(reason),
            "пересборка захвата",
            generation,
            ActiveCaptureTarget()?.Revision ?? 0), generation);
    }

    // ---------------- Пауза на время, когда экран смотреть некому ----------------

    /// <summary>
    /// Причины, по которым конвейер сейчас на паузе. Их может быть несколько сразу:
    /// система гасит экран и запирает сеанс почти одновременно, а событий прихода и
    /// ухода одинаковое число не гарантирует никто. Поэтому держим множество, а не
    /// счётчик: повторное «экран погас» не удвоит вес причины, а лишнее «экран
    /// включился» не снимет паузу, которую держит блокировка.
    /// </summary>
    private readonly HashSet<string> _systemSuspendReasons = new(StringComparer.Ordinal);
    private volatile bool _hasSystemSuspendReasons;

    /// <summary>Мы ли остановили конвейер. Чужую остановку возобновлять не наше дело.</summary>
    private volatile bool _suspendedBySystem;

    internal Func<DesktopSessionSnapshot>? DesktopProbeOverride { get; set; }
    internal TimeSpan? DesktopSettleOverride { get; set; }
    internal TimeSpan? DesktopPollOverride { get; set; }
    private readonly DesktopWakeSignal _desktopWake = new();
    private CancellationTokenSource? _desktopWaitCts;
    private bool _resumeNeedsDesktopSettle;

    private DesktopSessionSnapshot ProbeDesktop() =>
        (DesktopProbeOverride ?? DesktopSession.Probe)();

    private TimeSpan DesktopSettleDelay => DesktopSettleOverride ?? TimeSpan.FromMilliseconds(500);
    private TimeSpan DesktopPollInterval => DesktopPollOverride ?? TimeSpan.FromMilliseconds(500);

    public void NotifySessionUnlocked() => _desktopWake?.Pulse();

    private void CancelDesktopWaitLocked()
    {
        // Только отменяем: освобождает сам ожидающий поток в finally, чтобы не
        // получить гонку Cancel() и Dispose() между потоками.
        _desktopWaitCts?.Cancel();
    }

    /// <summary>Идёт ли сейчас системная пауза — для интерфейса и диагностики.</summary>
    public bool SuspendedBySystem { get { lock (_lifecycle) return _suspendedBySystem; } }

    /// <summary>
    /// Остановить конвейер, пока длится системное событие.
    ///
    /// ЗАЧЕМ. Пока экран погашен или сеанс заперт, записывать нечего: содержимое
    /// буфера всё равно никому не пригодится, а конвейер продолжает занимать
    /// видеопамять, кодировать кадры и держать около гигабайта оперативной памяти.
    /// На ноутбуке это ещё и разряд батареи в закрытой крышке.
    ///
    /// Останавливаем с намерением UserStop: оно освобождает буферы и запускает
    /// сжатие кучи. Возобновление всё равно начинает буфер заново, поэтому держать
    /// арену на время паузы незачем.
    ///
    /// Ручную запись в файл пауза НЕ трогает. Пользователь мог запустить запись
    /// намеренно перед тем, как отойти, и оборвать её тише было бы хуже всего.
    /// </summary>
    public void SuspendForSystem(string reason)
    {
        lock (_lifecycle)
        {
            // В терминальной блокировке останавливать нечего, а UserStop-путь
            // освободил бы накопленный RAM-повтор. Причина паузы не записывается:
            // возобновлять тоже нечего, конвейер сам не поднимется.
            if (_state == EngineState.CaptureBlocked) return;
            bool added = _systemSuspendReasons.Add(reason);
            _hasSystemSuspendReasons = _systemSuspendReasons.Count > 0;
            if (string.Equals(reason, SystemActivityWatcher.ReasonLocked, StringComparison.Ordinal))
                _resumeNeedsDesktopSettle = true;
            if (added) CancelDesktopWaitLocked();

            if (_continuousRecordingRequested || _recorder is not null)
            {
                if (added) Log.Info("Engine", $"{reason}: идёт запись в файл, пауза отложена");
                // Повтор обязателен. Причина уже в множестве, поэтому наблюдатель
                // больше ничего не пришлёт: он сообщает о СМЕНЕ состояния, а оно не
                // изменится, пока человек не вернётся. Без повтора пауза после
                // окончания записи не наступила бы вовсе.
                ScheduleSuspendRetry(reason);
                return;
            }
            if (_suspendedBySystem || _state == EngineState.Stopped) return;

            // Идёт сохранение — останов ждал бы его завершения, держа замок
            // жизненного цикла. Всё это время хоткей сохранения и любая правка
            // настроек стояли бы в очереди за нами. Клип важнее паузы: отпускаем
            // замок и пробуем снова через несколько секунд. Причина уже записана,
            // поэтому повтор ничего не удвоит.
            if (_state == EngineState.Saving || _saveTask is { IsCompleted: false })
            {
                if (added) Log.Info("Engine", $"{reason}: идёт сохранение, пауза отложена");
                ScheduleSuspendRetry(reason);
                return;
            }

            _suspendedBySystem = true;
            Log.Info("Engine", $"{reason}: конвейер приостановлен");
            StopLocked();
        }
    }

    /// <summary>
    /// Снять одну причину паузы и, если других не осталось, поднять конвейер.
    ///
    /// Поднимаем только то, что сами и остановили: если пользователь выключил повтор
    /// до блокировки экрана, разблокировка не должна включать его обратно.
    /// Если сеанс ещё заперт или рабочий стол только переключается после Winlogon,
    /// запуск откладывается до стабилизации интерактивного рабочего стола.
    /// </summary>
    public void ResumeAfterSystem(string reason)
    {
        bool isUnlock = string.Equals(reason, SystemActivityWatcher.ReasonLocked, StringComparison.Ordinal);
        lock (_lifecycle)
        {
            _systemSuspendReasons.Remove(reason);
            _hasSystemSuspendReasons = _systemSuspendReasons.Count > 0;
            if (isUnlock) _resumeNeedsDesktopSettle = true;

            if (!_suspendedBySystem)
            {
                if (isUnlock && !_stopRequested && _pipelineOpen &&
                    _state == EngineState.Running && _captureBackend == CaptureBackend.Wgc &&
                    _systemSuspendReasons.Count == 0)
                {
                    StartUnlockWgcRebuildLocked(Interlocked.Read(ref _captureGeneration));
                }
                return;
            }

            if (_systemSuspendReasons.Count > 0) return;

            if (_stopRequested)
            {
                _suspendedBySystem = false;
                _resumeNeedsDesktopSettle = false;
                CancelDesktopWaitLocked();
                return;   // приложение закрывается — поднимать нечего
            }

            DesktopSessionSnapshot snapshot = ProbeDesktop();
            if (_resumeNeedsDesktopSettle || !snapshot.InteractiveDesktopActive)
            {
                StartDeferredResumeLocked(reason, requireSettle: true);
                return;
            }

            CancelDesktopWaitLocked();
            _suspendedBySystem = false;
            _resumeNeedsDesktopSettle = false;
            Log.Info("Engine", $"{reason}: конвейер возобновлён");
            try { StartWithFallbackLocked(preserveBuffers: false); }
            catch (Exception ex)
            {
                Log.Error("Engine", ex);
                ReportWarning((Loc.English ? $"Could not resume recording: {ex.Message}" : $"Не удалось возобновить запись после события «{reason}»: {ex.Message}"));
            }
        }
    }

    private void StartDeferredResumeLocked(string reason, bool requireSettle)
    {
        if (_desktopWaitCts is { IsCancellationRequested: false })
        {
            _desktopWake?.Pulse();
            return;
        }

        var cts = new CancellationTokenSource();
        _desktopWaitCts = cts;
        bool loggedWait = false;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    DesktopWaitResult wait = await DesktopReadinessWaiter.WaitAsync(
                        ProbeDesktop,
                        requireShell: false,
                        shellTimeout: TimeSpan.Zero,
                        settleDuration: DesktopSettleDelay,
                        pollInterval: DesktopPollInterval,
                        settleIfInitiallyReady: requireSettle,
                        onFirstWait: outcome =>
                        {
                            if (loggedWait) return;
                            loggedWait = true;
                            Log.Info("Engine", outcome == DesktopReadinessOutcome.Settling
                                ? $"{reason}: рабочий стол возвращается — жду стабилизации перед запуском захвата"
                                : $"{reason}: жду активный рабочий стол перед возобновлением повтора");
                        },
                        shouldAbort: () => cts.IsCancellationRequested || _stopRequested ||
                                           !_suspendedBySystem || _hasSystemSuspendReasons ||
                                           _state != EngineState.Stopped,
                        wake: _desktopWake,
                        ct: cts.Token).ConfigureAwait(false);

                    if (wait.Aborted) return;

                    lock (_lifecycle)
                    {
                        if (cts.IsCancellationRequested || _stopRequested ||
                            !_suspendedBySystem || _hasSystemSuspendReasons ||
                            _state != EngineState.Stopped)
                            return;

                        if (!ProbeDesktop().InteractiveDesktopActive)
                        {
                            requireSettle = true;
                            continue;
                        }

                        _suspendedBySystem = false;
                        _resumeNeedsDesktopSettle = false;
                        if (ReferenceEquals(_desktopWaitCts, cts))
                            _desktopWaitCts = null;

                        Log.Info("Engine", $"{reason}: конвейер возобновлён");
                        try { StartWithFallbackLocked(preserveBuffers: false); }
                        catch (Exception ex)
                        {
                            Log.Error("Engine", ex);
                            ReportWarning((Loc.English ? $"Could not resume recording: {ex.Message}" : $"Не удалось возобновить запись после события «{reason}»: {ex.Message}"));
                        }
                        return;
                    }
                }
            }
            finally
            {
                lock (_lifecycle)
                {
                    if (ReferenceEquals(_desktopWaitCts, cts))
                        _desktopWaitCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void StartUnlockWgcRebuildLocked(long observedGeneration)
    {
        CancelDesktopWaitLocked();
        var cts = new CancellationTokenSource();
        _desktopWaitCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    DesktopWaitResult wait = await DesktopReadinessWaiter.WaitAsync(
                        ProbeDesktop,
                        requireShell: false,
                        shellTimeout: TimeSpan.Zero,
                        settleDuration: DesktopSettleDelay,
                        pollInterval: DesktopPollInterval,
                        settleIfInitiallyReady: true,
                        shouldAbort: () => cts.IsCancellationRequested || _stopRequested ||
                                           _hasSystemSuspendReasons || !_pipelineOpen ||
                                           _state != EngineState.Running ||
                                           _captureBackend != CaptureBackend.Wgc ||
                                           observedGeneration != Interlocked.Read(ref _captureGeneration),
                        wake: _desktopWake,
                        ct: cts.Token).ConfigureAwait(false);

                    if (wait.Aborted) return;

                    lock (_lifecycle)
                    {
                        if (cts.IsCancellationRequested || _stopRequested ||
                            _hasSystemSuspendReasons || !_pipelineOpen ||
                            _state != EngineState.Running ||
                            _captureBackend != CaptureBackend.Wgc ||
                            observedGeneration != Interlocked.Read(ref _captureGeneration))
                            return;

                        if (!ProbeDesktop().InteractiveDesktopActive)
                            continue;

                        _resumeNeedsDesktopSettle = false;
                        if (ReferenceEquals(_desktopWaitCts, cts))
                            _desktopWaitCts = null;
                    }

                    Log.Info("Engine", "Сеанс разблокирован при работающем WGC — пересобираю захват на активном рабочем столе");
                    OnCaptureFailed(new CaptureFailure(
                        CaptureFailureKind.CaptureFormatChanged,
                        new InvalidOperationException("Сеанс разблокирован"),
                        "разблокировка сеанса",
                        observedGeneration,
                        ActiveCaptureTarget()?.Revision ?? 0), observedGeneration);
                    return;
                }
            }
            finally
            {
                lock (_lifecycle)
                {
                    if (ReferenceEquals(_desktopWaitCts, cts))
                        _desktopWaitCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void StopLocked(PipelineStopIntent intent = PipelineStopIntent.UserStop)
    {
        ApplyStopIntent(intent);
        if (intent == PipelineStopIntent.UserStop && _recorder is { } recording) DrainRecording(recording);
        var actions = PipelineRestartPolicy.For(intent, continuousRecordingActive: _recorder is not null,
            formatCompatible: true);
        long generation = Interlocked.Increment(ref _captureGeneration);
        StopPipelineTimers();
        PipelineDrain drain = StopCaptureAndEncoder();
        try
        {
            StopRecordingAndAudio(intent, drain);
        }
        finally
        {
            ReleaseStoppedPipeline(intent, drain);
            CompletePipelineStop(intent, actions, generation);
        }
    }

    private void ApplyStopIntent(PipelineStopIntent intent)
    {
        if (intent is PipelineStopIntent.UserStop or PipelineStopIntent.CaptureBlocked)
        {
            _continuousRecordingRequested = false;
            RecordingStartedUtc = null;
            CancelDesktopWaitLocked();
            CancelCaptureRecovery();
            _gameCaptureRecovery.Stop();
        }
        if (intent == PipelineStopIntent.UserStop)
        {
            // Сюда входят также Toggle и завершение записи без повтора.
            // При смене источника внутри одной записи сохраняем прежний холст.
            _outputLock.Reset();
            Interlocked.Exchange(ref _captureBlockRequested, 0);
            Interlocked.Exchange(ref _captureBlockedNotified, 0);
            _captureBlockedReason = null;
        }
    }

    private void StopPipelineTimers()
    {
        StopTimer(ref _gameTimer);
        StopTimer(ref _watchdog);
        StopTimer(ref _probeTimer);
        StopTimer(ref _statsTimer);
        try { FinishPerformanceProbe(); }
        catch (Exception ex) { Log.Warn("Performance", $"Завершение замеров: {ex.Message}"); }
        DumpStats("на выключении");
        if (_pipeline.Encoder is { } finishing)
        {
            try { Log.Info("Engine", finishing.HealthReport()); }
            catch (Exception ex) { Log.Warn("Engine", $"Последнее состояние энкодера недоступно: {ex.Message}"); }
        }
    }

    private readonly record struct PipelineDrain(bool SafeToRelease, Task? PendingCaptureStop = null);

    // Контекст захвата нужен пейсеру, а видеопроцессор нужен обработчику кадра.
    // Сначала запрещаем новые кадры, затем ждём все три потока, только затем уничтожаем устройство.
    private PipelineDrain StopCaptureAndEncoder()
    {
        _pipelineOpen = false;
        _encodedStreamReady = false;
        Task? pending = null;
        bool captureStopped = true;
        if (_pipeline.Capture is { } capture)
        {
            if (_captureFrameHandler is not null) capture.FrameArrived -= _captureFrameHandler;
            if (_captureFailureHandler is not null) capture.Failed -= _captureFailureHandler;
            captureStopped = StopCaptureBounded(capture, CaptureDiagnosticContext(), out pending);
        }
        _captureFrameHandler = null;
        _captureFailureHandler = null;
        bool workerStopped = StopFrameWorker();
        bool framesDrained = DrainFramesInFlight();
        if (!captureStopped || !workerStopped || !framesDrained)
        {
            _pipeline.Encoder?.StopAbandonedWork();
            return new(false, workerStopped && framesDrained ? pending : null);
        }

        // Подписка рекордера живёт до последнего отложенного пакета кодировщика.
        if (_pipeline.Encoder is { } encoder)
        {
            try { encoder.Dispose(); }
            catch (Exception ex)
            {
                Log.Error("Engine", $"Остановка энкодера не подтверждена: {ex}");
                encoder.StopAbandonedWork();
                return new(false);
            }
            if (encoder.ResourcesAbandoned) return new(false);
            _pipeline.Encoder = null;
        }
        return new(true);
    }

    private void StopRecordingAndAudio(PipelineStopIntent intent, PipelineDrain drain)
    {
        // При зависшем энкодере ни ждать его выход, ни принимать поздние пакеты уже нельзя.
        bool continuing = intent == PipelineStopIntent.CaptureRestart && _continuousRecordingRequested;
        if (intent != PipelineStopIntent.UserStop && !_recordingOnly && _videoBuffer.TotalBytes > 0)
        {
            lock (_rescueSync) _trackModeAtRestart ??= _appliedConfig?.TrackMode ?? _settings.Current.TrackMode;
        }
        if (_recorder is not null && (continuing || !drain.SafeToRelease)) DetachRecorderLocked();
        if (_recorder is not null && !continuing) StopRecordingLocked(wait: false);
        if (_savePreviousFormatOnStop) RescuePreviousFormat();
        if (intent == PipelineStopIntent.CaptureBlocked) SnapshotAudioFormatsBeforeStop();
        else if (intent == PipelineStopIntent.UserStop) _audioFormatsAfterStop = null;
        // The writer owns its packets. Flush delayed AAC before detaching the mixer,
        // but never make a new video format wait for the previous file's disk I/O.
        if (intent is PipelineStopIntent.UserStop or PipelineStopIntent.CaptureBlocked) _audio.FinishInput();
    }

    private void ReleaseStoppedPipeline(PipelineStopIntent intent, PipelineDrain drain)
    {
        lock (_captureTargetSync) _activeCaptureTarget = null;
        if (!drain.SafeToRelease)
        {
            // Отложенное освобождение разрешено лишь после подтверждённой остановки всех клиентов устройства.
            var old = _pipeline;
            AbandonWedgedPipeline(stopWhenLimitReached: intent != PipelineStopIntent.CaptureBlocked);
            if (drain.PendingCaptureStop is { } stop) _ = AbandonedPipelines.RetireAfterCaptureStop(old, stop);
            return;
        }

        _pipeline.DisposeOrdered();
        // Обе staging-текстуры отдельно держат устройство. Их замки исключают одновременный Map.
        Capture.ScreenshotService.ReleaseStaging();
        Capture.PreviewReadback.Release();
    }

    private void CompletePipelineStop(PipelineStopIntent intent, PipelineRestartActions actions, long generation)
    {
        // Выключили совсем — арену отдаём системе целиком. Пересборка захвата с
        // несовместимым форматом — чистим, сохраняя ёмкость: следующий старт
        // конвейера продолжит писать в неё без нового выделения.
        if (intent == PipelineStopIntent.UserStop) _videoBuffer.Release();
        else if (!actions.KeepReplayBuffer) _videoBuffer.Clear();
        if (!actions.KeepAudioBuffer) ReleaseReplayAudioOnStop();
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
        SetState(intent switch
        {
            PipelineStopIntent.UserStop => EngineState.Stopped,
            PipelineStopIntent.CaptureBlocked => EngineState.CaptureBlocked,
            _ => EngineState.Recovering
        });
        if (intent != PipelineStopIntent.UserStop) ScheduleHistoryExpiry();
        Log.Info("Engine", intent switch
        {
            PipelineStopIntent.UserStop => "Instant Replay выключен",
            PipelineStopIntent.CaptureBlocked =>
                $"Захват переведён в терминальную блокировку ({(string.IsNullOrEmpty(_captureBlockedReason) ? "причина не указана" : _captureBlockedReason)}); " +
                "накопленный повтор оставлен в RAM для сохранения",
            _ => "Видеоконвейер остановлен для автовосстановления; replay остался в RAM"
        });
        // Stop и Dispose оба доходят сюда: итог печатаем один раз
        if (intent == PipelineStopIntent.UserStop && _replayNvencStats is { } replayStart)
        {
            Log.Info("Encoder", $"NVENC за сеанс повтора: {NvencStats.Take().Since(replayStart)}");
            _replayNvencStats = null;
        }
        if (intent == PipelineStopIntent.UserStop) ReleaseMemoryAfterStop(generation);
    }

    /// <summary>
    /// Остановить захват с ограниченным сроком ожидания. false — остановка
    /// повисла: поток захвата стоит внутри видеокарты (так бывает, когда драйвер
    /// заблокировал очередь устройства), и WGC ждёт его при отписке без
    /// ограничения. Раньше в этот момент вставал весь снос конвейера под замком
    /// жизненного цикла, а с ним и приложение.
    /// </summary>
    private static bool StopCaptureBounded(IScreenCapture capture, string? extraContext, out Task? pending)
    {
        pending = null;
        var stop = Task.Run(async () =>
        {
            capture.Stop();
            // Источник мог раньше общего срока вернуть управление по своему
            // внутреннему тайм-ауту. За пределами срока это же подтверждение
            // позволит безопасно разобрать старый конвейер в фоне.
            if (capture.PendingStop is { } remaining)
            {
                await remaining.ConfigureAwait(false);
                // После истечения собственного срока DDA/WGC сохраняют
                // дупликацию или пул. Их закрытие тоже ограничено общим сроком.
                capture.Stop();
            }
        });
        try
        {
            if (stop.Wait(CaptureHostPolicy.StopTimeoutMs))
            {
                if (capture.StopCompleted) return true;
                LogCaptureStopFailure(capture, "поток не завершился, но Stop вернулся", extraContext);
                return false;
            }
        }
        catch (AggregateException ex)
        {
            Log.Error("Engine", $"Ошибка остановки захвата: {ex.GetBaseException().Message}");
            return false;
        }
        pending = stop;
        LogCaptureStopFailure(capture, $"остановка не уложилась в {CaptureHostPolicy.StopTimeoutMs} мс", extraContext);
        return false;
    }

    /// <summary>
    /// Остановка захвата провалилась: пишем согласованный снимок фазы, помечаем
    /// выход занятым и просим дамп ДО того, как конвейер будет брошен. Всё это
    /// делается по снимку, без замков и вызовов D3D со стороны сторожа.
    /// </summary>
    private static void LogCaptureStopFailure(
        IScreenCapture capture,
        string reason,
        string? extraContext)
    {
        string diagnostics = "снимок состояния недоступен";
        if (capture is ICaptureDiagnostics provider && provider.TryGetDiagnostics(out CaptureDiagnosticsSnapshot snapshot))
        {
            diagnostics = snapshot.Describe(System.Diagnostics.Stopwatch.GetTimestamp(),
                                            System.Diagnostics.Stopwatch.Frequency);
            HeldCaptureOutputs.TryHold(snapshot.MonitorDeviceId, snapshot.Generation, reason, diagnostics);
        }

        string context = string.IsNullOrEmpty(extraContext)
            ? diagnostics
            : diagnostics + "\n" + extraContext;
        Log.Error("Engine", $"Захват не остановился ({reason}) — видеокарта не отвечает на этом " +
                            $"устройстве, конвейер будет брошен; {diagnostics}");
        Aura.Core.Diagnostics.StallDump.Request($"остановка захвата: {reason}", context);
    }

    /// <summary>
    /// Что ещё нужно записать рядом с дампом зависшего захвата: ОС, сборка Aura,
    /// backend, активный путь кодирования, монитор, размер кадра и генерация.
    /// Ничего из этого не требует живого D3D, поэтому вызов безопасен на границе
    /// зависания.
    /// </summary>
    private string CaptureDiagnosticContext()
    {
        try
        {
            string os = $"{Environment.OSVersion.VersionString} (build {Environment.OSVersion.Version.Build})";
            string build = typeof(ReplayEngine).Assembly.GetName().Version?.ToString() ?? "неизвестна";
            string encoder = _pipeline.Encoder?.EncoderLabel ?? "нет";
            string canvas = _pipelineCanvas is { } c ? $"{c.Width}x{c.Height}" : "неизвестен";
            return $"ОС: {os}; сборка Aura: {build}; backend: {_captureBackend}; " +
                   $"энкодер: {encoder}; монитор: {_pipelineMonitorIdentity ?? "неизвестен"}; " +
                   $"кадр конвейера: {canvas}; генерация: {Interlocked.Read(ref _captureGeneration)}";
        }
        catch (Exception ex)
        {
            return $"контекст диагностики недоступен: {ex.Message}";
        }
    }

    /// <summary>
    /// Бросить текущий конвейер целиком (см. <see cref="AbandonedPipelines"/>). Энкодер
    /// в хосте NVENC при этом не бросается, а убивается: Windows освободит его память.
    /// Брошенных стало слишком много — повтор останавливается: каждый держит
    /// видеопамять, и новая пересборка на той же видеокарте, скорее всего, повиснет так же.
    /// В терминальной блокировке (stopWhenLimitReached: false) конвейер не
    /// останавливаем: накопленный RAM-повтор нельзя терять из-за счётчика.
    /// </summary>
    private void AbandonWedgedPipeline(bool stopWhenLimitReached = true)
    {
        var session = _pipeline;
        session.Encoder?.StopAbandonedWork();
        _pipeline = new PipelineSession(0);
        if (session.IsEmpty) return;
        if (AbandonedPipelines.Add(session) >= AbandonedPipelines.Limit)
        {
            if (!stopWhenLimitReached)
            {
                Log.Error("Engine", "Брошенных конвейеров уже предел, но захват в терминальной блокировке — " +
                                    "повтор оставляю в памяти, новых пересборок не будет");
                return;
            }
            Log.Error("Engine", "Слишком много брошенных конвейеров — повтор останавливаю, чтобы не копить видеопамять");
            _ = Task.Run(() =>
            {
                try { Stop(); } catch (Exception ex) { Log.Error("Engine", ex); }
                ReportWarning(Loc.Text("Запись остановлена: видеокарта несколько раз не отпустила захват. Перезапустите Aura.", "Recording stopped because the GPU repeatedly failed to release capture. Restart Aura."));
            });
        }
    }

    /// <summary>
    /// Погасить таймер и дождаться, пока завершится уже начатый колбэк.
    /// Перегрузка Dispose(WaitHandle) для того и существует: без неё колбэк
    /// продолжает работать параллельно разрушению того, чем он пользуется.
    /// </summary>
    private static void StopTimer(ref System.Threading.Timer? timer)
    {
        var t = timer;
        if (t is null) return;
        timer = null;

        if (!t.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)))
            Log.Warn("Engine", "Таймер не завершил обратный вызов за 5 секунд");
    }

    /// <summary>
    /// Дождаться, пока поток захвата выйдет из <see cref="OnFrame"/>.
    ///
    /// Таймаут нужен на случай, когда SubmitFrame завис на переполненной очереди
    /// энкодера: сносить конвейер силой рискованно, но зависнуть навсегда хуже.
    /// Раньше ожидания не было вовсе, так что даже с таймаутом это строго лучше.
    /// </summary>
    private bool DrainFramesInFlight()
    {
        if (_frameGate.TryEnterWriteLock(TimeSpan.FromSeconds(5)))
        {
            _frameGate.ExitWriteLock();
            return true;
        }
        Log.Warn("Engine", "Кадр не досчитался за 5 секунд — конвейер бросаю, не освобождая его объекты");
        return false;
    }

    // Take a snapshot before releasing _lifecycle. A new session's writes are
    // independent. A publication callback must never wait for its own queue.
    private Task[] PendingWritesLocked()
    {
        if (ReferenceEquals(_saveWorker, this)) return [];
        var pending = new List<Task>();
        if (_saveTask is { IsCompleted: false } replay) pending.Add(replay);
        lock (_writerTasksSync)
            pending.AddRange(_writerTasks.Where(t => !t.IsCompleted && t.Id != Task.CurrentId));
        return [.. pending];
    }

    private static void WaitForPendingWrites(Task[] pending)
    {
        if (pending.Length == 0) return;
        Log.Info("Engine", $"Останов ждёт фоновые записи: {pending.Length}");
        try
        {
            if (!Task.WaitAll(pending, TimeSpan.FromMinutes(2)))
                Log.Warn("Engine", "Фоновые записи не закончились за 2 минуты — продолжаю останов");
        }
        catch (AggregateException ex)
        {
            Log.Warn("Engine", $"Фоновая запись закончилась с ошибкой: {ex.GetBaseException().Message}");
        }
    }

    public void Toggle()
    {
        lock (_lifecycle)
        {
            if (_state == EngineState.CaptureBlocked) throw CaptureBlockedStartException();
            // Через Toggle идут трей и хоткей, то есть основной путь пользователя.
            // Сброс системной паузы обязан быть здесь так же, как в Start и Stop:
            // человек решил сам, и накопленные причины больше не действуют.
            ForgetSystemSuspend();

            if (_state == EngineState.Stopped)
            {
                StartWithFallbackLocked(preserveBuffers: false);
            }
            else
            {
                _stopRequested = true;
                _continuousRecordingRequested = false;
                StopLocked();
            }
        }
    }

    // Наблюдатели UI и плагинов не участвуют в транзакции записи. Исключение одного
    // не меняет результат операции и не лишает остальных уведомления о завершении.
    private static void NotifyObservers<T>(T? observers, Action<T> invoke,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(observers))] string? name = null)
        where T : Delegate => Observers.Notify("Engine", observers, invoke, name);

    private void ReportWarning(string message) => NotifyObservers(Warning, send => send(message));
    private void ReportState(EngineState state) => NotifyObservers(StateChanged, send => send(state));

    private void SetState(EngineState st)
    {
        lock (_stateSync) _state = st;
        ReportState(st);
    }

    /// <summary>
    /// Фоновое сохранение не имеет права затереть более новое состояние recovery.
    /// Переход выполняется атомарно относительно SetState, но без lifecycle-lock:
    /// StopLocked может ждать эту задачу, уже удерживая lifecycle.
    /// </summary>
    private void CompleteSavingState()
    {
        EngineState next;
        lock (_stateSync)
        {
            if (_state != EngineState.Saving || Volatile.Read(ref _saveCount) != 0) return;
            next = _pipelineOpen ? EngineState.Running : EngineState.Stopped;
            _state = next;
        }
        ReportState(next);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _settings.Changed -= OnSettingsChanged;
        Stop();
        // PDH-запросы диагностики живут столько же, сколько движок: закрываем их
        // здесь, иначе дескрипторы объектов ядра висят до конца процесса.
        DisposeDiagnostics();
        _audio.Dispose();
        _frameGate.Dispose();
    }
}
