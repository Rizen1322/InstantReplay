using System.Text.Json.Serialization;

namespace Aura.Core.Settings;

public enum VideoCodec { H264, HEVC, AV1 }

/// <summary>Как кодировщик тратит битрейт (см. Encoding.RateControlPolicy).</summary>
public enum BitrateMode
{
    /// <summary>Постоянное качество с потолком в два заданных битрейта.</summary>
    Quality,
    /// <summary>Ровно заданный битрейт (CBR).</summary>
    Economy
}

/// <summary>Глубина цвета записи.</summary>
public enum VideoBitDepth
{
    /// <summary>Десять бит, если их умеют и видеокарта, и энкодер; иначе восемь.</summary>
    Auto,
    /// <summary>Всегда восемь бит.</summary>
    Eight,
    /// <summary>Просить десять бит. Там, где их нет, всё равно будет восемь.</summary>
    Ten
}
public enum AudioTrackMode
{
    /// <summary>Одна дорожка: игра + микрофон смикшированы.</summary>
    Mixed,
    /// <summary>Две отдельные дорожки: игра и микрофон.</summary>
    Separate,
    GameOnly,
    MicOnly
}
/// <summary>Проверка состава до открытия захвата. Ни одна коррекция режима
/// не должна включать устройство, отключённое пользователем.</summary>
public readonly record struct AudioSelection(AudioTrackMode Mode, bool Game, bool Mic)
{
    public bool Conflict => (Game || Mic) &&
        (Mode == AudioTrackMode.GameOnly && !Game || Mode == AudioTrackMode.MicOnly && !Mic);

    public AudioTrackMode CompatibleMode => Conflict
        ? Game ? AudioTrackMode.GameOnly : AudioTrackMode.MicOnly
        : Mode;

    public bool IncludesGame => Game && CompatibleMode != AudioTrackMode.MicOnly;
    public bool IncludesMic => Mic && CompatibleMode != AudioTrackMode.GameOnly;
}

public enum NotificationPosition { TopLeft, TopRight, BottomLeft, BottomRight, TopCenter }
/// <summary>
/// Deep осталась только для чтения старых настроек: тема «Глубокая» убрана в 2.0,
/// и при загрузке она превращается в тёмную.
/// </summary>
public enum AppTheme { Dark, Light, System, Deep }
public enum AppLanguage { Ru, En, System }
public enum SaveSound { None, Classic, Soft, Custom, Glass, Drop }

/// <summary>
/// Все пользовательские настройки. Сериализуются в JSON
/// (%LocalAppData%\Aura\settings.json).
/// </summary>
public sealed class AppSettings
{
    // Снимок для подмены скалярных параметров конвейера. Вложенные объекты
    // общие с исходной конфигурацией, изменять их через копию нельзя.
    internal AppSettings ShallowCopy() => (AppSettings)MemberwiseClone();

    // ---------- Replay ----------
    /// <summary>Длина Instant Replay в секундах (15..900, либо своё значение).</summary>
    public int ReplayLengthSeconds { get; set; } = 180;

    /// <summary>
    /// Держать буфер повтора в файле на диске, а не в оперативной памяти. Так делает
    /// ShadowPlay: длинный буфер (10–30 минут на высоком битрейте) в память не
    /// помещается. Цена — постоянная запись на диск со скоростью битрейта.
    /// </summary>
    public bool ReplayBufferOnDisk { get; set; }

    // ---------- Видео ----------
    /// <summary>Высота кадра: 720/1080/1440/2160. Ширина считается по аспекту монитора.</summary>
    public int VerticalResolution { get; set; } = 1080;
    public const int MinFps = 15, MaxFps = 240;
    public const int MinBitrateMbps = 1, MaxBitrateMbps = 200;
    public int Fps { get; set; } = 60;
    /// <summary>
    /// Битрейт в Мбит/с. 20 — набор «Обычный» для HEVC 1080p60,
    /// см. RecordingQualityPolicy.
    /// </summary>
    public int BitrateMbps { get; set; } = 20;
    /// <summary>Ручное число сохраняется при смене разрешения, даже если совпало с рекомендацией.</summary>
    public bool ManualBitrate { get; set; }
    /// <summary>
    /// HEVC по умолчанию: файлы вдвое легче при той же картинке, и битрейты готовых
    /// наборов рассчитаны именно под него. Если видеокарта его не умеет, запуск
    /// сам уведёт настройку на H.264 (см. App.GuardCodec).
    /// </summary>
    public VideoCodec Codec { get; set; } = VideoCodec.HEVC;

    /// <summary>
    /// «Качество» по умолчанию: простые сцены легче, динамичным разрешено до двух
    /// заданных битрейтов. «Экономия»: ровно заданный битрейт.
    /// </summary>
    public BitrateMode BitrateMode { get; set; } = BitrateMode.Quality;

    /// <summary>
    /// Глубина цвета. Десять бит заметно лучше держат плавные переходы: небо, дым
    /// и тёмные сцены перестают расслаиваться на полосы. Размер файла при этом не
    /// растёт — битрейт задаётся отдельно.
    ///
    /// По умолчанию Auto: десять бит берутся, только если их подтвердили и
    /// видеопроцессор драйвера, и энкодер. Иначе запись идёт в восемь бит, и
    /// пользователю ничего делать не нужно.
    ///
    /// Работает с HEVC и AV1. У H.264 десятибитный профиль почти не
    /// поддерживается плеерами, а NVENC его не умеет вовсе.
    /// </summary>
    public VideoBitDepth BitDepth { get; set; } = VideoBitDepth.Auto;

    /// <summary>Индекс монитора для захвата (0 = основной).</summary>
    public int MonitorIndex { get; set; } = 0;
    public string? MonitorDeviceId { get; set; }
    /// <summary>Записывать курсор мыши.</summary>
    public bool RecordCursor { get; set; } = true;

    // ---------- Аудио ----------
    public bool CaptureGameAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = true;
    public AudioTrackMode TrackMode { get; set; } = AudioTrackMode.Mixed;
    [JsonIgnore] public AudioSelection Audio => new(TrackMode, CaptureGameAudio, CaptureMicrophone);
    // Сохраняем предупреждение при несвязанной записи настроек до выбора источников.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AudioNeedsReview { get; set; }
    /// <summary>ID устройства вывода (loopback). null = устройство по умолчанию.</summary>
    public string? RenderDeviceId { get; set; }

    /// <summary>
    /// Звук игры только из этой программы (имя exe без «.exe»), а не весь звук
    /// устройства. null — весь звук компьютера. Discord и браузер в запись тогда
    /// не попадают.
    /// </summary>
    public string? GameAudioProcess { get; set; }
    /// <summary>ID микрофона. null = устройство по умолчанию.</summary>
    public string? CaptureDeviceId { get; set; }
    /// <summary>0 для автоматического сведения, иначе номер входа с единицы.</summary>
    public int MicrophoneChannel { get; set; }
    /// <summary>Шумоподавление микрофона (noise gate: убирает фоновый гул в паузах).</summary>
    public bool MicNoiseSuppression { get; set; } = false;
    /// <summary>
    /// Порог шумодава в дБ: тише этого уровня микрофон глушится.
    /// -60 пропускает почти всё, -30 режет жёстко.
    /// </summary>
    public float MicNoiseGateDb { get; set; } = -44f;

    /// <summary>
    /// Шумоподавление микрофона нейросетью RNNoise: убирает гул, вентиляторы и
    /// клавиатуру прямо из голоса. Включено по умолчанию — стоит около процента ядра.
    /// </summary>
    public bool MicNeuralNoiseSuppression { get; set; } = true;

    /// <summary>Громкость звука игры в записи, проценты (0–200).</summary>
    public int GameVolumePercent { get; set; } = 100;

    /// <summary>Громкость микрофона в записи, проценты (0–200).</summary>
    public int MicVolumePercent { get; set; } = 100;

    /// <summary>Громкость предпросмотра в редакторе клипов, % (на сам файл не влияет).</summary>
    public int EditorVolumePercent { get; set; } = 100;

    // ---------- Горячие клавиши (строковый формат "Alt+F10") ----------
    public string HotkeySaveReplay { get; set; } = "Alt+F10";
    public string HotkeySaveLast30 { get; set; } = "Alt+Shift+F10";
    public string HotkeyToggleInstantReplay { get; set; } = "Alt+F11";
    public string HotkeyStartRecording { get; set; } = "Alt+F9";
    public string HotkeyStopRecording { get; set; } = "Alt+Shift+F9";
    public string HotkeyScreenshot { get; set; } = "Alt+PrintScreen";
    /// <summary>
    /// Скриншот выделенной области. PrintScreen без модификаторов — как в Lightshot;
    /// наш низкоуровневый хук перехватывает клавишу раньше системных «Ножниц».
    /// </summary>
    public string HotkeyScreenshotRegion { get; set; } = "PrintScreen";
    public string HotkeyOpenFolder { get; set; } = "Alt+F8";

    /// <summary>
    /// Push-to-talk: микрофон попадает в запись, пока удерживается всё сочетание.
    /// Пусто — микрофон пишется всегда. Клавиша не перехватывается: её же обычно
    /// держат для Discord, и она обязана доходить и до него, и до игры.
    /// </summary>
    public string? HotkeyPushToTalk { get; set; } = "";

    // Только явное пустое значение выключает PTT. Неразбираемая привязка
    // (включая JSON null) не должна сама включить постоянную запись микрофона.
    [JsonIgnore] public bool HasPushToTalk => HotkeyPushToTalk != "";
    [JsonIgnore] public bool InvalidPushToTalk =>
        HasPushToTalk && !Hotkeys.HotkeyParser.TryParse(HotkeyPushToTalk, out _);

    // ---------- Хранилище ----------
    [JsonPropertyName("SaveRootPath")]
    public string ConfiguredSaveRootPath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Aura");

    [JsonIgnore] internal string? TemporarySaveRoot { get; set; }
    [JsonIgnore] public string SaveRootPath
    {
        get => TemporarySaveRoot ?? ConfiguredSaveRootPath;
        set
        {
            ConfiguredSaveRootPath = value;
            TemporarySaveRoot = null;
        }
    }

    /// <summary>
    /// Папка для скриншотов — отдельная от записей: картинки не должны попадать в
    /// библиотеку клипов и в подсчёт занятого места видео, а искать их удобнее там,
    /// где система держит изображения.
    /// </summary>
    public string ScreenshotFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Aura");

    /// <summary>
    /// Версия, для которой человек уже видел список изменений. Пусто — приложение
    /// поставили впервые: «что нового» после первой установки показывать незачем.
    /// </summary>
    public string? LastSeenVersion { get; set; }

    /// <summary>
    /// Показывали ли уже страницу разрешения на захват без рамки. Спрашиваем один
    /// раз: если человек осознанно отказал, открывать «Параметры» при каждом запуске —
    /// не забота, а навязчивость.
    /// </summary>
    public bool BorderlessPermissionAsked { get; set; }
    /// <summary>
    /// Раскладывать записи по папкам игр (Videos\Aura\Counter-Strike 2\…).
    /// В интерфейсе переключателя нет — это поведение по умолчанию; выключить можно
    /// только правкой settings.json.
    /// </summary>
    public bool GroupByGame { get; set; } = true;
    /// <summary>
    /// Шаблон имени файла. Плейсхолдеры: {game} {date} {time} {preset}.
    /// Настройка «для своих»: меняется только в settings.json, в интерфейсе её нет.
    /// </summary>
    public string FileNameTemplate { get; set; } = "{game} {date} - {time}";
    /// <summary>Счётчик сохранённых повторов (для статистики).</summary>
    public int TotalReplaysSaved { get; set; }

    /// <summary>
    /// Старый путь к LosslessCut оставлен для миграции: Aura может найти лежащий
    /// рядом ffmpeg. Внешний редактор больше не запускается.
    /// </summary>
    public string? LosslessCutPath { get; set; }

    /// <summary>Путь к ffmpeg.exe для сжатия и встроенного lossless-экспорта.</summary>
    public string? FfmpegPath { get; set; }

    /// <summary>Под какой размер вложения сжимать, МБ (у Discord без Nitro — 20).</summary>
    public int AttachmentSizeMb { get; set; } = DefaultAttachmentSizeMb;

    /// <summary>Лимит вложения Discord без Nitro. Был 10 МБ, с 2025-го — 20.</summary>
    public const int DefaultAttachmentSizeMb = 20;

    // ---------- Уведомления / UI ----------
    public bool ShowNotifications { get; set; } = true;
    public NotificationPosition NotificationPosition { get; set; } = NotificationPosition.BottomRight;
    /// <summary>Длительность показа уведомления, сек.</summary>
    public double NotificationDurationSeconds { get; set; } = 3.5;
    /// <summary>Звук при сохранении повтора.</summary>
    public SaveSound SaveSound { get; set; } = SaveSound.Soft;
    /// <summary>Свой WAV для звука сохранения (SaveSound = Custom).</summary>
    public string? CustomSaveSoundPath { get; set; }
    /// <summary>Ширина боковой колонки в пикселях; тянется за правый край.</summary>
    public double SidebarWidth { get; set; } = 236;
    public AppTheme Theme { get; set; } = AppTheme.Dark;
    public bool SnowEnabled { get; set; } = true;
    public AppLanguage Language { get; set; } = AppLanguage.System;
    /// <summary>
    /// Масштаб интерфейса: 0 — подобрать по монитору (на 2K и 4K крупнее),
    /// иначе множитель 0.9 / 1.0 / 1.15 / 1.35.
    /// </summary>
    public double UiScale { get; set; } = 0;

    // ---------- Система ----------
    public bool AutoStartWithWindows { get; set; } = false;
    /// <summary>При запуске вместе с Windows не показывать окно, только значок в трее.</summary>
    public bool StartMinimizedToTray { get; set; } = true;
    /// <summary>Автоматически включать Instant Replay при запуске приложения.</summary>
    public bool AutoStartReplayBuffer { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;

    // ---------- Драйвер NVIDIA ----------
    /// <summary>Проверять новый драйвер NVIDIA примерно раз в неделю.</summary>
    public bool CheckNvidiaDriver { get; set; } = true;
    /// <summary>Когда проверяли в последний раз (UTC). Раньше срока не дёргаем сеть.</summary>
    public DateTime LastDriverCheckUtc { get; set; } = DateTime.MinValue;
    /// <summary>
    /// О какой версии драйвера уже сообщили. Пока не выйдет следующая — молчим,
    /// чтобы уведомление не всплывало каждую неделю про один и тот же драйвер.
    /// </summary>
    public string? NotifiedDriverVersion { get; set; }
    // Репозиторий обновлений больше не настройка, а константа UpdateService.Repo:
    // релизы берутся только из официального репозитория проекта. Раньше пустое
    // значение в сохранённом settings.json молча отключало проверку обновлений.

    [JsonIgnore]
    public long BitrateBps => BitrateMbps * 1_000_000L;

    /// <summary>
    /// Нормализовать значения, пришедшие из settings.json. Файл настроек доступен
    /// пользователю и переживает версии приложения, поэтому UI не может быть
    /// единственной границей валидации.
    /// </summary>
    public void Normalize()
    {
        ReplayLengthSeconds = Math.Clamp(ReplayLengthSeconds, 5, 1800);
        VerticalResolution = Math.Clamp(VerticalResolution, 360, 4320);
        Fps = Math.Clamp(Fps, MinFps, MaxFps);
        BitrateMbps = Math.Clamp(BitrateMbps, MinBitrateMbps, MaxBitrateMbps);
        MonitorIndex = Math.Max(0, MonitorIndex);
        MicNoiseGateDb = float.IsFinite(MicNoiseGateDb) ? Math.Clamp(MicNoiseGateDb, -70f, -10f) : -44f;
        GameVolumePercent = Math.Clamp(GameVolumePercent, 0, 200);
        MicVolumePercent = Math.Clamp(MicVolumePercent, 0, 200);
        if (MicrophoneChannel is < 0 or > 32) MicrophoneChannel = 0;
        EditorVolumePercent = Math.Clamp(EditorVolumePercent, 0, 150);
        AttachmentSizeMb = Math.Clamp(AttachmentSizeMb, 2, 2048);
        NotificationDurationSeconds = double.IsFinite(NotificationDurationSeconds)
            ? Math.Clamp(NotificationDurationSeconds, 0.5, 30) : 3.5;
        SidebarWidth = double.IsFinite(SidebarWidth) ? Math.Clamp(SidebarWidth, 120, 600) : 236;
        UiScale = !double.IsFinite(UiScale) || UiScale == 0 ? 0 : Math.Clamp(UiScale, 0.75, 2.0);

        if (!Enum.IsDefined(Codec)) Codec = VideoCodec.H264;
        if (!Enum.IsDefined(BitrateMode)) BitrateMode = BitrateMode.Quality;
        if (!Enum.IsDefined(BitDepth)) BitDepth = VideoBitDepth.Auto;
        if (!Enum.IsDefined(TrackMode)) TrackMode = AudioTrackMode.Mixed;
        TrackMode = Audio.CompatibleMode;
        if (!Enum.IsDefined(NotificationPosition)) NotificationPosition = NotificationPosition.BottomRight;
        if (!Enum.IsDefined(Theme) || Theme == AppTheme.Deep) Theme = AppTheme.Dark;
        if (!Enum.IsDefined(Language)) Language = AppLanguage.System;
        // «Капля» убрана в 2.0: у кого она была выбрана, играет «Мягкий»
        if (!Enum.IsDefined(SaveSound) || SaveSound == SaveSound.Drop) SaveSound = SaveSound.Soft;

        HotkeySaveReplay ??= "";
        HotkeySaveLast30 ??= "";
        HotkeyToggleInstantReplay ??= "";
        HotkeyStartRecording ??= "";
        HotkeyStopRecording ??= "";
        HotkeyScreenshot ??= "";
        HotkeyScreenshotRegion ??= "";
        HotkeyOpenFolder ??= "";

        ConfiguredSaveRootPath = ValidDirectoryOrDefault(ConfiguredSaveRootPath,
            Environment.SpecialFolder.MyVideos, "Aura");
        ScreenshotFolder = ValidDirectoryOrDefault(ScreenshotFolder,
            Environment.SpecialFolder.MyPictures, "Aura");
        FileNameTemplate = string.IsNullOrWhiteSpace(FileNameTemplate)
            ? FileNamingFallback
            : FileNameTemplate.Trim();
    }

    private const string FileNamingFallback = "{game} {date} - {time}";

    private static string ValidDirectoryOrDefault(
        string? value, Environment.SpecialFolder specialFolder, string child)
    {
        string fallback = Path.Combine(Environment.GetFolderPath(specialFolder), child);
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        try { return Path.GetFullPath(value.Trim()); }
        catch { return fallback; }
    }
}
