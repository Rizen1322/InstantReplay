using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using Aura.Core.Buffering;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Core.Encoding;

/// <summary>
/// Аппаратное кодирование через Media Foundation Transform (MFT).
/// На NVIDIA это NVENC, на AMD — AMF/VCN, на Intel — QuickSync: MFTEnumEx с флагом
/// Hardware сам находит вендорский энкодер, поэтому "запись через видеокарту фулл"
/// работает на любом GPU без отдельных SDK.
///
/// Ключевое решение: мы НЕ используем SinkWriter для кодирования в файл.
/// MFT дёргается напрямую, сжатые сэмплы (несколько сотен КБ/с вместо гигабайт
/// сырого видео) складываются в кольцевой RAM-буфер. Файл создаётся только
/// в момент сохранения повтора (см. ReplaySaver) — простой remux без перекодирования.
///
/// Вход — NV12-текстура в VRAM (см. VideoProcessorNv12): никакого hwdownload,
/// кадр до самого NVENC не покидает видеопамять.
/// </summary>
public sealed class VideoEncoder : IDisposable
{
    public event Action<EncodedFrame>? FrameEncoded;

    /// <summary>
    /// Неустранимый отказ действующего сеанса NVENC или MFT. Движок выбирает способ восстановления.

    /// </summary>
    public event Action<string>? Failed;

    public IMFMediaType? OutputMediaType { get; private set; }
    // После первого выхода исходный тип может ещё читать сохраняющий поток.
    // Держим его до общей остановки вместе с уточнённым типом.
    private IMFMediaType? _initialOutputType;

    /// <summary>
    /// Независимая копия выходного типа — её отдают тем, кто переживёт энкодер.
    ///
    /// ЗАЧЕМ. Сохранение повтора и обычная запись работают в фоне и держат тип
    /// всё время записи файла. Если в это время конвейер остановят (выход из
    /// приложения, смена настроек, восстановление после потери устройства),
    /// <see cref="Dispose"/> освободит <see cref="OutputMediaType"/> прямо под
    /// работающим SinkWriter — это падение процесса без строчки в логе.
    /// Копия принадлежит вызывающему и живёт ровно столько, сколько ему нужно.
    ///
    /// null — энкодер ещё не отдал тип (первый keyframe не прошёл).
    /// </summary>
    public IMFMediaType? CloneOutputMediaType()
    {
        var source = OutputMediaType;   // присваивание ссылки атомарно
        if (source is null) return null;

        var copy = MediaFactory.MFCreateMediaType();
        try
        {
            source.CopyAllItems(copy);
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Параметры сжатого потока (SPS/PPS/VPS и аналог). Они появляются после
    /// первого keyframe и определяют, можно ли смешивать кадры двух сессий MFT.
    /// </summary>
    public byte[]? TryGetSequenceHeader()
    {
        if (_nvenc is not null || _nvencHeader is not null) return _nvencHeader;
        var type = OutputMediaType;
        if (type is null) return null;
        try { return type.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader); }
        catch (Exception ex) { ReportOptionalMftError(1, "MpegSequenceHeader", ex); return null; }
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Fps { get; private set; }
    internal VideoCodec ActiveCodec { get; private set; }
    internal string? AppliedRateControl { get; private set; }
    internal long? MftAdapterLuid { get; private set; }
    internal int? HostProcessId => (_nvenc as RemoteNvencSession)?.ProcessId;

    /// <summary>Читаемое имя выбранного MFT, например "NVIDIA H.264 Encoder MFT".</summary>
    public string EncoderName { get; private set; } = "";
    /// <summary>Короткая метка для UI в стиле ffmpeg: "h264_nvenc", "hevc_amf", "av1_qsv".</summary>
    public string EncoderLabel { get; private set; } = "";
    /// <summary>Вендор выбранного энкодера: NVIDIA / AMD / Intel / GPU.</summary>
    public string EncoderVendor { get; private set; } = "";

    private IMFTransform? _transform;
    private IMFMediaEventGenerator? _eventGen;
    private IMFDXGIDeviceManager? _deviceManager;
    private ID3D11Device? _device;

    private Thread? _eventThread;
    private Thread? _feedThread;
    private volatile bool _running;
    private volatile bool _mftDraining;
    private int _disposeStarted;
    private int _abandonStopRequested;
    private volatile bool _resourcesAbandoned;
    internal bool ResourcesAbandoned { get => _resourcesAbandoned; private set => _resourcesAbandoned = value; }
    private long _lastDeliveredDts = long.MinValue;
    private long _lastQueuedPts = long.MinValue;
    /// <summary>Последняя метка показа уже принятого входа, до перестановки B-кадров.</summary>
    public long LastQueuedPts => Interlocked.Read(ref _lastQueuedPts);

    internal bool WaitForOutputThrough(long ticks)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (_running && Interlocked.Read(ref _lastDeliveredDts) < ticks && clock.ElapsedMilliseconds < 2000)
            Thread.Sleep(5);
        return Interlocked.Read(ref _lastDeliveredDts) >= ticks;
    }

    // Запросы NeedInput от MFT. КРИТИЧНО: запрос нельзя терять — асинхронный MFT
    // повторно не просит. Потерянный запрос навсегда уменьшает глубину конвейера:
    // сначала дропы кадров, затем полная остановка кодирования (буфер «замерзает»).
    private readonly SemaphoreSlim _needInput = new(0);

    // Очередь входных кадров: энкодер забирает по METransformNeedInput.
    //
    // Глубина считается в Initialize от бюджета видеопамяти. Раньше было жёстко
    // 16 кадров с логикой «лучше дропнуть кадр, чем копить латентность» — но для
    // ЭТОГО приложения она неверна: мы не стримим, а пишем в кольцевой буфер,
    // и задержка кодирования даже в секунду не видна никак. Зато дроп кадра —
    // безвозвратная потеря плавности.
    //
    // Замеры на нагруженном GPU (GTA 3 DE, RTX 4060): ProcessInput в NVENC при
    // средних 8 мс даёт пики до 1068 мс — он ждёт, пока GPU домелет очередь команд
    // игры (наши CopyResource/VideoProcessorBlt асинхронные, вся их задержка
    // схлопывается сюда). Очередь в 16 кадров = 0.27 с, всплеск её переполнял:
    // из 3558 захваченных кадров в минуту кодировалось 2306, 1281 уходил в мусор.
    private int _maxInputQueue;
    private readonly record struct EncoderInputFrame(
        ID3D11Texture2D Texture,
        long Ticks,
        bool IsDuplicate,
        long EnqueuedQpc = 0);

    private readonly Queue<EncoderInputFrame> _inputQueue = new();
    private readonly object _queueLock = new();

    // Один сигнал на прирост очереди. При замене кадра её глубина не меняется,
    // даже если потребитель уже забрал сигнал и ещё ждёт _queueLock.
    // Дополнительное пробуждение допустимо только при остановке.
    private readonly SemaphoreSlim _inputAvailable = new(0);
    private long _frameDurationTicks;

    /// <summary>Кольцо текстур-копий на входе (см. <see cref="EncoderTexturePool"/>).</summary>
    private EncoderTexturePool? _copyPool;
    private EncoderSurfaceBudget _surfaceBudget;

    // CFR: таймстампы кадров квантуются к сетке 1/fps. Сырые времена WGC привязаны
    // к vsync монитора (на 144 Гц — интервалы 13.9/20.8 мс вперемешку) — плееры
    // честно воспроизводят этот джиттер, и запись «дёргается», хотя кадры все на месте.
    private long _cfrBase = -1;
    private long _lastCfrPts;

    // Жёсткий CFR как у ShadowPlay: если захват не принёс новый кадр к дедлайну
    // слота сетки (WGC под нагрузкой пропускает, статичный экран и т.п.) — пейсер
    // подаёт ДУБЛИКАТ предыдущего кадра. В файле нет ни одной дыры: ровно fps
    // кадров в секунду всегда; дубликаты статики энкодер сжимает почти в ноль.
    private readonly object _cfrLock = new();
    private Thread? _pacerThread;

    // Для пейсера: pts последнего РЕАЛЬНОГО кадра и наше wall-время его прихода.
    // Пауза меряется как (wallNow - _lastRealArrivalWall) — разность НАШИХ часов,
    // а цель заполнения строится от pts кадра: смещение эпох WGC/Stopwatch сокращается.
    private long _lastRealPts;
    private long _lastRealTicks;          // исходное время захвата того же кадра
    private long _lastRealArrivalWall;

    // ---------------- Экспериментальный pull-пейсинг ----------------
    //
    // Здесь слот идёт по ЧАСАМ ВЫХОДНОГО ВИДЕО (см. PullCfrPolicy), а кадр захвата
    // его не занимает: он становится кандидатом, и пейсер в момент слота берёт самый
    // свежий. Режим по умолчанию (см. PullPacing); AURA_PULL_PACING=0 возвращает
    // прежний push-путь.

    /// <summary>Читается один раз: смена сетки посреди записи разорвала бы PTS.</summary>
    private readonly bool _pullPacing = PullPacing.Enabled;
    private PullCandidate _pullCandidate;
    private long _pullLastClosedSlot = -1;
    private long _pullLastContentTicks = long.MinValue;
    private long _pullLastPreparedSlot = -1;
    private long _pullRetryDeadline;
    public long PullRecoveredWindow;
    public long PullCatchUpRepeatWindow;

    /// <summary>Prepare latest capture on the output tick, before this tick selects its candidate.</summary>
    internal Action? PreparePullFrame { get; set; }

    /// <summary>Сколько слотов закрывать за один тик пейсера при догонянии.</summary>
    private const int PullMaxBurstPerTick = 4;

    // Телеметрия pull-режима: по ней и решается, лучше ли стало на живом экране.
    /// <summary>Слотов закрыто свежим кадром.</summary>
    public long PullSelected;
    /// <summary>Слотов закрыто повтором (кадр не успел или не изменился).</summary>
    public long PullRepeated;
    /// <summary>Слотов, просроченных сверх потолка догоняния (пейсер не успевал).</summary>
    public long PullOverdue;
    /// <summary>Максимальный возраст выбранного кадра относительно слота, тики.</summary>
    public long PullMaxSlotAgeTicks;
    // Поминутные (обнуляются в DumpStats): где свежие кадры не доходят до энкодера.
    /// <summary>Кадров пришло кандидатами.</summary>
    public long PullCandidatesWindow;
    /// <summary>Слотов закрыто свежим кадром.</summary>
    public long PullFreshWindow;
    /// <summary>Слотов закрыто повтором.</summary>
    public long PullRepeatWindow;
    /// <summary>Слотов пропущено: повтор не принят (дыра в записи).</summary>
    public long PullSkippedWindow;
    /// <summary>Самая длинная серия повторов подряд.</summary>
    public long PullMaxRepeatStreak;
    private long _pullRepeatStreak;

    // Статистика для диагностики (скидывается в лог движком)
    public long FramesSubmitted;
    public long FramesDuplicated;
    public long FramesDroppedQueue;
    public long FramesDroppedRealQueue;
    /// <summary>
    /// Насколько время кадра в записи отходит от времени его захвата (за окно
    /// статистики). Больше кадра — видео уезжает от звука.
    /// </summary>
    public long MaxPtsLeadTicks = long.MinValue, MinPtsLeadTicks = long.MaxValue;
    /// <summary>Кадры, пришедшие позже, чем их слот закрыли повторы, — не записаны.</summary>
    public long FramesDroppedLate;
    /// <summary>Кадры, потерянные из-за того, что все слоты пула держал энкодер.</summary>
    public long FramesDroppedNoSlot;
    public long FramesDiscardedDuplicates;
    public long FramesSuppressedDuplicates;
    public long FramesEncoded;
    /// <summary>
    /// Сколько раз MFT попросил кадр (METransformNeedInput). Это ПОТОЛОК скорости
    /// кодирования: подать больше, чем у нас попросили, нельзя. Если запросов 26 в
    /// секунду при настроенных 60 — упирается именно энкодер, а не захват и не диск,
    /// причём по времени ProcessInput этого не видно (сам вызов быстрый).
    /// </summary>
    public long InputRequests;
    /// <summary>
    /// Сколько кадров одновременно находится ВНУТРИ энкодера: отдали в ProcessInput,
    /// но ещё не забрали из ProcessOutput. Если ProcessInput подвисает на сотни
    /// миллисекунд и в этот момент число упирается в константу — значит он ждёт
    /// освобождения внутренней поверхности MFT, а не очереди команд GPU. Это две
    /// разные болезни с разным лечением.
    /// </summary>
    public long MaxInFlight;
    private int _inFlight;
    /// <summary>
    /// Сколько раз пейсер отказался ставить дубликат из-за давления очереди/MFT.
    /// Пока счётчик растёт, жёсткого CFR нет: в файле окажется меньше 60 кадров в
    /// секунду, и запись будет «дёргаться» независимо от того, что показывает игра.
    /// </summary>
    public long PacerBlocked;

    /// <summary>Сколько кадров сейчас ждёт в очереди — для посекундной диагностики.</summary>
    public int QueueDepth { get { lock (_queueLock) return _inputQueue.Count; } }

    /// <summary>Свободных мест для повторов нет.</summary>
    public bool InputQueueSaturated { get { lock (_queueLock) return _inputQueue.Count >= _maxInputQueue; } }

    // До преобразования в NV12 отсекаем кадр, только если он вытеснит
    // другой настоящий кадр. Место повтора всегда доступно свежему изображению.
    internal bool ShouldDeferConversion
    {
        get
        {
            lock (_queueLock)
                return _inputQueue.Count >= _maxInputQueue && FirstDuplicateIndexLocked() < 0;
        }
    }

    private int FirstDuplicateIndexLocked()
    {
        int index = 0;
        foreach (var frame in _inputQueue)
        {
            if (frame.IsDuplicate) return index;
            index++;
        }
        return -1;
    }

    /// <summary>Попытки преобразования при полной очереди. Один кадр может быть отложен несколько раз.</summary>
    public long FramesSkippedBeforeConvert;
    public long FramesDeferredBeforeConvert;
    private long _lastDeferredSource = long.MinValue;

    internal void NoteSaturatedInput(long sourceTimestamp)
    {
        Interlocked.Increment(ref FramesSkippedBeforeConvert);
        if (Interlocked.Exchange(ref _lastDeferredSource, sourceTimestamp) != sourceTimestamp)
            Interlocked.Increment(ref FramesDeferredBeforeConvert);
    }
    public long FramesSkippedSameSlot;

    /// <summary>Размер кольца текстур и потолок очереди — их считает бюджет видеопамяти.</summary>
    public int PoolSlots => _copyPool?.Slots ?? 0;
    public int MaxQueue => _maxInputQueue;

    private static long NowQpcTicks() =>
        (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
               (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    /// <summary>Пишем ли мы сейчас десять бит. Решается при инициализации.</summary>
    public bool TenBit { get; private set; }

    /// <summary>Как тратить битрейт в NVENC; ставится до Initialize. MFT всегда пишет CBR.</summary>
    public BitrateMode BitrateMode { get; set; } = BitrateMode.Quality;

    public void Initialize(ID3D11Device device, int width, int height, int fps, long bitrateBps,
                           VideoCodec codec, bool preferTenBit = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeStarted) != 0, this);
        _device = device;
        Width = width; Height = height; Fps = fps;
        ActiveCodec = codec;
        AppliedRateControl = null;
        _frameDurationTicks = 10_000_000L / fps;

        // Десять бит просим у HEVC и AV1. У H.264 десятибитный профиль почти не
        // поддерживается плеерами, а NVENC его не умеет вовсе. AV1 Main по стандарту
        // включает 10 бит, и все декодеры AV1 (расширение Windows, браузеры,
        // видеокарты с аппаратным AV1) его понимают. Если конкретный MFT не примет
        // P010 или контейнер не соберётся, ниже и в движке есть откат на 8 бит.
        TenBit = preferTenBit && SupportsTenBit(codec);

        // На NVIDIA сначала прямой NVENC: у него есть то, чего нет в MFT (просмотр
        // вперёд, адаптивное квантование, B-кадры). Не открылся — обычный путь MFT.
        if (TryInitializeNvenc(device, width, height, fps, bitrateBps, codec)) return;

        try { InitializeMft(device, width, height, fps, bitrateBps, codec); }
        catch
        {
            // Даже отказ SetOutputType происходит после открытия аппаратной сессии.
            // Освободить её до следующей попытки, независимо от вызывающего кода.
            Dispose();
            throw;
        }
    }

    private void InitializeMft(ID3D11Device device, int width, int height, int fps, long bitrateBps,
                               VideoCodec codec)
    {
        // Слот входа возвращается в пул, только когда MFT сам отпустил образец (см.
        // MftTrackedSamples). Не вышло завести отслеживание — прежний порядок по выходам.
        try
        {
            var tracked = new MftTrackedSamples();
            tracked.Released += texture => _copyPool?.Release(texture);
            tracked.CallbackFailed += ex =>
            {
                string message = $"MFT не вернул входной образец (0x{ErrorCode(ex):X8}): {ex.Message}";
                if (_running && ReferenceEquals(_mftTracked, tracked)) FailWorkerOnce(message);
                else Log.Warn("Encoder", message);
            };
            _mftTracked = tracked;
        }
        catch (Exception ex) { Log.Warn("Encoder", $"Отслеживание входов MFT недоступно ({ex.Message}) — слот по выходу"); }

        // DXGI device manager — чтобы MFT работал на нашем D3D-устройстве
        _deviceManager = MediaFactory.MFCreateDXGIDeviceManager();
        _deviceManager.ResetDevice(device);

        Guid subtype = HardwareEncoders.SubtypeFor(codec);

        (_transform, EncoderName) = HardwareEncoders.Find(subtype, AdapterLuidOf(device), out var mftLuid) is { } found
            ? found
            : throw new NotSupportedException($"Аппаратный энкодер {codec} не найден. " +
               "Проверьте драйвер GPU или выберите H264.");
        MftAdapterLuid = mftLuid;
        EncoderVendor = HardwareEncoders.VendorOf(EncoderName);
        EncoderLabel = $"{codec.ToString().ToLowerInvariant()}_{HardwareEncoders.VendorTag(EncoderName)}";

        using var attrs = _transform.Attributes;
        // Асинхронный MFT обязателен к "разблокировке"
        attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
        // Отдаём MFT наш D3D-девайс: вход принимается прямо как GPU-текстуры
        _transform.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)(nint)_deviceManager.NativePointer);

        // Часть ключей ICodecAPI энкодер принимает только ДО установки типов —
        // после он отвечает E_INVALIDARG. Здесь ровно те, что меняют структуру
        // потока (B-кадры), остальные настраиваются ниже, после типов.
        _codecApi = CodecApi.For(_transform);
        ConfigureCodecApiEarly(bitrateBps);

        // Выходная конфигурация задаётся перед входной. При отказе любой
        // половины десятибитной пары согласовываем оба типа заново.
        TenBit = MftFormatNegotiation.Configure(TenBit, codec,
            tenBit => SetOutputFormat(subtype, codec, width, height, fps, bitrateBps, tenBit),
            tenBit => SetInputFormat(width, height, fps, tenBit));
        _surfaceBudget = EncoderSurfaceBudget.Plan(EncoderSurfaceBudget.Available(device),
            width, height, TenBit, _pullPacing);
        _copyPool = new EncoderTexturePool(device, _surfaceBudget);
        _maxInputQueue = _surfaceBudget.QueueLength;

        if (TenBit) Log.Info("Encoder", "Глубина цвета: десять бит (P010, профиль Main 4:2:0 10)");

        ConfigureCodecApi(fps, bitrateBps);

        _eventGen = _transform.QueryInterface<IMFMediaEventGenerator>();

        _adapterClock.Restart();
        _running = true;
        _transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

        _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "VideoEncoder.Events", Priority = ThreadPriority.AboveNormal };
        _eventThread.Start();
        _feedThread = new Thread(FeedLoop) { IsBackground = true, Name = "VideoEncoder.Feed", Priority = ThreadPriority.AboveNormal };
        _feedThread.Start();
        _pacerThread = new Thread(PacerLoop) { IsBackground = true, Name = "VideoEncoder.Pacer", Priority = ThreadPriority.AboveNormal };
        _pacerThread.Start();

        Log.Info("Encoder", $"HW-энкодер инициализирован: {codec}, {width}x{height}@{fps}, {bitrateBps / 1_000_000} Mbps");
        LogSurfaceBudget();
    }

    // ---------------- NVENC напрямую ----------------
    //
    // По умолчанию NVENC использует то же устройство D3D11, что и захват.
    // Для отдельного процесса применяются общие текстуры с keyed mutex.
    //

    // ПОТОК ОДИН. Подача, забор выхода и снятие отображения идут из одного потока,
    // как у OBS. Прежде подача и выдача шли из двух потоков параллельно.

    private INvencSession? _nvenc;
    private readonly Queue<long> _nvencInputPts = new();

    /// <summary>Когда кадр ушёл в NVENC (QPC), в том же порядке, что и _nvencInputPts.</summary>
    private readonly Queue<long> _nvencSubmitQpc = new();

    /// <summary>Сколько длится вызов отправки кадра в NVENC: окно контроллера нагрузки и минута статистики.</summary>
    private readonly LatencyStats _submitWindow = new(), _submitMinute = new();

    /// <summary>От отправки кадра до готового выхода, за минуту статистики.</summary>
    private readonly LatencyStats _encodeMinute = new();
    internal LatencyStats.Summary TakeSubmitLatency() => _submitMinute.Take();
    internal LatencyStats.Summary TakeEncodeLatency() => _encodeMinute.Take();

    /// <summary>Стоп-кадры за минуту статистики и за весь сеанс энкодера (см. FreezeStats).</summary>
    private readonly FreezeStats _freezeMinute = new(), _freezeSession = new();
    internal FreezeStats TakeFreezeMinute()
    {
        var minute = _freezeMinute.TakeAndReset();
        minute.MergeInto(_freezeSession);
        return minute;
    }

    /// <summary>Задержки за весь сеанс: для итоговой строки REPLAY_HEALTH.</summary>
    private readonly LatencyHistogram _submitSession = new(), _encodeSession = new();

    // Очередь энкодера: глубина и возраст самого старого ждущего кадра. Пейсер
    // смотрит раз в 4 мс; окно — для контроллера нагрузки, минута — для лога.
    private int _queueDepthWindowStart, _maxQueueDepthMinute, _maxQueueDepthSession;
    private double _maxPendingAgeWindow, _maxPendingAgeMinute, _maxPendingAgeSession;
    internal (int MaxDepth, double MaxAgeMs) TakeQueueMinute()
    {
        var r = (_maxQueueDepthMinute, _maxPendingAgeMinute);
        _maxQueueDepthMinute = 0; _maxPendingAgeMinute = 0;
        return r;
    }

    private int _adapterMaxLevel, _adapterDowngrades;
    private readonly System.Diagnostics.Stopwatch _sessionClock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>
    /// Итог работы энкодера одной строкой: главный показатель — сколько картинка
    /// стояла, а не число ошибок. Цель: самый долгий стоп-кадр в один кадр, ни
    /// одного длиннее 100 мс.
    /// </summary>
    internal string HealthReport()
    {
        TakeFreezeMinute();   // дособрать хвост минуты
        var f = _freezeSession;
        var submit = _submitSession.Summary();
        var encode = _encodeSession.Summary();
        return $"REPLAY_HEALTH длительность {_sessionClock.Elapsed:hh\\:mm\\:ss}, {Width}x{Height}@{Fps}, " +
               $"{(NvencDescription is { Length: > 0 } d ? d : "MFT")}; {f}; " +
               $"отправка в NVENC p50/p95/p99 {submit.P50:F1}/{submit.P95:F1}/{submit.P99:F1} мс (макс {submit.Max:F0}), " +
               $"до выхода p95 {encode.P95:F0} мс; очередь до {_maxQueueDepthSession} кадров, " +
               $"самый старый ждал {_maxPendingAgeSession:F0} мс; ступень нагрузки до {_adapterMaxLevel}, снижений {_adapterDowngrades}";
    }

    private NvencLoadAdapter? _nvencAdapter;
    private sealed record ReconfigureRequest(int Multipass, bool Aq, int? Level, string Reason, int Attempt = 1);
    private ReconfigureRequest? _pendingReconfigure;

    /// <summary>Настройки NVENC сейчас, коротко для строки провала; пусто — кодирует MFT.</summary>
    public string NvencDescription
    {
        get
        {
            if (_nvenc is not { } session) return "";
            var (multipass, aq) = _nvencAdapter?.Current ?? (session.Settings.Multipass, session.Settings.SpatialAq == 1);
            return $"NVENC, B-кадров {session.Settings.BFrames}, второй проход {(multipass > 0 ? "вкл" : "выкл")}, " +
                   $"AQ {(aq ? "вкл" : "выкл")}";
        }
    }

    /// <summary>Ступень снижения нагрузки NVENC для логов: «полное качество», «без второго прохода»…</summary>
    public string NvencLoadLevel => _nvencAdapter is { CanAdapt: true } a ? a.LevelName : "";
    private long _nvencLastDts = long.MinValue;
    private byte[]? _nvencHeader;
    private ID3D11Device? _nvencDevice;
    private ID3D11DeviceContext? _nvencContext;
    private ID3D11Texture2D[] _nvencInputs = [];
    private long _nvencSubmitted;

    /// <summary>
    /// Прямой NVENC выключен до конца работы программы: он уже вставал в этом
    /// процессе, и новая сессия NVENC рядом с зависшей не оживёт. Дальше — MFT.
    /// </summary>
    public static volatile bool DirectNvencDisabled;

    /// <summary>Кодирование идёт напрямую через NVENC, а не через MFT.</summary>
    public bool DirectNvenc => _nvenc is not null;

    /// <summary>Ресурсы кодирования для строки диагностики памяти.</summary>
    public string ResourceSummary() => _copyPool is { } pool
        ? $"{(_nvenc is null ? "MFT" : "NVENC")}: {_surfaceBudget.Describe(pool.AllocatedSlots, pool.AllocatedRepeats)}"
        : "пул закрыт";

    private void LogSurfaceBudget()
    {
        string info = $"Очередь кодирования: {_maxInputQueue} кадров, {ResourceSummary()}";
        if (_surfaceBudget.OverBudget)
            Log.Warn("Encoder", info + ". Минимальное число поверхностей превышает ориентир, очередь сокращена");
        else Log.Info("Encoder", info);
    }

    /// <summary>Поток готов к записи в файл: энкодер знает свои заголовки.</summary>
    public bool StreamReady => _nvenc is not null || OutputMediaType is not null;

    /// <summary>Состояние сессии NVENC и её последние вызовы — для лога, когда конвейер встал.</summary>
    public string? NvencTrace() => _nvenc?.Trace();

    /// <summary>Проверка в --dev (--selftest-encoder-stall): на сколько мс один раз замолчать.</summary>
    internal static int TestStallMs;

    /// <summary>
    /// Код удаления устройства захвата или NVENC; null — оба живы. Настоящее
    /// зависание видеокарты Windows сбрасывает за 2 с (TDR), и устройство
    /// становится удалённым. Живое устройство при молчании энкодера — это
    /// голодание или блокировка у нас, но не мёртвая видеокарта.
    /// </summary>
    public string? DeviceRemoved()
    {
        foreach (var (name, device) in new[] { ("захват", _device), ("NVENC", _nvencDevice) })
        {
            try
            {
                if (device is null) continue;
                var reason = device.DeviceRemovedReason;
                if (reason.Failure) return $"{name}: 0x{unchecked((uint)reason.Code):X8}";
            }
            catch (Exception ex) { Log.Warn("Encoder", $"Не прочитано состояние устройства {name}: {ex.Message}"); }
        }
        return null;
    }

    private VideoCodec _nvencCodec;

    private bool TryInitializeNvenc(ID3D11Device device, int width, int height, int fps, long bitrateBps, VideoCodec codec)
    {
        _nvencCodec = codec;
        if (DirectNvencDisabled)
        {
            Interlocked.Increment(ref NvencStats.FallbackCount);
            Log.Info("Encoder", "Выбран MFT: прямой NVENC отключён после ошибки в этом запуске");
            return false;
        }
        string adapter = AdapterDescriptionOf(device);
        if (!NvencSession.Available(adapter))
        {
            Log.Info("Encoder", $"Выбран MFT: прямой NVENC недоступен для адаптера «{adapter}»");
            return false;
        }
        if (RemoteHostDisabled)
            Log.Info("Encoder", "Пробую NVENC в процессе Aura: отдельный процесс не запрошен или отключён");
        else if (TryInitializeRemoteNvenc(device, width, height, fps, bitrateBps, codec))
            return true;


        ID3D11Device? encoderDevice = null;
        ID3D11DeviceContext? encoderContext = null;
        NvencSession? session = null;
        ID3D11Texture2D[] inputs = [];
        EncoderTexturePool? pool = null;
        try
        {
            // NVENC на САМОМ устройстве захвата, как MFT: без второго устройства и keyed mutex.
            // Отдельное устройство (в хосте или здесь) под RE4 давало 78–86% настоящих кадров
            // и остановки по 5 с: копия на нём стояла в очереди видеокарты за игрой, пока
            // устройство захвата с абсолютным приоритетом ждало ключ (8 ноября 2026).
            // Свои ссылки (AddRef): Dispose ниже отпускает только их, а не устройство захвата.
            encoderDevice = device.QueryInterface<ID3D11Device>();
            encoderContext = encoderDevice.ImmediateContext;

            long limit = EncoderSurfaceBudget.Available(device);
            var config = NvencSession.ConfigFor(codec, width, height, fps, bitrateBps, TenBit, BitrateMode);
            config.BufferCount = EncoderSurfaceBudget.RequestedInputs(limit, width, height, TenBit, _pullPacing, config.BufferCount);
            session = NvencSession.TryCreate(encoderDevice.NativePointer, config, out string error);
            if (session is null)
            {
                Log.Info("Encoder", $"NVENC напрямую недоступен ({error}) — кодирую через MFT");
                encoderContext?.Dispose();
                encoderDevice.Dispose();
                return false;
            }

            bool tenBit = session.Settings.TenBit == 1;
            int buffers = session.Settings.BufferCount;
            // Входные текстуры энкодера: по одной на выходной буфер. Текстура i
            // снова в деле, только когда выход её номера забран и отображение снято.
            var inputDesc = new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = tenBit ? Vortice.DXGI.Format.P010 : Vortice.DXGI.Format.NV12,
                SampleDescription = new Vortice.DXGI.SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
            };
            inputs = new ID3D11Texture2D[buffers];
            for (int i = 0; i < buffers; i++)
                inputs[i] = EncoderTexturePool.KeepResident(Aura.Core.Diagnostics.GpuResourceLedger.Track(encoderDevice.CreateTexture2D(inputDesc), "входы NVENC"));
            // Обычный пул на устройстве захвата: очередь плюс запас, без ключей.
            bool heavyStream = !NvencSession.UsesExtras(width, height, fps);
            _surfaceBudget = EncoderSurfaceBudget.Plan(limit, width, height, tenBit, _pullPacing,
                buffers, maxSlots: heavyStream ? 12 : 96);
            pool = new EncoderTexturePool(device, _surfaceBudget);
            // Пул сломан, а не NVENC: пересобираем конвейер, прямой NVENC не запрещаем
            pool.Corrupted += reason =>
            {
                if (!_running || _nvencFailed) return;
                _nvencFailed = true;
                Failed?.Invoke(reason);
            };

            _nvencAdapter = new NvencLoadAdapter(fps, session.Settings.Multipass, session.Settings.SpatialAq == 1);
            _pendingReconfigure = null;
            _nvencDevice = encoderDevice;
            _nvencContext = encoderContext;
            _nvencInputs = inputs;
            _copyPool = pool;
            TenBit = tenBit;
            AppliedRateControl = config.RateMode == 1 ? "CQ (VBR)" : "CBR";
            _nvenc = session;
        }
        catch (Exception ex)
        {
            // Keep the owned references available to the abandonment path, but do not publish the session.
            _nvencDevice = encoderDevice;
            _nvencContext = encoderContext;
            _nvencInputs = inputs;
            _copyPool = pool;
            RollbackInProcessNvenc(session, ex);
            Log.Info("Encoder", $"NVENC напрямую не поднялся ({ex.Message}) — кодирую через MFT");
            return false;
        }

        StartNvenc(session, width, height, fps, bitrateBps, codec, "в процессе Aura, на устройстве захвата, один поток");
        return true;
    }

    /// <summary>Общий хвост запуска NVENC: заголовок кодека, потоки, строки лога.</summary>
    private void StartNvenc(INvencSession session, int width, int height, int fps, long bitrateBps,
                            VideoCodec codec, string where)
    {
        _maxInputQueue = _surfaceBudget.QueueLength;
        _nvencHeader = session.SequenceHeader();

        EncoderName = "NVIDIA NVENC (напрямую)";
        EncoderVendor = "NVIDIA";
        EncoderLabel = $"{codec.ToString().ToLowerInvariant()}_nvenc";

        _adapterClock.Restart();
        _running = true;
        _eventThread = new Thread(NvencLoop) { IsBackground = true, Name = "VideoEncoder.Nvenc", Priority = ThreadPriority.AboveNormal };
        _eventThread.Start();
        _pacerThread = new Thread(PacerLoop) { IsBackground = true, Name = "VideoEncoder.Pacer", Priority = ThreadPriority.AboveNormal };
        _pacerThread.Start();

        Log.Info("Encoder", $"HW-энкодер: NVENC напрямую ({where}), {codec}, " +
                            $"{width}x{height}@{fps}, {bitrateBps / 1_000_000} Мбит/с " +
                            $"({RateControlPolicy.For(BitrateMode, codec, width, height, fps, bitrateBps, NvencSession.UsesExtras(width, height, fps))}); " +
                            session.Describe());
        if (session.RcInfo() is { Length: > 0 } rc) Log.Info("Encoder", $"NVENC, битрейт: {rc}");
        LogSurfaceBudget();
    }

    // ---------------- NVENC в отдельном процессе ----------------

    /// <summary>
    /// Хост требует явного разрешения. Исчерпание лимита отказов
    /// блокирует также локальный NVENC через DirectNvencDisabled.

    /// </summary>
    // По умолчанию NVENC работает в процессе Aura на устройстве захвата: хост с отдельным
    // устройством и keyed mutex под RE4 давал 78–86% настоящих кадров и остановки по
    // несколько секунд, а NVENC на устройстве захвата — 93–99% и отправку до 1,4 мс
    // (8 ноября 2026). Хост остаётся для проверок: AURA_NVENC_HOST=1.
    internal static bool RemoteHostDisabled =>
        Environment.GetEnvironmentVariable("AURA_NVENC_HOST") != "1" ||
        Volatile.Read(ref s_hostFailures) >= MaxHostFailures;

    /// <summary>
    /// Отказы с паузой не более получаса между соседними событиями.

    /// </summary>
    private static int s_hostFailures;
    private const int MaxHostFailures = 3;

    /// <summary>NVENC работает в отдельном процессе.</summary>
    public bool RemoteNvenc => _nvenc is RemoteNvencSession;

    /// <summary>
    /// Убить хост NVENC (сторож решил, что энкодер встал). Зависший вызов в Aura
    /// сразу возвращается, конвейер разбирается штатно, без брошенных объектов.
    /// </summary>
    public void AbortHost(string reason, bool countFailure = true)
    {
        if (_nvenc is not RemoteNvencSession remote) return;
        if (countFailure) NoteHostFailure();
        remote.Kill(reason, expected: true);
    }

    /// <summary>
    /// Остановить генерацию повторов и подачу, не ожидая зависшего драйвера.
    /// Ресурсы остаются у PipelineSession до подтверждённой остановки.
    /// </summary>
    internal void StopAbandonedWork()
    {
        if (Interlocked.Exchange(ref _abandonStopRequested, 1) != 0) return;
        PreparePullFrame = null;
        _running = false;
        _mftDraining = false;
        if (Volatile.Read(ref _disposeStarted) == 0)
        {
            _needInput.Release();
            _inputAvailable.Release();
        }
        AbortHost("конвейер брошен", countFailure: false);
    }

    /// <summary>Когда хост отказал последний раз (Environment.TickCount64).</summary>
    private static long s_lastHostFailure;
    private static readonly object HostFailureLock = new();
    private int _hostFailureCounted;

    /// <summary>Полчаса без отказов — прошлые отказы забываются: долгая сессия не копит их до MFT.</summary>
    private const long HostFailureMemoryMs = 30 * 60 * 1000;

    internal static int FailuresAfter(int count, long last, long now) =>
        count == 0 || now - last > HostFailureMemoryMs ? 1 : count + 1;

    private void NoteHostFailure()
    {
        if (Interlocked.Exchange(ref _hostFailureCounted, 1) != 0) return;
        int failures;
        lock (HostFailureLock)
        {
            long now = Environment.TickCount64;
            failures = FailuresAfter(s_hostFailures, s_lastHostFailure, now);
            Volatile.Write(ref s_hostFailures, failures);
            s_lastHostFailure = now;
        }

        if (failures >= MaxHostFailures)
        {
            DirectNvencDisabled = true;
            Log.Warn("Encoder", $"Хост NVENC отказал {failures} раза — до перезапуска Aura кодирую через MFT");
        }
    }

    internal static int HostGpuPriority(bool? hagsEnabled) =>
        hagsEnabled == false
            ? Interop.NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_REALTIME
            : Interop.NativeMethods.D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH;

    private bool TryInitializeRemoteNvenc(ID3D11Device device, int width, int height, int fps, long bitrateBps, VideoCodec codec)
    {
        if (AdapterLuidOf(device) is not long luid) return false;
        long limit = EncoderSurfaceBudget.Available(device);
        var config = NvencSession.ConfigFor(codec, width, height, fps, bitrateBps, TenBit, BitrateMode);
        config.BufferCount = EncoderSurfaceBudget.RequestedInputs(limit, width, height, TenBit, _pullPacing, config.BufferCount);
        int priority = HostGpuPriority(Hardware.GpuScheduling.HagsEnabled(luid));
        var session = RemoteNvencSession.TryStart(luid, priority, config, out string error);
        if (session is null)
        {
            Log.Info("Encoder", $"Хост NVENC не поднялся ({error}) — NVENC в процессе Aura");
            return false;
        }

        EncoderTexturePool? pool = null;
        try
        {
            bool tenBit = session.Settings.TenBit == 1;
            _surfaceBudget = EncoderSurfaceBudget.Plan(limit, width, height, tenBit, _pullPacing,
                session.Settings.BufferCount, maxSlots: 24);
            pool = new EncoderTexturePool(device, forHost: true, width, height, tenBit, slots: _surfaceBudget.Slots);
            if (!session.Attach(pool.SharedHandles, out string attachError))
                throw new InvalidOperationException(attachError);
            pool.Corrupted += reason =>
            {
                if (!_running || _nvencFailed) return;
                _nvencFailed = true;
                Failed?.Invoke(reason);
            };

            _nvenc = session;
            _nvencAdapter = new NvencLoadAdapter(fps, session.Settings.Multipass, session.Settings.SpatialAq == 1);
            _pendingReconfigure = null;
            _nvencDevice = null;
            _nvencContext = null;
            _nvencInputs = [];
            _copyPool = pool;
            TenBit = tenBit;
            AppliedRateControl = config.RateMode == 1 ? "CQ (VBR)" : "CBR";
        }
        catch (Exception ex)
        {
            Log.Info("Encoder", $"Хост NVENC не принял общие текстуры ({ex.Message}) — NVENC в процессе Aura");
            pool?.Dispose();
            session.Dispose();
            return false;
        }

        StartNvenc(session, width, height, fps, bitrateBps, codec, $"отдельный процесс PID {session.ProcessId}, один поток");
        return true;
    }

    private static string AdapterDescriptionOf(ID3D11Device device)
    {
        try
        {
            using var dxgiDevice = device.QueryInterface<Vortice.DXGI.IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            return adapter.Description.Description;
        }
        catch (Exception ex) { Log.Warn("Encoder", $"Не удалось определить адаптер NVENC: {ex.Message}"); return ""; }
    }

    /// <summary>
    /// Единственный поток NVENC: забирает готовые выходы, подаёт новые кадры и ждёт,
    /// когда нечего делать. Ни один вызов NVENC не идёт параллельно другому.
    /// </summary>
    private void NvencLoop()
    {
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "VideoEncoder.Nvenc");
        var session = _nvenc!;
        int buffers = session.Settings.BufferCount;
        // Сдвиг времени декодирования: с B-кадрами кадр N по порядку декодирования
        // декодируется на столько кадров раньше N-го входного. Без B-кадров сдвига нет.
        long reorderTicks = session.Settings.BFrames * _frameDurationTicks;
        _nvencReorderTicks = reorderTicks;
        while (_running)
        {
            try
            {
                if (_nvencFailed)
                {
                    // Сессия сломана: кадры очереди только возвращаем в пул, пока
                    // движок пересобирает конвейер на MFT
                    if (TakeInput(20, out var dropped)) _copyPool?.Release(dropped.Texture);
                    continue;
                }
                if (session.ReleaseFailed)
                {
                    FailNvenc("NVENC не отпустил буфер выхода или вход (UnlockBitstream/UnmapInputResource)");
                    continue;
                }
                if (session is RemoteNvencSession { Dead: true } deadHost)
                {
                    FailNvencHost(deadHost, deadHost.DeathReason);
                    continue;
                }
                // Проверка в --dev: энкодер один раз замолкает, как при зависании
                if (Interlocked.Exchange(ref TestStallMs, 0) is int stallMs and > 0) Thread.Sleep(stallMs);
                bool worked = false;
                while (!_nvencFailed && session.PendingCount > 0 && session.TryGet(0) is { } done)
                {
                    DeliverNvenc(done.Data, done.Pts, done.PictureType, reorderTicks);
                    worked = true;
                    if (session.ReleaseFailed) break;
                }
                // Ошибка может прийти вместе с последним целым кадром. До
                // следующей CopyResource её должен обработать верх цикла.
                if (!_running || _nvencFailed || session.ReleaseFailed || session is RemoteNvencSession { Dead: true }) continue;
                if (session.PendingCount < buffers && TakeInput(0, out var item))
                {
                    SubmitNvenc(session, item);
                    worked = true;
                }
                if (worked) continue;

                if (session.PendingCount >= buffers)
                {
                    // Все буферы в работе — ждём самый старый выход
                    if (session.TryGet(4) is { } frame) DeliverNvenc(frame.Data, frame.Pts, frame.PictureType, reorderTicks);
                }
                else
                {
                    // Буфер свободен: ждём кадр, но не дольше пары миллисекунд, если
                    // в работе есть выходы, которые пора забирать
                    if (TakeInput(session.PendingCount > 0 ? 2 : 20, out var next))
                        SubmitNvenc(session, next);
                }
            }
            catch (Exception ex)
            {
                if (!_running) break;
                FailNvenc($"Ошибка подачи или получения NVENC (0x{ErrorCode(ex):X8}): {ex.Message}");
            }
        }
    }

    // NVENC запрашивает кадр сам. У MFT запросы считаются в TransformNeedInput.
    private bool TakeInput(int timeoutMs, out EncoderInputFrame item)
    {
        if (!TryDequeueInput(timeoutMs, out item)) return false;
        Interlocked.Increment(ref InputRequests);
        return true;
    }

    private bool TryDequeueInput(int timeoutMs, out EncoderInputFrame item)
    {
        item = default;
        if (!_inputAvailable.Wait(timeoutMs) || Volatile.Read(ref _abandonStopRequested) != 0)
            return false;

        lock (_queueLock)
        {
            // При остановке поток будят и без кадра. При тайм-ауте Wait
            // пришедший одновременно кадр остаётся вместе со своим сигналом.
            if (!_running || !_inputQueue.TryDequeue(out item)) return false;
        }
        NoteDequeued(item);
        return true;
    }

    /// <summary>Перенести кадр на устройство энкодера и отправить в NVENC.</summary>
    private void SubmitNvenc(INvencSession session, EncoderInputFrame item)
    {
        if (session is RemoteNvencSession remote)
        {
            SubmitToHost(remote, item);
            return;
        }
        SubmitInProcess((NvencSession)session, item);
    }

    /// <summary>
    /// Отправка в хост NVENC: копию из общего слота в свой вход хост делает сам,
    /// под ключом. Остальное — как в процессе Aura: метки времени, повторы при
    /// ENCODER_BUSY, перенастройка ступени нагрузки.
    /// </summary>
    private void SubmitToHost(RemoteNvencSession session, EncoderInputFrame item)
    {
        var pool = _copyPool!;
        int slot = pool.SlotIndexOf(item.Texture);
        if (slot < 0)
        {
            pool.Release(item.Texture);
            return;
        }

        bool forceIdr = TakeNvencKeyframeRequest(item.Ticks);

        ApplyPendingReconfigure(session);

        long start = Diagnostics.PipelineProbe.Now();
        int result;
        RemoteNvencSession.EncodeReply reply;
        for (int busyRetries = 0; ; busyRetries++)
        {
            long submitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_nvencInputPts)
            {
                _nvencInputPts.Enqueue(item.Ticks);
                _nvencSubmitQpc.Enqueue(submitStart);
            }
            int inFlight = Interlocked.Increment(ref _inFlight);
            long peak;
            while (inFlight > (peak = Interlocked.Read(ref MaxInFlight)))
                if (Interlocked.CompareExchange(ref MaxInFlight, inFlight, peak) == peak) break;

            reply = session.EncodeSlot(slot, item.Ticks, forceIdr, retry: busyRetries > 0);
            result = reply.Result;
            double submitMs = System.Diagnostics.Stopwatch.GetElapsedTime(submitStart).TotalMilliseconds;
            _submitWindow.Add(submitMs);
            _submitMinute.Add(submitMs);
            _submitSession.Add(submitMs);

            pool.CompleteHostTransfer(item.Texture, reply.Slot);
            if (result >= 0) break;

            lock (_nvencInputPts) { RemoveLast(_nvencInputPts); RemoveLast(_nvencSubmitQpc); }
            Interlocked.Decrement(ref _inFlight);
            if (-result != NvencSession.StatusEncoderBusy) break;

            Interlocked.Increment(ref NvencStats.BusyCount);
            if (busyRetries >= NvencBusyRetries || !_running) break;
            if (session.PendingCount > 0 && session.TryGet(1) is { } done)
                DeliverNvenc(done.Data, done.Pts, done.PictureType, _nvencReorderTicks);
            else
                Thread.Sleep(1);
            if (session.ReleaseFailed || _nvencFailed || session.Dead) break;
        }
        if (reply.Slot == RemoteNvencSession.SlotAction.Quarantine ||
            result is RemoteNvencSession.EncodeSlotTimeout or RemoteNvencSession.EncodeNoInput)
        {
            if (forceIdr) RequestKeyframe();         // просьба ключевого кадра не теряется
            Diagnostics.PipelineProbe.ProcessInput.Add(start, Diagnostics.PipelineProbe.Now());
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref NvencStats.DroppedInputFrames);
            if (result == RemoteNvencSession.HostDead)
                FailNvencHost(session, session.DeathReason);
            else if (result != RemoteNvencSession.EncodeSlotTimeout)
                FailNvenc(reply.FailureReason);
            else if (Interlocked.Increment(ref _nvencAcquireFailures) is 1 or 100)
                Log.Warn("Encoder", $"NVENC: слот общего пула не получен хостом за 200 мс ({_nvencAcquireFailures} раз)");
            return;
        }
        FinishSubmit(result, forceIdr, start);
    }

    private void SubmitInProcess(NvencSession session, EncoderInputFrame item)
    {
        var pool = _copyPool!;
        if (!pool.Shared)
        {
            // Одно устройство с захватом: копия слота во вход NVENC на общем контексте под
            // тем же замком, что копии захвата. Сам вызов NVENC — вне замка: прежде он ждал
            // видеокарту внутри замка устройства, и вставал весь конвейер.
            var slotInput = _nvencInputs[(int)(_nvencSubmitted % _nvencInputs.Length)];
            try { lock (_device!) _nvencContext!.CopyResource(slotInput, item.Texture); }
            finally { pool.Release(item.Texture); } // перезапись встанет на видеокарте после копии
            EncodeInProcess(session, item, slotInput);
            return;
        }
        var shared = pool.AcquireForEncoder(item.Texture, 200);
        if (shared is null)
        {
            // Захват так и не отдал слот: кадр теряем, а слот возвращаем в пул.
            // Раньше он так и оставался занятым, и после 24 таких сбоев пул кончался
            // насовсем: дальше каждый кадр падал в «нет свободной текстуры».
            // Release сам вернёт ключ 0, а если не сможет, TryCopy починит слот.
            pool.Release(item.Texture);
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref NvencStats.DroppedInputFrames);
            if (Interlocked.Increment(ref _nvencAcquireFailures) is 1 or 100)
                Log.Warn("Encoder", $"NVENC: слот общего пула не получен за 200 мс ({_nvencAcquireFailures} раз)");
            return;
        }
        var input = _nvencInputs[(int)(_nvencSubmitted % _nvencInputs.Length)];
        try { _nvencContext!.CopyResource(input, shared); }
        finally { pool.ReleaseFromEncoder(item.Texture); }
        EncodeInProcess(session, item, input);
    }

    private void EncodeInProcess(NvencSession session, EncoderInputFrame item, ID3D11Texture2D input)
    {
        long start = Diagnostics.PipelineProbe.Now();

        // Просьба ключевого кадра (буфер потерял кадр или начал копить заново)
        bool forceIdr = TakeNvencKeyframeRequest(item.Ticks);

        // NVENC требует сериализовать перенастройку с отправкой кадра.
        ApplyPendingReconfigure(session);


        int result;
        for (int busyRetries = 0; ; busyRetries++)
        {
            long submitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lock (_nvencInputPts)
            {
                _nvencInputPts.Enqueue(item.Ticks);
                _nvencSubmitQpc.Enqueue(submitStart);
            }
            int inFlight = Interlocked.Increment(ref _inFlight);
            long peak;
            while (inFlight > (peak = Interlocked.Read(ref MaxInFlight)))
                if (Interlocked.CompareExchange(ref MaxInFlight, inFlight, peak) == peak) break;

            result = session.Encode(input.NativePointer, item.Ticks, forceIdr);
            double submitMs = System.Diagnostics.Stopwatch.GetElapsedTime(submitStart).TotalMilliseconds;
            _submitWindow.Add(submitMs);
            _submitMinute.Add(submitMs);
            _submitSession.Add(submitMs);
            if (result >= 0) break;

            // Кадр не ушёл: прослойка уже сняла отображение входа, выходной буфер не
            // занят. Снимаем его метку, чтобы очередь меток совпадала с выходами.
            lock (_nvencInputPts) { RemoveLast(_nvencInputPts); RemoveLast(_nvencSubmitQpc); }
            Interlocked.Decrement(ref _inFlight);
            if (-result != NvencSession.StatusEncoderBusy) break;

            // ENCODER_BUSY по nvEncodeAPI.h — «повторите через несколько миллисекунд»,
            // а не повод терять кадр. Пока ждём, забираем готовый выход, если он есть:
            // это и освобождает энкодер. Кадр теряем, только если NVENC занят дольше
            // нескольких попыток — дальше ждать значит задерживать весь поток.
            Interlocked.Increment(ref NvencStats.BusyCount);
            if (busyRetries >= NvencBusyRetries || !_running) break;
            if (session.PendingCount > 0 && session.TryGet(1) is { } done)
                DeliverNvenc(done.Data, done.Pts, done.PictureType, _nvencReorderTicks);
            else
                Thread.Sleep(1);
            if (session.ReleaseFailed || _nvencFailed) break;
        }
        FinishSubmit(result, forceIdr, start);
    }

    /// <summary>Итог отправки кадра: учёт потерь, ключевых кадров и времени — общий для обоих путей.</summary>
    private void FinishSubmit(int result, bool forceIdr, long start)
    {
        if (result < 0)
        {
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref NvencStats.DroppedInputFrames);
            if (forceIdr) RequestKeyframe();         // просьба ключевого кадра не теряется
            int status = -result;
            if (NvencSession.IsTransient(status))
            {
                if (Interlocked.Increment(ref _nvencTransientDrops) is 1 or 100 or 1000)
                    Log.Warn("Encoder", $"NVENC: {NvencSession.StatusName(status)} — кадр пропущен ({_nvencTransientDrops} раз)");
            }
            else FailNvenc($"отправка кадра → {NvencSession.StatusName(status)}");
            return;
        }
        if (result == 0)
        {
            // Буфер занят — так быть не должно (поток сам считает свободные). Кадр теряем честно.
            lock (_nvencInputPts) { RemoveLast(_nvencInputPts); RemoveLast(_nvencSubmitQpc); }
            Interlocked.Decrement(ref _inFlight);
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref NvencStats.DroppedInputFrames);
            if (forceIdr) RequestKeyframe();
            return;
        }
        if (result == NvencSession.AcceptedNeedMoreInput) Interlocked.Increment(ref NvencStats.NeedMoreInputCount);
        if (forceIdr) Interlocked.Increment(ref NvencStats.ForcedIdrCount);
        _nvencSubmitted++;
        Diagnostics.PipelineProbe.ProcessInput.Add(start, Diagnostics.PipelineProbe.Now());
    }

    private long _nvencAcquireFailures;

    /// <summary>Сколько раз повторить кадр после ENCODER_BUSY, прежде чем его потерять.</summary>
    private const int NvencBusyRetries = 5;

    /// <summary>Сдвиг декодирования для выходов, забранных внутри SubmitNvenc.</summary>
    private long _nvencReorderTicks;
    private long _nvencTransientDrops;

    /// <summary>Сессия NVENC сломана: дальше в неё ничего не отправляем.</summary>
    private volatile bool _nvencFailed;

    /// <summary>
    /// Выход был пропущен: следующие кадры могут ссылаться на пропавший опорный,
    /// поэтому до ближайшего ключевого кадра ничего не отдаём (и просим его).
    /// </summary>
    private bool _nvencResync;

    /// <summary>
    /// Хост NVENC умер или не ответил. NVENC при этом не запрещается: конвейер
    /// пересобирается с новым хостом (см. <see cref="NoteHostFailure"/>).
    /// </summary>
    private void FailNvencHost(RemoteNvencSession session, string reason)
    {
        if (_nvencFailed || ResourcesAbandoned) return;
        _nvencFailed = true;
        if (!session.ExpectedDeath) NoteHostFailure();
        Log.Error("Encoder", $"NVENC: {reason} — пересобираю конвейер с новым хостом");
        NotifyNvencFailure(reason);
    }

    private void FailNvenc(string reason)
    {
        if (ResourcesAbandoned) return;
        // Ошибка NVENC в хосте: свежий процесс с новой сессией может и подняться,
        // поэтому не запрещаем NVENC навсегда, а перезапускаем хост (после трёх
        // отказов NoteHostFailure сам переведёт на MFT)
        if (_nvenc is RemoteNvencSession remote)
        {
            Log.Error("Encoder", $"NVENC в хосте: {reason}. Состояние NVENC:\n{remote.Trace()}");
            remote.Kill(reason);
            FailNvencHost(remote, reason);
            return;
        }
        if (_nvencFailed) return;
        _nvencFailed = true;
        DirectNvencDisabled = true;
        Interlocked.Increment(ref NvencStats.FatalErrors);
        Log.Error("Encoder", $"NVENC: {reason} — сессия непригодна, дальше кодирую через MFT. " +
                             $"Состояние NVENC:\n{_nvenc?.Trace()}");
        NotifyNvencFailure(reason);
    }

    private void NotifyNvencFailure(string reason)
    {
        var handler = Failed;
        if (handler is not null) _ = Task.Run(() =>
        {
            if (!_running) return;
            try { handler(reason); }
            catch (Exception ex) { Log.Error("Encoder", $"Ошибка обработчика отказа NVENC: {ex}"); }
        });
    }

    private static void RemoveLast<T>(Queue<T> queue)
    {
        int count = queue.Count;
        for (int i = 0; i < count; i++)
        {
            T v = queue.Dequeue();
            if (i < count - 1) queue.Enqueue(v);
        }
    }

    private void DeliverNvenc(ArraySegment<byte> data, long pts, int pictureType, long reorderTicks)
    {
        if (ResourcesAbandoned) return;
        long inputPts;
        long submittedAt = 0;
        lock (_nvencInputPts)
        {
            inputPts = _nvencInputPts.Count > 0 ? _nvencInputPts.Dequeue() : pts;
            if (_nvencSubmitQpc.Count > 0) submittedAt = _nvencSubmitQpc.Dequeue();
        }
        if (submittedAt != 0)
        {
            double encodeMs = System.Diagnostics.Stopwatch.GetElapsedTime(submittedAt).TotalMilliseconds;
            _encodeMinute.Add(encodeMs);
            _encodeSession.Add(encodeMs);
        }
        Interlocked.Decrement(ref _inFlight);
        if (pictureType == NvencSession.SkippedPicture)
        {
            // Выход пропущен: метку сняли, чтобы следующие кадры не съехали на один
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref NvencStats.DroppedOutputFrames);
            var session = _nvenc;
            if (session is { LastSkipFatal: true }) FailNvenc(session.LastSkipReason);
            else
            {
                Log.Warn("Encoder", $"NVENC: {session?.LastSkipReason} — кадр пропущен, жду ключевой");
                _nvencResync = true;
                RequestKeyframe();
            }
            return;
        }

        long dts = Math.Min(inputPts - reorderTicks, pts);
        if (_nvencLastDts != long.MinValue && dts <= _nvencLastDts) dts = _nvencLastDts + 1;
        _nvencLastDts = dts;

        // Точка входа в поток — только IDR. Обычный I-кадр с B-кадрами может быть
        // «открытой» группой: B-кадры после него ссылаются на кадры ДО него, и клип,
        // начатый с такого кадра, рассыпается в первые мгновения. У AV1 ключевой
        // кадр драйвер может помечать как I, но I бывает и intra-only кадром, с
        // которого воспроизведение начать нельзя. Настоящий ключевой кадр AV1 NVENC
        // всегда отдаёт вместе с заголовком последовательности (repeatSeqHdr):
        // по нему и отличаем, иначе клип мог начаться с кадра, после которого
        // декодер показывает мусор.
        bool keyframe = pictureType == NvencSession.PictureIdr ||
                        (pictureType == NvencSession.PictureI && _nvencCodec == VideoCodec.AV1 &&
                         Saving.Mp4.Av1Obu.HasSequenceHeader(data.AsSpan()));
        if (_nvencResync)
        {
            if (!keyframe)
            {
                Interlocked.Increment(ref FramesDroppedRealQueue);
                Interlocked.Increment(ref NvencStats.DroppedOutputFrames);
                return;
            }
            _nvencResync = false;
        }
        if (keyframe)
        {
            _lastKeyframeTicks = pts;
            _nvencHeader ??= _nvenc?.SequenceHeader();
        }

        // SequenceHeader itself may have returned after shutdown abandoned this worker.
        if (ResourcesAbandoned) return;
        Interlocked.Increment(ref FramesEncoded);
        FrameEncoded?.Invoke(new EncodedFrame(data.Array!, data.Offset, data.Count,
                                              pts, _frameDurationTicks, keyframe, dts));
        Interlocked.Exchange(ref _lastDeliveredDts, dts);
    }

    /// <summary>Брошенные сессии NVENC: их поток завис в драйвере, освобождать под ним нельзя.</summary>
    private static readonly List<object> s_abandonedNvenc = [];

    private const int InProcessNvencShutdownMs = 3000;

    private void AbandonNvenc(INvencSession? session)
    {
        ResourcesAbandoned = true;
        // Do not release or clear fields under a worker that may still use them.
        // Keep the encoder's D3D references rooted even if the worker later exits.
        lock (s_abandonedNvenc)
        {
            s_abandonedNvenc.Add(this);
            if (session is not null) s_abandonedNvenc.Add(session);
        }
    }

    private void RollbackInProcessNvenc(INvencSession? session, Exception setupError)
    {
        if (session is not null && !CloseInProcessNvenc(session, drainTail: false))
        {
            // NVENC used the capture device. Do not start MFT on it or let pipeline teardown release it.
            throw new InvalidOperationException("Не удалось закрыть NVENC после ошибки запуска; устройство захвата оставлено.", setupError);
        }

        foreach (var input in _nvencInputs) input?.Dispose();
        _nvencInputs = [];
        _copyPool?.Dispose(); _copyPool = null;
        _nvencContext?.Dispose();
        _nvencContext = null;
        _nvencDevice?.Dispose();
        _nvencDevice = null;
    }

    private bool CloseInProcessNvenc(INvencSession session, bool drainTail)
    {
        var frames = new List<(ArraySegment<byte> Data, long Pts, int PictureType)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string phase = drainTail ? "EOS" : "destroy";
        bool completedInTime = false;
        // Join может истечь чуть раньше Stopwatch. Решение владельца оставить
        // ресурсы окончательно, даже если заблокированный вызов уже завершился.
        bool Expired() => ResourcesAbandoned || clock.ElapsedMilliseconds >= InProcessNvencShutdownMs;

        void DrainTail()
        {
            try
            {
                if (Expired()) return;
                session.EndOfStream();
                if (Expired()) return;
                Volatile.Write(ref phase, "drain");
                var drain = System.Diagnostics.Stopwatch.StartNew();
                while (!Expired() && drain.ElapsedMilliseconds < 1000 && !session.ReleaseFailed &&
                       !session.LastSkipFatal && session.PendingCount > 0)
                {
                    if (Expired()) return;
                    if (session.TryGet(50) is { } frame && !Expired())
                    {
                        // TryGet reuses its array. Never publish from this thread, even if it
                        // returns after the caller has abandoned the encoder and its recorder.
                        ArraySegment<byte> data = frame.PictureType == NvencSession.SkippedPicture
                            ? default : new(frame.Data.ToArray());
                        frames.Add((data, frame.Pts, frame.PictureType));
                    }
                }
            }
            catch (Exception ex) { Log.Info("Encoder", $"NVENC: хвост не выдан при закрытии ({ex.Message})"); }
        }

        // One owner for all native shutdown calls. A timeout does not cancel a driver call.
        var shutdown = new Thread(() =>
        {
            if (drainTail) DrainTail();
            if (Expired()) return;
            Volatile.Write(ref phase, "destroy");
            try
            {
                session.Dispose();
                completedInTime = !Expired();
            }
            catch (Exception ex) { Log.Warn("Encoder", $"NVENC: сессия не закрылась ({ex.Message})"); }
        }) { IsBackground = true, Name = "VideoEncoder.NvencShutdown" };
        shutdown.Start();

        int remainingMs = (int)Math.Max(0, InProcessNvencShutdownMs - clock.ElapsedMilliseconds);
        if (!shutdown.Join(remainingMs) || !completedInTime)
        {
            DirectNvencDisabled = true;
            AbandonNvenc(session);
            Log.Warn("Encoder", $"NVENC: закрытие не завершилось ({Volatile.Read(ref phase)}) — сессия и её устройство оставлены");
            return false;
        }

        try
        {
            foreach (var frame in frames)
                DeliverNvenc(frame.Data, frame.Pts, frame.PictureType, _nvencReorderTicks);
        }
        catch (Exception ex) { Log.Info("Encoder", $"NVENC: хвост не выдан при закрытии ({ex.Message})"); }
        return true;
    }

    private void DisposeNvenc()
    {
        _running = false;
        bool loopExited = JoinWorker(_eventThread, 3000);
        bool pacerExited = JoinWorker(_pacerThread, 5000);

        var session = Interlocked.Exchange(ref _nvenc, null);
        if (!loopExited && session is RemoteNvencSession stuckHost)
        {
            // Поток ждёт ответа хоста. Убитый хост отвечать перестаёт, вызов сразу
            // возвращается, и разбирать в Aura нечего бросать: видеопамять хоста
            // освобождает система.
            stuckHost.Kill("поток NVENC не завершился при закрытии", expected: true);
            loopExited = JoinWorker(_eventThread, 3000);
        }
        if (!loopExited || !pacerExited)
        {
            AbandonNvenc(session);
            Log.Warn("Encoder", "Поток NVENC или пейсер не завершился — сессия и её устройство оставлены. " +
                                $"Состояние NVENC:\n{session?.Trace()}");
            return;
        }
        if (session is RemoteNvencSession)
        {
            try
            {
                session.EndOfStream();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 1000 && !session.ReleaseFailed &&
                       !session.LastSkipFatal && session.PendingCount > 0)
                    if (session.TryGet(50) is { } frame)
                        DeliverNvenc(frame.Data, frame.Pts, frame.PictureType, _nvencReorderTicks);
            }
            catch (Exception ex) { Log.Info("Encoder", $"NVENC: хвост не выдан при закрытии ({ex.Message})"); }
            session.Dispose();
        }
        else if (session is not null && !CloseInProcessNvenc(session, drainTail: true)) return;

        lock (_queueLock) _inputQueue.Clear();
        foreach (var input in _nvencInputs) input.Dispose();
        _nvencInputs = [];
        _copyPool?.Dispose(); _copyPool = null;
        _nvencContext?.Dispose();
        _nvencContext = null;
        _nvencDevice?.Dispose();
        _nvencDevice = null;
        _needInput.Dispose();
        _inputAvailable.Dispose();
    }

    /// <summary>Есть ли у кодека десятибитный профиль, который мы готовы просить.</summary>
    public static bool SupportsTenBit(VideoCodec codec) => codec is VideoCodec.HEVC or VideoCodec.AV1;

    /// <summary>LUID видеокарты, на которой создано устройство; null — узнать не удалось.</summary>
    internal static long? AdapterLuidOf(ID3D11Device device)
    {
        try
        {
            using var dxgiDevice = device.QueryInterface<Vortice.DXGI.IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            var luid = adapter.Description.Luid;
            return ((long)luid.HighPart << 32) | luid.LowPart;
        }
        catch (Exception ex)
        {
            Log.Info("Encoder", $"Видеокарта устройства не определилась: {ex.Message}");
            return null;
        }
    }

    // MF_MT_YUV_MATRIX — в Vortice 3.x ключа нет, задаём по GUID
    private static readonly Guid MfMtYuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");

    /// <summary>
    /// Цветовые метаданные BT.709 limited (16-235) — ровно то, в чём VideoProcessor
    /// формирует NV12. Без них энкодер не пишет VUI, и плееры угадывают цвета сами.
    /// </summary>
    private static void SetColorInfo(IMFMediaType type)
    {
        type.Set(MediaTypeAttributeKeys.VideoNominalRange, 2u); // MFNominalRange_16_235
        type.Set(MediaTypeAttributeKeys.VideoPrimaries, 2u);    // MFVideoPrimaries_BT709
        type.Set(MediaTypeAttributeKeys.TransferFunction, 5u);  // MFVideoTransFunc_709
        type.Set(MfMtYuvMatrix, 1u);                            // MFVideoTransferMatrix_BT709
    }

    // ---------------- Настройка энкодера ----------------

    /// <summary>Интерфейс настройки энкодера; null — этот MFT его не отдаёт.</summary>
    private CodecApi? _codecApi;

    /// <summary>Адаптивный пресет качество/скорость.</summary>
    private QualityAdapter? _quality;

    /// <summary>Текущий пресет — показывается в статистике конвейера.</summary>
    public uint QualityPreset => _quality?.Preset ?? 0;

    /// <summary>
    /// Ключи ICodecAPI, которые задаются ДО установки медиатипов.
    ///
    /// B-кадры — главная причина, по которой энкодер держит кадры в себе и реже
    /// присылает NeedInput: чтобы сжать B-кадр, нужен следующий за ним опорный.
    /// Для записи геймплея они не нужны, а задержку конвейера дают прямую.
    /// После SetOutputType этот ключ NVIDIA отвечает E_INVALIDARG — структура
    /// потока к тому моменту уже зафиксирована.
    /// </summary>
    private void ConfigureCodecApiEarly(long bitrateBps)
    {
        if (_codecApi is null) return;

        // NVIDIA этот ключ не поддерживает ни до, ни после установки типов;
        // на её энкодере B-кадры и так выключены режимом низкой задержки.
        // Оставлено ради Intel/AMD, где ключ работает.
        _codecApi.Set(CodecApiGuids.AVEncMPVDefaultBPictureCount, 0u, optional: true);

        // Буфер VBV — тоже структурный параметр. Заданный ПОСЛЕ медиатипов он
        // принимается без ошибки, но энкодер продолжает жить со своим: в замерах
        // читалось 3 Мбит при заданных 40 (и с режимом низкой задержки, и без него).
        // Пробуем до типов — по той же причине, по которой сюда попали B-кадры.
        _codecApi.Set(CodecApiGuids.AVEncCommonBufferSize, (uint)bitrateBps, optional: true);

        // Режим управления битрейтом — из той же семьи структурных параметров.
        // Поставленный ПОСЛЕ медиатипов, VBR с потолком у NVENC не удерживался:
        // в логе стояло «VBR с потолком не принят энкодером», и чтение обратно
        // возвращало CBR. Пробуем до типов; удержалось или нет, проверит
        // ConfigureRateControl, который зовут уже после.
        _codecApi.Set(CodecApiGuids.AVEncCommonRateControlMode, ConstantBitRate, optional: true);
        _codecApi.Set(CodecApiGuids.AVEncCommonMeanBitRate, (uint)bitrateBps, optional: true);

        // Размер группы кадров — тоже структурный параметр, и ровно на нём это
        // подтвердилось замером. Выставленный ПОСЛЕ медиатипов, он у NVIDIA HEVC
        // принимается без ошибки и даже читается обратно, но энкодер продолжает жить
        // со своим значением по умолчанию: ключевой кадр каждые 60 кадров, то есть
        // каждую секунду, а не каждые две. В сохранённых клипах так и было — 181
        // ключевой кадр на три минуты, и каждый весил в 12 раз больше обычного:
        // 17.6% всего битрейта уходило на ключевые кадры, а кадры сразу после них
        // сжимались сильнее, чтобы отдать долг буфера. Выставленный здесь, до типов,
        // он соблюдается: на RTX 3070 группа стала 120 кадров. Позднее присваивание
        // в ConfigureCodecApi оставлено для энкодеров, которые понимают только его.
        _codecApi.Set(CodecApiGuids.AVEncMPVGOPSize, (uint)(Fps * 2), optional: true);

        ConfigureReferenceFrames();
    }

    /// <summary>Сколько опорных кадров просим у энкодера.</summary>
    private const uint WantedReferenceFrames = 3;

    /// <summary>
    /// Больше опорных кадров — меньше битрейта на неподвижный фон.
    ///
    /// ЗАЧЕМ. В режиме низкой задержки энкодер держит минимум опорных кадров, обычно
    /// один: каждый кадр предсказывается только от предыдущего. В геймплее фон и
    /// интерфейс почти не меняются, но их всё равно приходится описывать заново после
    /// каждого резкого движения камеры. С тремя опорными кадрами энкодер находит
    /// неизменившийся кусок на кадр-два назад и тратит на него биты один раз.
    /// Задержки это не добавляет: её дают B-кадры, а они у нас выключены.
    ///
    /// Ключ СТАТИЧЕСКИЙ: Microsoft прямо пишет, что он задаётся только до начала
    /// сеанса кодирования. Поэтому он здесь, вместе с остальными структурными
    /// параметрами, а не в ConfigureCodecApi — там энкодер уже отвечал бы отказом.
    ///
    /// Диапазон спрашиваем у драйвера: рекомендованное значение по умолчанию — 2,
    /// но верхняя граница у разных MFT разная, и запрос выше неё драйвер либо молча
    /// зажимает, либо отвергает целиком.
    /// </summary>
    private void ConfigureReferenceFrames()
    {
        if (_codecApi is null || !_codecApi.IsSupported(CodecApiGuids.AVEncVideoMaxNumRefFrame)) return;

        uint wanted = WantedReferenceFrames;
        if (_codecApi.TryGetUIntRange(CodecApiGuids.AVEncVideoMaxNumRefFrame, out uint min, out uint max))
            wanted = Math.Clamp(wanted, min, Math.Max(min, max));

        _codecApi.Set(CodecApiGuids.AVEncVideoMaxNumRefFrame, wanted, optional: true);
        if (_codecApi.TryReadUInt(CodecApiGuids.AVEncVideoMaxNumRefFrame, out uint accepted))
            Log.Info("Encoder", $"Опорных кадров: {accepted}");
    }

    /// <summary>eAVEncCommonRateControlMode: постоянный битрейт.</summary>
    private const uint ConstantBitRate = 0;

    /// <summary>eAVEncH265VProfile_Main_420_8.</summary>
    private const uint Main8Profile = 1;

    /// <summary>eAVEncH265VProfile_Main_420_10.</summary>
    private const uint Main10Profile = 2;

    private void SetOutputFormat(Guid subtype, VideoCodec codec, int width, int height, int fps,
                                 long bitrate, bool tenBit)
    {
        var next = MediaFactory.MFCreateMediaType();
        try
        {
            next.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            next.Set(MediaTypeAttributeKeys.Subtype, subtype);
            next.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate);
            next.Set(MediaTypeAttributeKeys.FrameSize, PackLong(width, height));
            next.Set(MediaTypeAttributeKeys.FrameRate, PackLong(fps, 1));
            next.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            next.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)(fps * 2));
            next.Set(MediaTypeAttributeKeys.Mpeg2Profile, codec == VideoCodec.H264 ? 100u
                : tenBit ? Main10Profile : Main8Profile);
            SetColorInfo(next);
            _transform!.SetOutputType(0, next, 0);
        }
        catch
        {
            next.Dispose();
            throw;
        }
        OutputMediaType?.Dispose();
        OutputMediaType = next;
        LogInputFormats();
    }

    private void SetInputFormat(int width, int height, int fps, bool tenBit)
    {
        using var input = MediaFactory.MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        input.Set(MediaTypeAttributeKeys.Subtype, tenBit ? VideoFormatGuids.P010 : VideoFormatGuids.NV12);
        input.Set(MediaTypeAttributeKeys.FrameSize, PackLong(width, height));
        input.Set(MediaTypeAttributeKeys.FrameRate, PackLong(fps, 1));
        input.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        SetColorInfo(input);
        _transform!.SetInputType(0, input, 0);
    }

    /// <summary>
    /// Какие форматы кадра энкодер согласен принимать. Только запись в лог.
    ///
    /// ЗАЧЕМ. Сейчас мы подаём NV12, то есть восемь бит на канал. Десятибитный P010
    /// заметно лучше держит плавные переходы: небо, дым, тёмные сцены перестают
    /// расслаиваться на полосы. Но поддержка зависит от конкретного MFT, а не от
    /// кодека: программный энкодер HEVC от Microsoft умеет только восемь бит, тогда
    /// как энкодеры NVIDIA и Intel десять бит обычно умеют.
    ///
    /// Гадать по названию драйвера бессмысленно, поэтому спрашиваем сам энкодер.
    /// Список типов он отдаёт после того, как задан выходной тип, и чтение его
    /// ничего не меняет. По этой строке в логе и станет ясно, стоит ли переводить
    /// конвейер на десять бит.
    /// </summary>
    private void LogInputFormats()
    {
        if (_transform is null) return;

        var names = new List<string>();
        bool tenBit = false;
        try
        {
            for (int index = 0; index < 32; index++)
            {
                IMFMediaType? available = null;
                try { available = _transform.GetInputAvailableType(0, index); }
                catch { break; }   // MF_E_NO_MORE_TYPES — список кончился
                if (available is null) break;

                using (available)
                {
                    Guid sub = available.GetGUID(MediaTypeAttributeKeys.Subtype);
                    if (sub == VideoFormatGuids.NV12) names.Add("NV12");
                    else if (sub == VideoFormatGuids.P010) { names.Add("P010 (10 бит)"); tenBit = true; }
                    else if (sub == VideoFormatGuids.Argb32) names.Add("ARGB32");
                    else names.Add(sub.ToString());
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("Encoder", $"Список входных форматов не читается: {ex.Message}");
            return;
        }

        if (names.Count == 0) return;
        Log.Info("Encoder", $"Энкодер принимает: {string.Join(", ", names)}" +
                            (tenBit ? " — десять бит доступны" : " — только восемь бит"));
    }

    /// <summary>
    /// Битрейт запасного кодировщика (MFT): CBR.
    ///
    /// eAVEncCommonRateControlMode: 0 = CBR, 1 = PeakConstrainedVBR,
    /// 2 = UnconstrainedVBR, 3 = Quality.
    ///
    /// История: сначала здесь стояло 3 (режим по качеству, битрейт гулял от 15 до
    /// 58 Мбит/с при заданных 50), потом 1 (VBR с потолком). Но VBR у NVENC считает
    /// средний по всей сессии и после простоя рабочего стола копит запас: на тех же
    /// кадрах CS2 30,8 Мбит/с без простоя и 60,1 после двух минут при заданных 30.
    /// Прямой NVENC теперь пишет «качество» (CQ с потолком, см. RateControlPolicy),
    /// а у MFT целевого качества с потолком нет, поэтому здесь CBR: на статичном
    /// экране он поток не раздувает.
    /// </summary>
    private void ConfigureRateControl(long bitrateBps)
    {
        if (_codecApi is null) return;

        uint mean = (uint)bitrateBps;

        // Запасной кодировщик пишет CBR в обоих режимах. VBR с потолком у NVENC
        // считает среднее по всей сессии и после простоя тратит накопленное на
        // потолке (см. RateControlPolicy), а режим по качеству (3) у MFT потолка не
        // держит: битрейт гулял от 15 до 58 при заданных 50.
        _codecApi.Set(CodecApiGuids.AVEncCommonRateControlMode, ConstantBitRate);
        _codecApi.Set(CodecApiGuids.AVEncCommonMeanBitRate, mean);
        bool confirmed = _codecApi.TryReadUInt(CodecApiGuids.AVEncCommonRateControlMode, out uint actual);
        bool cbr = confirmed && actual == ConstantBitRate;
        AppliedRateControl = !confirmed ? null : actual switch
        {
            ConstantBitRate => "CBR",
            1 => "VBR (peak)",
            2 => "VBR",
            3 => "CQ",
            _ => $"MFT RC {actual}"
        };
        Log.Info("Encoder", cbr
            ? $"Битрейт: CBR {mean / 1_000_000} Мбит/с"
            : $"Битрейт: энкодер не подтвердил CBR (режим {actual}), задан средний {mean / 1_000_000} Мбит/с");
    }

    /// <summary>Тюнинг через ICodecAPI: битрейт, GOP = 2 сек, качество записи. Ошибки не фатальны.</summary>
    private void ConfigureCodecApi(int fps, long bitrateBps)
    {
        if (_codecApi is null) return;

        // eAVEncCommonRateControlMode: 0 = CBR, 1 = PeakConstrainedVBR,
        // 2 = UnconstrainedVBR, 3 = Quality.
        //
        // Здесь стояло 3 с комментарием «CBR». Тройка — это режим ПО КАЧЕСТВУ:
        // энкодер сам выбирает битрейт под свой внутренний уровень качества, а
        // заданный пользователем игнорирует. В замерах по сохранённым клипам
        // фактический битрейт гулял от 15.0 до 58.1 Мбит/с при настройке 50 —
        // на простой сцене энкодер опускался втрое, и запись заметно проигрывала
        // NVIDIA App на тех же настройках (она пишет CBR).
        ConfigureRateControl(bitrateBps);
        _codecApi.Set(CodecApiGuids.AVEncMPVGOPSize, (uint)(fps * 2));
        // AVEncCommonLowLatency энкодер NVIDIA отвергает с E_INVALIDARG в ЛЮБОМ
        // виде (пробовали и VT_BOOL, и VT_UI4) — в логе это годами висело как
        // «ICodecAPI 9d3ecd55…: Value does not fall within the expected range».
        // Оставляем документированный VT_BOOL для тех MFT, где ключ работает,
        // а до NVENC добираемся двумя другими ключами ниже.
        _codecApi.Set(CodecApiGuids.AVEncCommonLowLatency, true, optional: true);

        // На NVIDIA этот режим нужен не только для задержки: под игровой нагрузкой
        // без него MFT в реальном логе запрашивал лишь 39–44 кадра/с при полной
        // очереди. С ним тот же NVENC держал целевые 60 кадров/с.
        _codecApi.Set(CodecApiGuids.AVLowLatencyMode, true);

        // Буфер VBV — запас, из которого энкодер берёт биты на резкое усложнение
        // картинки, не разваливая её в блоки. Задаётся СТРОГО ПОСЛЕ режима низкой
        // задержки: тот выставляет свой крошечный буфер (в замере — 3 Мбит при
        // 40 Мбит/с, меньше пяти кадров), и наше значение, выставленное раньше,
        // затиралось. Секунда — как у ShadowPlay.
        _codecApi.Set(CodecApiGuids.AVEncCommonBufferSize, (uint)bitrateBps, optional: true);

        // Стартовый пресет ставит сам адаптер — он же решает, поддерживает ли его
        // этот энкодер, и дальше подстраивает под нагрузку.
        // Низкая задержка включена выше; адаптер знает об этом и может попробовать
        // отдать её обратно ради качества, когда энкодер уверенно справляется.
        _quality = new QualityAdapter(_codecApi, fps, lowLatencyOn: true);

        _codecApi.LogRateControl();
        _codecApi.LogSupport();
    }

    // ---------------- Ключевые кадры по времени ----------------

    /// <summary>Как часто в буфере обязан появляться keyframe. Тики (100 нс).</summary>
    private const long KeyframeIntervalTicks = 2 * 10_000_000L;

    /// <summary>Не просить чаще, чем раз в полсекунды: запрос отрабатывает не мгновенно.</summary>
    private const long KeyframeRequestGapTicks = 5_000_000L;

    private long _lastKeyframeTicks = long.MinValue;
    internal bool HasEncodedKeyframe => Interlocked.Read(ref _lastKeyframeTicks) != long.MinValue;
    private long _lastKeyframeRequestTicks = long.MinValue;
    private bool _forceKeyframeUnavailable;

    /// <summary>Буфер повтора ждёт ключевой кадр на ближайшем входе.</summary>
    public void RequestKeyframe() => Interlocked.Exchange(ref _keyframeRequested, 1);

    private int _keyframeRequested;
    private long _recordingKeyframeFrom = long.MaxValue;

    // Запрос начала записи нельзя потратить на старый кадр из очереди.
    // Буфер повтора может одновременно попросить ключ на ближайшем входе.
    internal void RequestRecordingKeyframe(long firstPts) =>
        Interlocked.Exchange(ref _recordingKeyframeFrom, firstPts);

    internal bool TakeRecordingKeyframe(long sampleTicks)
    {
        long from = Interlocked.Read(ref _recordingKeyframeFrom);
        return from != long.MaxValue && sampleTicks >= from &&
               Interlocked.CompareExchange(ref _recordingKeyframeFrom, long.MaxValue, from) == from;
    }

    private bool TakeNvencKeyframeRequest(long sampleTicks)
    {
        bool recording = TakeRecordingKeyframe(sampleTicks);
        return Interlocked.Exchange(ref _keyframeRequested, 0) != 0 || recording;
    }

    /// <summary>Ограничение интервала между ключевыми кадрами по времени при падении FPS.</summary>
    private void MaybeForceKeyframe(long sampleTicks)
    {
        if (_forceKeyframeUnavailable || _codecApi is null) return;
        bool recording = TakeRecordingKeyframe(sampleTicks);
        if (!recording && Volatile.Read(ref _keyframeRequested) == 0 && _lastKeyframeTicks != long.MinValue &&
            sampleTicks - _lastKeyframeTicks < KeyframeIntervalTicks) return;
        // Просьба, пришедшая слишком скоро после прошлой, не теряется: флаг остаётся
        // и сработает на одном из следующих кадров.
        if (!recording && _lastKeyframeRequestTicks != long.MinValue &&
            sampleTicks - _lastKeyframeRequestTicks < KeyframeRequestGapTicks) return;
        Interlocked.Exchange(ref _keyframeRequested, 0);

        _lastKeyframeRequestTicks = sampleTicks;

        // Строго прямым вызовом: мы на потоке питателя, а обёртка .NET с чужого
        // потока отвечает E_NOINTERFACE (см. CodecApi).
        if (_codecApi.SetDirect(CodecApiGuids.AVEncVideoForceKeyFrame, 1u, out string error)) return;

        // Ключ не поддержан — больше не дёргаем. Останется штатный GOP по кадрам.
        _forceKeyframeUnavailable = true;
        Log.Info("Encoder", $"Ключевой кадр по требованию недоступен ({error})");
    }

    /// <summary>
    /// Подать кадр на кодирование. Текстура из пула VideoProcessorNv12 —
    /// делаем собственную GPU-копию, т.к. пул будет перезаписан.
    /// </summary>
    private ID3D11DeviceContext? _context;

    /// <summary>
    /// GPU-копия источника в свободный слот пула; null — свободных нет (энкодер
    /// держит всё, что есть). Текстура занята ссылкой вызывающего, см.
    /// <see cref="EncoderTexturePool"/>.
    /// </summary>
    private ID3D11Texture2D? CopyIntoPool(ID3D11Texture2D src, Diagnostics.GpuStageTimer? gpuTimer = null) =>
        _copyPool!.TryCopy(src, _context!, gpuTimer);

    /// <summary>Кадр вышел из энкодера: слот его входа свободен.</summary>
    private void ReleaseSubmitted()
    {
        ID3D11Texture2D? texture = null;
        lock (_submittedTextures) if (_submittedTextures.Count > 0) texture = _submittedTextures.Dequeue();
        _copyPool?.Release(texture);
    }

    /// <summary>Текстуры, поданные в энкодер, в порядке подачи: слот отпускается по выходу кадра.</summary>
    private readonly Queue<ID3D11Texture2D> _submittedTextures = new();

    // Дозаполнение коротких пропусков сетки задним числом (гонка пейсера с реальным
    // кадром неизбежна — пейсер может не успеть за 4-мс окно). Длинные паузы
    // закрывает пейсер в реальном времени.
    private const int MaxBackfillSlots = 8;

    /// <summary>Следующий слот сетки: по номеру слота, см. EncoderCfrPolicy.SlotPts.</summary>
    private long NextSlot(long pts) => EncoderCfrPolicy.NextSlot(pts, _cfrBase, Fps);

    /// <summary>
    /// Кадр попадает в тот же слот сетки 1/fps, что и прошлый настоящий кадр.
    ///
    /// Захват часто отдаёт кадры чаще частоты записи: 144 Гц монитор при записи в
    /// 60 кадров. Раньше каждый такой кадр честно масштабировался, переводился в
    /// NV12 и копировался в пул, а потом всё равно сдвигался в следующий слот или
    /// выбрасывался. Это до двух лишних проходов видеокарты на кадр как раз тогда,
    /// когда игра грузит её сильнее всего. Слот уже представлен кадром, поэтому
    /// второй можно пропустить ещё до преобразования. Кроме кадра, пришедшего у
    /// самой границы слота: см. EncoderCfrPolicy.RedundantInSlot.
    /// </summary>
    public bool SameSlotAsLastFrame(long ticks)
    {
        // В pull-модели слот выбирает пейсер по своим часам: кадр, «попавший в тот же
        // слот», — это просто более свежий кандидат, и выбрасывать его нельзя.
        if (_pullPacing) return false;

        lock (_cfrLock)
        {
            if (_cfrBase < 0 || Fps <= 0) return false;
            long natural = EncoderCfrPolicy.NaturalSlot(ticks, _cfrBase, Fps);
            if (!EncoderCfrPolicy.RedundantInSlot(ticks, natural, _lastCfrPts, _lastRealTicks, Fps))
                return false;
            // Экран жив: пейсер не должен считать это паузой
            _lastRealArrivalWall = NowQpcTicks();
            return true;
        }
    }

    public void SubmitFrame(ID3D11Texture2D nv12PoolTexture, long ticks, ID3D11DeviceContext context,
                            Diagnostics.GpuStageTimer? gpuTimer = null)
    {
        if (!_running) return;
        _context ??= context;

        if (_pullPacing)
        {
            SubmitPullCandidate(nv12PoolTexture, ticks, gpuTimer);
            return;
        }

        lock (_cfrLock)
        {
            if (!_running) return;
            // Квантование PTS к сетке CFR. Слот считается ДО копии в пул: кадр,
            // опоздавший за уже закрытый повторами слот, в энкодер не идёт вовсе.
            long pts;
            long natural;
            bool first = _cfrBase < 0;
            if (first)
            {
                natural = pts = ticks;
            }
            else
            {
                // Счёт слотов и число дубликатов задним числом — в EncoderCfrPolicy:
                // это единственная часть конвейера, которую можно проверить тестом.
                natural = EncoderCfrPolicy.NaturalSlot(ticks, _cfrBase, Fps);
                if (EncoderCfrPolicy.QuantizePts(ticks, _cfrBase, _lastCfrPts, Fps) is not long placed)
                {
                    // Слот давно закрыт повторами. Картинку сохраняем как источник
                    // следующих повторов, а время для пейсера — настоящее.
                    _copyPool!.KeepLatest(nv12PoolTexture, _context!);
                    _lastRealPts = natural;
                    _lastRealTicks = ticks;
                    _lastRealArrivalWall = NowQpcTicks();
                    Interlocked.Increment(ref FramesDroppedLate);
                    return;
                }
                pts = placed;
            }

            var copy = CopyIntoPool(nv12PoolTexture, gpuTimer);
            if (copy is null)
            {
                // Все слоты держит энкодер: кадр теряем, конвейер не ждёт
                Interlocked.Increment(ref FramesDroppedRealQueue);
                Interlocked.Increment(ref FramesDroppedNoSlot);
                return;
            }

            // Сначала резервируем слот настоящего кадра. Повторы берут
            // предыдущую картинку и не могут занять последнюю свободную текстуру.
            try
            {
                if (!first)
                {
                    int missing = EncoderCfrPolicy.BackfillSlots(_lastCfrPts, pts, _cfrBase, Fps, MaxBackfillSlots);
                    for (int i = 0; i < missing; i++)
                        if (!RepeatNextSlot()) break;
                }
                _copyPool!.KeepLatest(nv12PoolTexture, _context!);
            }
            catch
            {
                _copyPool!.Release(copy);
                throw;
            }
            if (!Enqueue(copy, pts, isDuplicate: false)) return;
            if (first) _cfrBase = ticks;
            _lastCfrPts = pts;
            long lead = pts - ticks;
            if (lead > Interlocked.Read(ref MaxPtsLeadTicks)) Interlocked.Exchange(ref MaxPtsLeadTicks, lead);
            if (lead < Interlocked.Read(ref MinPtsLeadTicks)) Interlocked.Exchange(ref MinPtsLeadTicks, lead);
            // Пейсер отсчитывает паузу от НАСТОЯЩЕГО времени кадра. Раньше сюда
            // шёл сдвинутый вперёд слот, повторы строились от него, и сдвиг видео
            // относительно звука не рассасывался никогда.
            _lastRealPts = natural;
            _lastRealTicks = ticks;
            _lastRealArrivalWall = NowQpcTicks();
            Interlocked.Increment(ref FramesSubmitted);
        }
    }

    // ---------------- pull-модель (AURA_PULL_PACING=1) ----------------

    /// <summary>
    /// Кадр не занимает слот сам: он становится кандидатом. Слот закроет пейсер по
    /// часам выходного видео и возьмёт на этот момент самый свежий кандидат.
    ///
    /// Метка и изображение обновляются под тем же замком, что и выбор слота.
    /// До постановки кандидата в очередь повторы берутся из предыдущего кадра.
    /// </summary>
    private void SubmitPullCandidate(ID3D11Texture2D nv12PoolTexture, long captureTicks,
                                     Diagnostics.GpuStageTimer? gpuTimer)
    {
        lock (_cfrLock)
        {
            if (!_running || (_pullCandidate.HasTexture && captureTicks < _pullCandidate.CaptureTicks)) return;
            var texture = _copyPool!.PrepareCandidate(nv12PoolTexture, _context!, gpuTimer);
            Interlocked.Increment(ref PullCandidatesWindow);
            _pullCandidate = new PullCandidate(texture, captureTicks);
        }
    }

    /// <summary>Один тик пейсера в pull-модели: закрыть созревшие слоты.</summary>
    private void PullTick()
    {
        // Use the same clock reading for both decisions when no conversion ran.
        // Otherwise a slot can become due between the check and the close.
        long now = NowQpcTicks();
        long preparedAt = -1;
        if (PreparePullFrame is { } prepare && PullCfrPolicy.ShouldPrepareFrame(
                now, _pullLastClosedSlot, _pullLastPreparedSlot, _cfrBase, Fps))
        {
            // Outside _cfrLock: the engine's frame gate owns conversion and shutdown draining.
            prepare();
            preparedAt = now = NowQpcTicks();
        }
        CloseDuePullSlots(now, preparedAt);
    }

    internal void CloseDuePullSlots(long now, long preparedAt = -1)
    {
        lock (_cfrLock)
        {
            if (!_running || _copyPool is null || _context is null) return;
            PullCandidate candidate = _pullCandidate;

            if (_cfrBase < 0)
            {
                if (!candidate.HasTexture) return;
                // База сетки — время первого кадра: раньше него слотов не существует.
                _cfrBase = candidate.CaptureTicks;
            }

            // No texture was produced. Retry from the normal timer loop, outside
            // both locks. A successful conversion is never performed twice.
            if (preparedAt >= 0 && !candidate.HasTexture && _pullRepeatStreak == 0 &&
                !InputQueueSaturated)
            {
                long deadline = PullCfrPolicy.RetryDeadline(now, _pullLastClosedSlot, _cfrBase, Fps);
                if (deadline > 0)
                {
                    _pullRetryDeadline = deadline;
                    return;
                }
            }

            if (preparedAt >= 0)
                _pullLastPreparedSlot = PullCfrPolicy.SlotIndex(preparedAt, _cfrBase, Fps);

            PullSlotPlan plan = PullCfrScheduler.Plan(now, _pullLastClosedSlot, _cfrBase, Fps,
                PullMaxBurstPerTick, candidate.HasTexture, candidate.CaptureTicks, _pullLastContentTicks);
            if (plan.CloseCount == 0) return;
            bool retried = _pullRetryDeadline != 0;
            _pullRetryDeadline = 0;

            // Сколько слотов пришлось бы закрыть без потолка — для телеметрии.
            long wanted = PullCfrPolicy.DueCount(now, _pullLastClosedSlot, _cfrBase, Fps, int.MaxValue);
            if (wanted > plan.CloseCount)
                Interlocked.Add(ref PullOverdue, wanted - plan.CloseCount);

            for (int i = 0; i < plan.CloseCount; i++)
            {
                bool last = i == plan.CloseCount - 1;
                long slot = _pullLastClosedSlot + 1;
                long pts = PullCfrPolicy.SlotPts(slot, _cfrBase, Fps);
                bool takeFresh = last && plan.UseCandidate;

                if (takeFresh)
                {
                    if (PutCandidateIntoFrame(candidate, pts))
                    {
                        if (retried && plan.CloseCount == 1) Interlocked.Increment(ref PullRecoveredWindow);
                        Interlocked.Increment(ref PullFreshWindow);
                        _pullRepeatStreak = 0;
                    }
                    else
                    {
                        Interlocked.Increment(ref PullSkippedWindow);
                    }
                }
                // Просроченный слот без повтора пропускаем, а не встаём на нём: иначе при
                // забитой очереди цикл каждый тик ломался на первом же повторе и свежий
                // кадр не попадал в запись десятки секунд (Outlast, GPU 93%, 7 ноября 2026).
                // Как у OBS: отставший видеопоток не догоняет каждый слот, а берёт последний.
                else
                {
                    if (TryQueueRepeat(pts))
                    {
                        Interlocked.Increment(ref PullRepeated);
                        if (!last || wanted > plan.CloseCount) Interlocked.Increment(ref PullCatchUpRepeatWindow);
                        Interlocked.Increment(ref PullRepeatWindow);
                    }
                    else Interlocked.Increment(ref PullSkippedWindow);
                    if (++_pullRepeatStreak > Interlocked.Read(ref PullMaxRepeatStreak))
                        Interlocked.Exchange(ref PullMaxRepeatStreak, _pullRepeatStreak);
                }

                _pullLastClosedSlot = slot;
            }
        }
    }

    /// <summary>Свежий кадр в слот. false — нет свободного слота пула или очередь не приняла.</summary>
    private bool PutCandidateIntoFrame(in PullCandidate candidate, long pts)
    {
        long captureTicks = candidate.CaptureTicks;
        var texture = _copyPool!.TryCopy(candidate.Texture!, _context!);
        if (texture is null)
        {
            Interlocked.Increment(ref FramesDroppedRealQueue);
            Interlocked.Increment(ref FramesDroppedNoSlot);
            return false;
        }

        if (!Enqueue(texture, pts, isDuplicate: false)) return false;

        _copyPool.AcceptCandidate();
        _pullCandidate = PullCandidate.Empty;
        _pullLastContentTicks = captureTicks;

        long lead = pts - captureTicks;
        if (lead > Interlocked.Read(ref MaxPtsLeadTicks)) Interlocked.Exchange(ref MaxPtsLeadTicks, lead);
        if (lead < Interlocked.Read(ref MinPtsLeadTicks)) Interlocked.Exchange(ref MinPtsLeadTicks, lead);

        long age = NowQpcTicks() - captureTicks;
        if (age > Interlocked.Read(ref PullMaxSlotAgeTicks)) Interlocked.Exchange(ref PullMaxSlotAgeTicks, age);

        Interlocked.Increment(ref FramesSubmitted);
        Interlocked.Increment(ref PullSelected);
        return true;
    }

    private bool RepeatNextSlot()
    {
        long pts = NextSlot(_lastCfrPts);
        if (!TryQueueRepeat(pts)) return false;
        _lastCfrPts = pts;
        return true;
    }

    /// <summary>Повтор прошлого кадра. false — повтор делать нечем или очередь его не приняла.</summary>
    private bool TryQueueRepeat(long pts)
    {
        var latest = _copyPool!.Latest;
        if (latest is null) return false;
        if (InputQueueSaturated)
        {
            Interlocked.Increment(ref FramesSuppressedDuplicates);
            Interlocked.Increment(ref PacerBlocked);
            return false;
        }
        var duplicate = _copyPool.TryCopy(latest, _context!);
        if (duplicate is null || !Enqueue(duplicate, pts, isDuplicate: true))
        {
            Interlocked.Increment(ref PacerBlocked);
            return false;
        }

        Interlocked.Increment(ref FramesDuplicated);
        return true;
    }

    /// <summary>Принимает владение копией. При отказе сразу возвращает её в пул.</summary>
    private bool Enqueue(ID3D11Texture2D tex, long pts, bool isDuplicate)
    {
        ID3D11Texture2D? release = tex;
        try
        {
            lock (_queueLock)
            {
                if (!_running) return false;
                int firstDuplicate = !isDuplicate && _inputQueue.Count >= _maxInputQueue
                    ? FirstDuplicateIndexLocked() : -1;
                var admission = EncoderQueueAdmissionPolicy.Decide(
                    isDuplicate, _inputQueue.Count, _maxInputQueue, firstDuplicate);
                if (admission == EncoderQueueAdmission.RejectDuplicate)
                {
                    Interlocked.Increment(ref FramesSuppressedDuplicates);
                    return false;
                }

                ID3D11Texture2D? displaced = null;
                if (admission == EncoderQueueAdmission.EvictDuplicate)
                {
                    displaced = RemoveQueuedFrameAt(firstDuplicate);
                    Interlocked.Increment(ref FramesDiscardedDuplicates);
                    Interlocked.Increment(ref FramesDroppedQueue);
                }
                else if (admission == EncoderQueueAdmission.EvictOldestReal)
                {
                    displaced = _inputQueue.Dequeue().Texture;
                    Interlocked.Increment(ref FramesDroppedRealQueue);
                    Interlocked.Increment(ref FramesDroppedQueue);
                }

                _inputQueue.Enqueue(new EncoderInputFrame(tex, pts, isDuplicate, System.Diagnostics.Stopwatch.GetTimestamp()));
                release = displaced;
                Interlocked.Exchange(ref _lastQueuedPts, pts);
                Diagnostics.PipelineProbe.ReportQueueDepth(_inputQueue.Count);
                if (admission == EncoderQueueAdmission.Append) _inputAvailable.Release();
                return true;
            }
        }
        finally
        {
            // Возврат ключа DXGI может ждать GPU. Потребитель в это время свободен.
            if (release is not null) _copyPool?.Release(release);
        }
    }

    private double OldestQueuedAgeMillisecondsLocked() => _inputQueue.Count == 0
        ? 0
        : System.Diagnostics.Stopwatch.GetElapsedTime(_inputQueue.Peek().EnqueuedQpc).TotalMilliseconds;

    private ID3D11Texture2D RemoveQueuedFrameAt(int removalIndex)
    {
        int count = _inputQueue.Count;
        ID3D11Texture2D? removed = null;
        for (int index = 0; index < count; ++index)
        {
            EncoderInputFrame frame = _inputQueue.Dequeue();
            if (index != removalIndex) _inputQueue.Enqueue(frame);
            else removed = frame.Texture;
        }
        return removed ?? throw new ArgumentOutOfRangeException(nameof(removalIndex));
    }

    /// <summary>
    /// Пейсер жёсткого CFR: длинные паузы захвата (статичный экран, меню) заполняет
    /// дубликатами последнего кадра в реальном времени. Каждый дубликат — СВОЯ копия
    /// в пуле: подача одной текстуры повторно заставляет NVENC сериализоваться на
    /// поверхности, и конвейер рушится до ~10 fps. Допуск в пять кадров — настоящий
    /// кадр слота всегда в приоритете; короткие гонки добирает backfill в SubmitFrame.
    /// </summary>
    private void PacerLoop()
    {
        try { PacerLoopCore(); }
        catch (Exception ex)
        {
            // В pull-режиме это единственный поток подачи. Без него даже
            // первый кадр может так и не дойти до кодировщика.
            if (_running) FailWorkerOnce($"Пейсер остановлен (0x{ErrorCode(ex):X8}): {ex.Message}");
        }
    }

    private void PacerLoopCore()
    {
        // Высокоточный таймер вместо Thread.Sleep: без глобального timeBeginPeriod(1)
        // сон квантуется по 15.6 мс, и пейсер ставил бы дубликаты пачками.
        using var timer = new Interop.PreciseTimer();
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "VideoEncoder.Pacer");
        while (_running)
        {
            long wait = _pullPacing && PreparePullFrame is not null
                ? PullCfrPolicy.PacerWaitTicks(NowQpcTicks(), _pullLastClosedSlot, _cfrBase, Fps, 40_000, _pullRetryDeadline)
                : 40_000;
            timer.Wait(wait); // До 4 мс; конвертация не должна отнимать время следующего слота.
            if (!_running) break;
            // Вне _cfrLock: смена пресета не должна держать подачу кадров
            _quality?.Tick(_adapterClock.ElapsedMilliseconds, Interlocked.Read(ref FramesEncoded),
                           Interlocked.Read(ref FramesSubmitted),
                           Interlocked.Read(ref PacerBlocked),
                           Interlocked.Read(ref FramesDroppedRealQueue),
                           Interlocked.Read(ref FramesDeferredBeforeConvert));
            SampleQueue();
            TickNvencAdapter(_adapterClock.ElapsedMilliseconds);

            if (_pullPacing)
            {
                PullTick();
                continue;
            }

            lock (_cfrLock)
            {
                if (_copyPool?.Latest is null || _cfrBase < 0 || _context is null) continue;
                // Пауза = сколько НАШЕГО времени прошло без реальных кадров; цель
                // заполнения отсчитывается от pts последнего кадра (часы WGC).
                // Отступ 5 кадров от «сейчас»: реальный кадр, идущий с задержкой
                // доставки 20-30 мс, всегда успевает занять свой слот первым.
                long silence = NowQpcTicks() - _lastRealArrivalWall;
                long fillTarget = _lastRealPts + silence - _frameDurationTicks * 5;
                for (int i = 0; i < 4 && NextSlot(_lastCfrPts) <= fillTarget; i++)
                    if (!RepeatNextSlot()) break;
            }
        }
    }

    private readonly System.Diagnostics.Stopwatch _adapterClock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Раз в окно спросить контроллер нагрузки NVENC, не пора ли сменить ступень.</summary>
    private void TickNvencAdapter(long now)
    {
        var adapter = _nvencAdapter;
        if (adapter is null || _nvenc is null) return;
        // Окно замеров снимаем только когда контроллер реально смотрит
        if (now < _nextAdapterCheck || Volatile.Read(ref _pendingReconfigure) is not null) return;
        _nextAdapterCheck = now + NvencLoadAdapter.WindowMs;
        var window = _submitWindow.Take();
        int depthNow = QueueDepth;
        int growth = depthNow - _queueDepthWindowStart;
        _queueDepthWindowStart = depthNow;
        double maxAge = _maxPendingAgeWindow;
        _maxPendingAgeWindow = 0;
        int? level = adapter.Tick(now, Interlocked.Read(ref FramesEncoded),
                                   Interlocked.Read(ref FramesSubmitted) + Interlocked.Read(ref FramesDuplicated),
                                   Interlocked.Read(ref FramesDroppedRealQueue), window.P99, maxAge, growth,
                                   out string reason, Interlocked.Read(ref FramesDeferredBeforeConvert));
        if (level is not int next) return;
        var (multipass, aq) = adapter.SettingsFor(next);
        Interlocked.CompareExchange(ref _pendingReconfigure, new(multipass, aq, next, reason), null);
    }

    private void ApplyPendingReconfigure(INvencSession session)
    {
        if (Volatile.Read(ref _pendingReconfigure) is not { } wanted) return;
        var adapter = _nvencAdapter;
        int result = session.Reconfigure(wanted.Multipass, wanted.Aq);
        if (result == 0)
        {
            if (wanted.Level is int level && adapter is not null)
            {
                if (level > adapter.Level) _adapterDowngrades++;
                _adapterMaxLevel = Math.Max(_adapterMaxLevel, level);
                adapter.Confirm(level);
                Log.Info("Encoder", $"Нагрузка NVENC: применена ступень {level}/{adapter.MaxLevel} " +
                                    $"«{adapter.LevelName}» ({wanted.Reason})");
            }
            else
                Log.Info("Encoder", $"Перенастройка NVENC: второй проход {wanted.Multipass}, AQ {wanted.Aq}");
        }
        else
        {
            bool busy = NvencSession.IsTransient(-result);
            if (busy && wanted.Attempt < 3)
            {
                // На следующем кадре, без ожидания на потоке отправки.
                Interlocked.CompareExchange(ref _pendingReconfigure, wanted with { Attempt = wanted.Attempt + 1 }, wanted);
                return;
            }
            if (!busy && wanted.Level.HasValue) adapter?.Disable();
            Log.Warn("Encoder", $"NVENC отклонил перенастройку: {NvencSession.StatusName(-result)} " +
                                $"({result}), попыток {wanted.Attempt}. Настройки сохранены. " +
                                (busy ? "Повторная оценка в следующем окне." : "Драйвер отклонил операцию."));
        }
        Interlocked.CompareExchange(ref _pendingReconfigure, null, wanted);
    }


    private long _nextAdapterCheck = NvencLoadAdapter.WindowMs;

    private readonly LatencyStats _queueWait = new();

    internal (LatencyStats.Summary Wait, int Depth, double OldestMs) TakeQueuePerformance()
    {
        var wait = _queueWait.Take();
        lock (_queueLock)
            return (wait, _inputQueue.Count, OldestQueuedAgeMillisecondsLocked());
    }

    private void NoteDequeued(EncoderInputFrame item)
    {
        if (item.EnqueuedQpc > 0)
            _queueWait.Add(System.Diagnostics.Stopwatch.GetElapsedTime(item.EnqueuedQpc).TotalMilliseconds);
        var (gapMs, cause) = _freezeMinute.Add(item.Ticks, item.IsDuplicate,
            Interlocked.Read(ref FramesDroppedRealQueue), 1000.0 / Math.Max(1, Fps),
            Interlocked.Read(ref FramesSkippedBeforeConvert), Interlocked.Read(ref FramesDroppedLate));

        if (gapMs <= 100) return;
        // Каждый заметный стоп-кадр отдельной строкой со временем: по минутной сводке
        // не видно, совпал ли он с чтением кадра в память или с чем-то ещё в логе
        var (readEndedMs, readWaitedMs) = Capture.ScreenshotService.LastReadback;
        bool duringReadback = readWaitedMs > 0 && Environment.TickCount64 - readEndedMs < gapMs + 250;
        Log.Info("Encoder", $"Интервал на входе {gapMs:F0} мс ({cause}), в очереди {QueueDepth}" +
                            (duringReadback ? $"; рядом шло чтение кадра в память, ждало {readWaitedMs:F0} мс" : ""));
    }

    /// <summary>Глубина очереди и возраст самого старого кадра в ней; зовётся пейсером раз в 4 мс.</summary>
    private void SampleQueue()
    {
        int depth;
        long oldest = 0;
        lock (_queueLock)
        {
            depth = _inputQueue.Count;
            if (depth > 0) oldest = _inputQueue.Peek().EnqueuedQpc;
        }
        double age = oldest == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime(oldest).TotalMilliseconds;
        if (depth > _maxQueueDepthMinute) _maxQueueDepthMinute = depth;
        if (depth > _maxQueueDepthSession) _maxQueueDepthSession = depth;
        if (age > _maxPendingAgeWindow) _maxPendingAgeWindow = age;
        if (age > _maxPendingAgeMinute) _maxPendingAgeMinute = age;
        if (age > _maxPendingAgeSession) _maxPendingAgeSession = age;
    }

    /// <summary>Проверка в --dev: перенастроить NVENC на ходу, как это сделал бы контроллер нагрузки.</summary>
    internal void RequestReconfigureForTest(int multipass, bool aq) =>
        Interlocked.CompareExchange(ref _pendingReconfigure, new(multipass, aq, null, "SelfCheck"), null);

    /// <summary>
    /// Цикл событий асинхронного MFT. Блокирующий GetEvent — нулевая задержка реакции.
    /// NeedInput здесь только учитывается (кормит отдельный поток), HaveOutput забирается сразу.
    /// При Dispose поток будится командой Drain (MFT шлёт DrainComplete).
    /// </summary>
    private void EventLoop()
    {
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "VideoEncoder.Events");
        while (_running || _mftDraining)
        {
            IMFMediaEvent? ev = null;
            try
            {
                ev = _eventGen!.GetEvent(0);
                if (!_running && !_mftDraining) break;
                var type = ev.EventType;

                if (type == MediaEventTypes.TransformDrainComplete) break;

                if (type == MediaEventTypes.TransformNeedInput)
                {
                    Interlocked.Increment(ref InputRequests);
                    _needInput.Release();
                }
                else if (type == MediaEventTypes.TransformHaveOutput)
                    DrainOutput();
            }
            catch (Exception ex)
            {
                if (_running) FailWorkerOnce($"MFT Event/ProcessOutput (0x{ErrorCode(ex):X8}): {ex.Message}");
                else if (_mftDraining) Log.Warn("Encoder", $"Ошибка выдачи остатка MFT: {ex.Message}");
                break;

            }
            finally { ev?.Dispose(); }
        }
    }

    /// <summary>
    /// Питатель: на каждый запрос MFT ждёт кадр СКОЛЬКО УГОДНО долго (статичный экран,
    /// меню, пауза — кадров нет минутами, это нормально) и подаёт его. ProcessInput из
    /// отдельного потока — штатный режим асинхронного MFT.
    /// </summary>
    private void FeedLoop()
    {
        using var mmcss = Interop.Mmcss.Join(Interop.Mmcss.Capture, "VideoEncoder.Feed");
        while (_running)
        {
            try
            {
                if (!_needInput.Wait(200)) continue;      // ждём запрос NeedInput
                // Пока MFT ждёт данные, держим один NeedInput и не запрашиваем следующий.
                EncoderInputFrame item;
                while (!TryDequeueInput(200, out item))
                    if (!_running) return;

                int inFlight = Interlocked.Increment(ref _inFlight);
                long peak;
                while (inFlight > (peak = Interlocked.Read(ref MaxInFlight)))
                    if (Interlocked.CompareExchange(ref MaxInFlight, inFlight, peak) == peak) break;

                // Просим keyframe ДО подачи кадра: ключ действует на следующий вход.
                try
                {
                    MaybeForceKeyframe(item.Ticks);
                    long piStart = Diagnostics.PipelineProbe.Now();
                    if (_mftTracked is { } tracked && TrySubmitTracked(tracked, item))
                    {
                        _consecutiveMftBusy = 0;
                        Diagnostics.PipelineProbe.ProcessInput.Add(piStart, Diagnostics.PipelineProbe.Now());
                        continue;
                    }
                    bool queued = false, submitted = false;
                    try
                    {
                        using var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(
                            typeof(ID3D11Texture2D).GUID, item.Texture, 0, false);
                        using var sample = MediaFactory.MFCreateSample();
                        sample.AddBuffer(buffer);
                        sample.SampleTime = item.Ticks;
                        sample.SampleDuration = _frameDurationTicks;
                        lock (_submittedTextures) _submittedTextures.Enqueue(item.Texture);
                        queued = true;
                        _transform!.ProcessInput(0, sample, 0);
                        submitted = true;
                    }
                    catch when (!submitted)
                    {
                        if (queued) lock (_submittedTextures) RemoveLast(_submittedTextures);
                        _copyPool?.Release(item.Texture);
                        throw;
                    }
                    _consecutiveMftBusy = 0;

                    Diagnostics.PipelineProbe.ProcessInput.Add(piStart, Diagnostics.PipelineProbe.Now());
                    // текстура из кольцевого пула — не Dispose, слот переиспользуется
                }
                catch
                {
                    // Кадр внутрь MFT не попал — счётчик «в работе» обязан вернуться.
                    // Иначе он уползает вверх навсегда, а по нему в статистике
                    // различают две РАЗНЫЕ причины просадки: энкодер ждёт свою
                    // внутреннюю поверхность (число упирается в потолок) или ждёт
                    // очередь команд GPU (число низкое). Соврав здесь, мы отправляем
                    // разбор в неверную сторону.
                    Interlocked.Decrement(ref _inFlight);
                    throw;
                }
            }
            catch (Exception ex)
            {
                if (!_running) break;
                HandleMftInputFailure(ex);
            }
        }
    }

    /// <summary>Входы MFT, сообщающие об освобождении (см. MftTrackedSamples); null — по выходам.</summary>
    private MftTrackedSamples? _mftTracked;

    /// <summary>
    /// Подать кадр отслеживаемым образцом. false — отслеживание сломалось, и кадр
    /// нужно подать по-старому (отслеживание после этого выключается).
    /// Исключение ProcessInput уходит наверх: слот при этом вернёт обработчик образца.
    /// </summary>
    private bool TrySubmitTracked(MftTrackedSamples tracked, EncoderInputFrame item)
    {
        IMFSample sample;
        try { sample = tracked.Prepare(item.Texture, item.Ticks, _frameDurationTicks); }
        catch (Exception ex)
        {
            if (tracked.ReleasedCount > 0 || tracked.SampleCount > 1)
            {
                // Отслеживание уже работало: в MFT есть кадры, слоты которых вернёт
                // только обработчик. Переход на учёт по выходам посреди потока
                // перепутал бы слоты — пересобираем конвейер.
                _copyPool?.Release(item.Texture);
                throw new InvalidOperationException("Не подготовлен отслеживаемый образец MFT: " + ex.Message, ex);

            }
            Log.Warn("Encoder", $"Отслеживаемый образец MFT не подготовлен ({ex.Message}) — дальше слот по выходу");
            _mftTracked = null;
            tracked.Dispose();
            return false;
        }
        try { _transform!.ProcessInput(0, sample, 0); }
        finally { sample.Dispose(); }   // MFT не взял кадр — обработчик вернёт слот прямо здесь
        return true;
    }

    /// <summary>
    /// Буфер под сжатый кадр, переиспользуется между вызовами DrainOutput.
    /// Живёт только на время события FrameEncoded — подписчики копируют данные себе.
    /// </summary>
    private byte[] _scratch = new byte[256 * 1024];

    private bool _outputTypeRefreshed;
    private bool _loggedBFrames;
    private int _workerFailed;
    private int _consecutiveMftBusy;
    private int _optionalMftWarnings;
    public long MftInputRejections;

    private static int ErrorCode(Exception ex) =>
        ex is SharpGen.Runtime.SharpGenException sharp ? sharp.ResultCode.Code : ex.HResult;

    private void ReportOptionalMftError(int flag, string field, Exception ex)
    {
        int hr = ErrorCode(ex);
        if (hr == Vortice.MediaFoundation.ResultCode.Attributenotfound.Code) return;
        if ((Interlocked.Or(ref _optionalMftWarnings, flag) & flag) != 0) return;
        Log.Warn("Encoder", $"Не прочитан атрибут MFT {field} (0x{hr:X8}): {ex.Message}");
    }

    private void HandleMftInputFailure(Exception ex)
    {
        long count = Interlocked.Increment(ref MftInputRejections);
        int hr = ErrorCode(ex);
        string reason = $"MFT ProcessInput (0x{hr:X8}), отказов {count}: {ex.Message}";
        if (hr == Vortice.MediaFoundation.ResultCode.Notaccepting.Code && ++_consecutiveMftBusy < 3)
        {
            // Отдельный отказ возможен при рассинхронизации NeedInput с выдачей.
            // Ждём новый запрос, сохраняем число пропущенных входов в статистике.
            if (count == 1 || count % 120 == 0) Log.Warn("Encoder", reason);
            return;
        }
        FailWorkerOnce(reason);
    }

    private void FailWorkerOnce(string reason)
    {
        if (Interlocked.Exchange(ref _workerFailed, 1) != 0) return;
        _running = false;
        Log.Error("Encoder", reason);
        var handlers = Failed;
        if (handlers is not null && Volatile.Read(ref _disposeStarted) == 0)
            _ = Task.Run(() => Observers.Notify("Encoder", handlers, handler => handler(reason), nameof(Failed)));
    }

    private bool AcceptMftOutputResult(SharpGen.Runtime.Result result)
    {
        if (result.Success) return true;
        if (result == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput) return false;
        FailWorkerOnce(result == Vortice.MediaFoundation.ResultCode.TransformStreamChange
            ? "MFT изменил выходной формат, требуется новый сеанс кодирования"
            : $"MFT ProcessOutput: 0x{result.Code:X8}");
        return false;
    }


    /// <summary>
    /// После первого сжатого кадра забираем у MFT ФАКТИЧЕСКИЙ выходной тип.
    /// В него энкодер дописывает заголовки кодека (SPS/PPS у H.264, av1C у AV1) —
    /// без них MP4-мультиплексор не может собрать файл и Finalize падает с
    /// MF_E_SINK_HEADERS_NOT_FOUND. Тип, который мы задавали при инициализации,
    /// этих данных не содержит.
    /// </summary>
    private int _outputTypeRefreshFailures;

    private void RefreshOutputTypeOnce(bool keyframe)
    {
        if (_outputTypeRefreshed) return;
        // Отдельные MFT отвечают только после первого ключевого кадра.
        // Если драйвер пока не готов, не опрашиваем его на каждом кадре.
        if (!keyframe && FramesEncoded % Math.Max(1, Fps) != 0) return;
        try
        {
            var current = _transform!.GetOutputCurrentType(0) ??
                throw new InvalidOperationException("MFT вернул пустой выходной тип");
            _initialOutputType = OutputMediaType;
            OutputMediaType = current; // присваивание ссылки атомарно
            _outputTypeRefreshed = true;
            Log.Info("Encoder", "Выходной тип обновлён из MFT");
            LogColorInfo(current);
        }
        catch (Exception ex)
        {
            if (++_outputTypeRefreshFailures is 1 or 60)
                Log.Warn("Encoder", $"Не удалось получить актуальный выходной тип MFT, попытка {_outputTypeRefreshFailures}: {ex.Message}");
        }
    }

    /// <summary>
    /// Цветовые метаданные ФАКТИЧЕСКОГО выходного типа энкодера.
    ///
    /// Мы задаём BT.709 limited при инициализации, но MFT вправе выставить в своём
    /// типе что угодно, а в MP4 уезжает именно он (ReplaySaver и ManualRecorder
    /// открывают поток этим типом). Расхождение здесь не ломает файл, но плеер
    /// растянет или сожмёт диапазон яркости — картинка будет выглядеть хуже при
    /// том же битрейте. Поэтому пишем фактические значения в лог.
    /// </summary>
    private static void LogColorInfo(IMFMediaType type)
    {
        static string Name(IMFMediaType t, Guid key, string[] names)
        {
            try
            {
                uint v = t.GetUInt32(key);
                return v < names.Length ? $"{names[v]}" : $"код {v}";
            }
            catch { return "не задано"; }
        }

        string range = Name(type, MediaTypeAttributeKeys.VideoNominalRange,
            ["неизвестно", "0-255 full", "16-235 limited", "48-208", "64-127"]);
        string primaries = Name(type, MediaTypeAttributeKeys.VideoPrimaries,
            ["неизвестно", "reserved", "BT.709", "BT.470-2 M", "BT.470-2 BG", "SMPTE170M", "SMPTE240M"]);
        string transfer = Name(type, MediaTypeAttributeKeys.TransferFunction,
            ["неизвестно", "linear", "gamma 1.8", "gamma 2.0", "gamma 2.2", "BT.709", "SMPTE240M", "sRGB"]);
        string matrix = Name(type, MfMtYuvMatrix,
            ["неизвестно", "BT.709", "BT.601", "SMPTE240M"]);

        Log.Info("Encoder", $"Цвет в выходном типе: диапазон {range}, матрица {matrix}, " +
                            $"первичные {primaries}, гамма {transfer}");
    }

    private void DrainOutput()
    {
        long drainStart = Diagnostics.PipelineProbe.Now();
        var streamInfo = _transform!.GetOutputStreamInfo(0);
        bool providesSamples = (streamInfo.Flags & (int)(
            OutputStreamInfoFlags.OutputStreamProvidesSamples |
            OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;

        var outBuffer = new OutputDataBuffer { StreamID = 0 };
        IMFSample? ourSample = null;
        if (!providesSamples)
        {
            ourSample = MediaFactory.MFCreateSample();
            // Буфер отпускаем сразу после AddBuffer: сэмпл держит свою ссылку. Иначе
            // наша висела бы до финализатора, а их при SustainedLowLatency почти нет —
            // та же утечка, что уже чинили в MfMp4Writer.CreateSample.
            using var outputMemory = MediaFactory.MFCreateMemoryBuffer(streamInfo.Size);
            ourSample.AddBuffer(outputMemory);
            outBuffer.Sample = ourSample;
        }

        var hr = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref outBuffer, out _);
        // Коллекция событий, если MFT её вернул, принадлежит вызывающему.
        outBuffer.Events?.Dispose();
        // Неудача — это чаще всего MF_E_TRANSFORM_NEED_MORE_INPUT: отдавать нечего,
        // и кадры законно остаются ВНУТРИ энкодера. Счётчик здесь трогать нельзя,
        // он опускается ровно тогда, когда кадр действительно вышел наружу.
        if (!AcceptMftOutputResult(hr)) { ourSample?.Dispose(); return; }
        Interlocked.Decrement(ref _inFlight);
        // С отслеживанием слот вернул сам MFT, отпустив образец
        if (_mftTracked is null) ReleaseSubmitted();

        using IMFSample sample = outBuffer.Sample!;
        using IMFMediaBuffer contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out IntPtr ptr, out _, out int currentLength);
        // Один переиспользуемый буфер вместо аллокации на кадр. DrainOutput зовётся
        // только из потока событий MFT, поэтому синхронизация не нужна, а подписчики
        // события обязаны скопировать данные себе (см. EncodedFrame) — оба так и делают.
        // Раньше здесь брался массив из ArrayPool и уходил во владение буферу: 60
        // массивов в секунду, каждый крупнее порога больших объектов, разных размеров.
        try
        {
            if (_scratch.Length < currentLength)
                _scratch = GC.AllocateUninitializedArray<byte>(Math.Max(currentLength, _scratch.Length * 2));
            Marshal.Copy(ptr, _scratch, 0, currentLength);
        }
        finally { contiguous.Unlock(); }

        bool keyframe = false;
        try { keyframe = sample.GetUInt32(SampleAttributeKeys.CleanPoint) != 0; }
        catch (Exception ex) { ReportOptionalMftError(2, "CleanPoint", ex); }
        RefreshOutputTypeOnce(keyframe);
        // Отсчёт «давно ли был ключевой» ведём по факту выдачи, а не по нашим просьбам
        if (keyframe) _lastKeyframeTicks = sample.SampleTime;

        // Время декодирования. Без B-кадров энкодер его не ставит, и оно равно
        // времени показа. С B-кадрами (их может включить сам драйвер, когда адаптер
        // качества снимает режим низкой задержки) кадры идут в порядке
        // декодирования, и время показа скачет — контейнеру нужны оба.
        long dts = long.MinValue;
        try { dts = (long)sample.GetUInt64(SampleAttributeKeys.DecodeTimestamp); }
        catch (Exception ex) { ReportOptionalMftError(4, "DecodeTimestamp", ex); }
        if (dts != long.MinValue && dts != sample.SampleTime && !_loggedBFrames)
        {
            _loggedBFrames = true;
            Log.Info("Encoder", "Энкодер выдаёт кадры в порядке декодирования (B-кадры) — время декодирования учитывается");
        }

        Interlocked.Increment(ref FramesEncoded);
        Diagnostics.PipelineProbe.DrainOutput.Add(drainStart, Diagnostics.PipelineProbe.Now());
        FrameEncoded?.Invoke(new EncodedFrame(_scratch, 0, currentLength,
                                              sample.SampleTime, sample.SampleDuration, keyframe, dts));
        Interlocked.Exchange(ref _lastDeliveredDts, dts == long.MinValue ? sample.SampleTime : dts);
    }

    private static ulong PackLong(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

    private static bool JoinWorker(Thread? thread, int timeoutMs) =>
        thread is null || (thread.ThreadState & ThreadState.Unstarted) != 0 || thread.Join(timeoutMs);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0 || ResourcesAbandoned) return;
        if (_nvenc is not null) { DisposeNvenc(); return; }
        _mftDraining = true;
        _running = false;

        _needInput.Release();      // будим питателя, если ждал запрос
        _inputAvailable.Release(); // и если ждал кадр
        // Питатель мог встать внутри ProcessInput: тогда он держит и MFT, и
        // текстуры пула. Таймаут не разрешение их освобождать (см. ниже).
        bool feedExited = JoinWorker(_feedThread, 2000);

        // Пейсер держит КОНТЕКСТ захвата и текстуры пула: пока он жив, ни то ни
        // другое трогать нельзя. Секунды мало ровно в том сценарии, где он и
        // залипает (GPU завален работой игры и CopyResource стоит), поэтому ждём
        // дольше, а при неудаче оставляем пул сборщику — как это уже сделано с MFT.
        bool pacerExited = JoinWorker(_pacerThread, 5000);
        // Stop ProcessInput before asking MFT to return its remaining output.
        try
        {
            if (feedExited && pacerExited && _eventThread is { IsAlive: true })
            {
                _transform?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
                _transform?.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            }
        }
        catch (Exception ex) { Log.Warn("Encoder", $"MFT не подтвердил выдачу остатка при закрытии: {ex.Message}"); }
        bool exited = JoinWorker(_eventThread, 2000);
        _mftDraining = false;

        // Пейсер обращается к ICodecAPI через QualityAdapter. Нельзя отпускать
        // COM-ссылки или чистить очередь под любым из трёх оставшихся потоков.
        if (!pacerExited || !feedExited || !exited)
        {
            ResourcesAbandoned = true;
            lock (s_abandonedNvenc) s_abandonedNvenc.Add(this);
            Log.Warn("Encoder", $"MFT не остановился (пейсер={pacerExited}, подача={feedExited}, события={exited}) — ресурсы сохранены");
            return;
        }

        lock (_queueLock) _inputQueue.Clear();
        try { _transform?.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); }
        catch (Exception ex) { Log.Warn("Encoder", $"MFT не подтвердил очистку при закрытии: {ex.Message}"); }
        _eventGen?.Dispose();
        _quality = null;
        _codecApi?.Release();
        _codecApi = null;
        _transform?.Dispose();
        if (_mftTracked is { } tracked)
            Log.Info("Encoder", $"MFT вернул входных образцов: {tracked.ReleasedCount} (образцов на слоты: {tracked.SampleCount})");
        _mftTracked?.Dispose();
        _mftTracked = null;
        _copyPool?.Dispose();
        _copyPool = null;
        _deviceManager?.Dispose();
        OutputMediaType?.Dispose();
        OutputMediaType = null;
        _initialOutputType?.Dispose();
        _initialOutputType = null;
        _needInput.Dispose();
        _inputAvailable.Dispose();
    }
}

/// <summary>
/// Кадр-кандидат pull-модели: последний готовый кадр, из которого пейсер выберет
/// содержимое очередного слота.
/// </summary>
/// <param name="Texture">Копия в пуле. Владение переходит к энкодеру только при постановке в очередь.</param>
/// <param name="CaptureTicks">
/// Время ЗАХВАТА содержимого (метка источника, часы QPC). Не путать со временем
/// слота: слот идёт по своим часам, а это — когда картинка реально появилась.
/// </param>
internal readonly record struct PullCandidate(ID3D11Texture2D? Texture, long CaptureTicks)
{
    public static PullCandidate Empty => default;

    public bool HasTexture => Texture is not null;
}
