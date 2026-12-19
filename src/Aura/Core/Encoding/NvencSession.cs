using System.Runtime.InteropServices;
using Aura.Core.Logging;
using Aura.Core.Settings;

namespace Aura.Core.Encoding;

/// <summary>Сессия NVENC: в процессе Aura (<see cref="NvencSession"/>) или в хосте (<see cref="RemoteNvencSession"/>).</summary>
internal interface INvencSession : IDisposable
{
    NvencSession.Applied Settings { get; }
    int PendingCount { get; }
    (ArraySegment<byte> Data, long Pts, int PictureType)? TryGet(uint timeoutMs);
    int Reconfigure(int multipass, bool spatialAq);
    byte[]? SequenceHeader();
    string Trace();
    void EndOfStream();
    string Describe();
    /// <summary>Управление битрейтом, в принятой конфигурации при запуске.</summary>
    string RcInfo();
    bool LastSkipFatal { get; }
    string LastSkipReason { get; }
    bool ReleaseFailed { get; }
}

/// <summary>
/// Прямое кодирование через NVENC (прослойка Aura.Media64.dll, см.
/// src/native/Aura.Media).
///
/// ЗАЧЕМ МИМО MEDIA FOUNDATION. MFT от NVIDIA открывает лишь часть возможностей
/// NVENC: в логах он годами отвечал «не поддерживаю» на B-кадры, а адаптивного
/// квантования и просмотра вперёд в ICodecAPI нет вовсе. Именно это и отличает
/// картинку ShadowPlay: при том же битрейте NVENC с просмотром вперёд, адаптивным
/// квантованием (пространственным и временным) и B-кадрами тратит биты туда, где их
/// видно, — на движение и детали, а не на ровное небо. Разница видна на траве,
/// дыме и резких поворотах камеры.
///
/// Всё, чего конкретная видеокарта не умеет, прослойка выключает сама (по
/// NvEncGetEncodeCaps), а если сессия не открылась вовсе — энкодер уходит на MFT.
/// </summary>
internal sealed partial class NvencSession : INvencSession
{
    private const string Dll = "Aura.Media64.dll";

    [StructLayout(LayoutKind.Sequential)]
    public struct Config
    {
        public int Codec, Width, Height, Fps;
        public int Bitrate, MaxBitrate, VbvBuffer;
        public int TenBit, GopLength, Preset, Lookahead, BFrames;
        public int SpatialAq, TemporalAq, AqStrength, Multipass, BufferCount;
        /// <summary>0 — CBR, 1 — постоянное качество (CQ) с потолком MaxBitrate.</summary>
        public int RateMode;
        /// <summary>Для CQ: уровень × 256.</summary>
        public int TargetQuality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Applied
    {
        public int BFrames, Lookahead, TemporalAq, SpatialAq, Multipass, BufferCount, BFrameRef, TenBit;
    }

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_create")]
    private static unsafe partial int Create(IntPtr device, in Config config, out Applied applied,
                                             out IntPtr session, byte* error, int errorCapacity);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_free_slots")]
    private static partial int FreeSlots(IntPtr session);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_encode")]
    private static partial int EncodeNative(IntPtr session, IntPtr texture, long pts, int forceIdr);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_encode_timed")]
    private static partial int EncodeTimed(IntPtr session, IntPtr texture, long pts, int forceIdr,
                                           out long mapTicks, out long pictureTicks);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_end")]
    private static partial void End(IntPtr session);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_get")]
    private static partial int Get(IntPtr session, uint timeoutMs, out IntPtr data, out int size,
                                   out long pts, out int pictureType);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_sequence_header")]
    private static unsafe partial int SequenceHeaderNative(IntPtr session, byte* buffer, int capacity, out int size);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_destroy")]
    private static partial void Destroy(IntPtr session);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_reconfigure")]
    private static partial int ReconfigureNative(IntPtr session, int multipass, int spatialAq);

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_rc_info")]
    private static unsafe partial int RcInfoNative(IntPtr session, byte* buffer, int capacity);

    /// <summary>Принятая при запуске конфигурация RC из прослойки, без чтения настроек обратно из драйвера.</summary>
    public unsafe string RcInfo()
    {
        if (_session == IntPtr.Zero) return "";
        var buffer = new byte[1024];
        int n;
        try { fixed (byte* p = buffer) n = RcInfoNative(_session, p, buffer.Length); }
        catch (EntryPointNotFoundException) { return ""; }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, Math.Clamp(n, 0, buffer.Length));
    }

    [LibraryImport(Dll, EntryPoint = "aura_nvenc_trace")]
    private static unsafe partial int TraceNative(IntPtr session, byte* buffer, int capacity);

    /// <summary>NV_ENC_PIC_TYPE: P, B, I, IDR…</summary>
    public const int PictureIdr = 3;
    public const int PictureI = 2;
    /// <summary>Не тип NVENC: выход пропущен, данных нет.</summary>
    public const int SkippedPicture = -1;

    // Diagnostics can read the shim from another thread; keep its memory alive
    // through TraceNative without taking a lock held by a driver call.
    private readonly object _traceLifetime = new();
    private IntPtr _session;
    private byte[] _output = new byte[1 << 20];

    public Applied Settings { get; }

    private NvencSession(IntPtr session, Applied applied)
    {
        _session = session;
        Settings = applied;
    }

    /// <summary>Есть ли смысл пробовать NVENC: видеокарта NVIDIA и прослойка на месте.</summary>
    /// <remarks>
    /// AURA_NO_NVENC=1 — сразу MFT. Если прямой NVENC всё же
    /// встанет, сторож движка переключит программу на MFT до её перезапуска
    /// (<see cref="VideoEncoder.DirectNvencDisabled"/>).
    /// </remarks>
    public static bool Available(string adapterDescription) =>
        adapterDescription.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) &&
        Environment.GetEnvironmentVariable("AURA_NO_NVENC") != "1" &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, Dll));

    /// <summary>Порог по фактическому потоку пикселей, а не по размеру монитора.</summary>
    public static bool UsesExtras(int width, int height, int fps) =>
        (double)width * height * fps < 2560.0 * 1440 * 60 * 0.95;

    public static Config ConfigFor(VideoCodec codec, int width, int height, int fps, long bitrateBps, bool tenBit,
                                   BitrateMode mode = BitrateMode.Quality, Func<string, string?>? environment = null)
    {
        double pixelRate = (double)width * height * fps;           // пикселей в секунду
        // 1440p60 и больше: рядом с RE4 на P5 NVENC давал провалы отправки до 2,4 с (8 ноября 2026)
        // На самой границе (например, 2432×1440@60) раньше получались
        // маленький пул и калибровка без доп. проходов, но P5 с AQ.
        bool extras = UsesExtras(width, height, fps);
        bool heavy = !extras;
        // B-кадры и второй проход — только ниже 1440p60. На 2560×1440@60 рядом с
        // CS2 NVENC с ними не успевал: отправка кадра в среднем 5–11 мс, пики до
        // 350 мс, и за полчаса игры 51 провал записи до 33–60 кадров. Без них в
        // том же разрешении 27.09 за 8 часов не было ни одного.
        bool veryHeavy = pixelRate > 3840.0 * 2160 * 60 * 1.05;    // больше 4K60
        var rate = RateControlPolicy.For(mode, codec, width, height, fps, bitrateBps, extras);

        return WithOverrides(new Config
        {
            Codec = codec switch { VideoCodec.HEVC => 1, VideoCodec.AV1 => 2, _ => 0 },
            Width = width,
            Height = height,
            Fps = fps,
            Bitrate = (int)Math.Min(bitrateBps, int.MaxValue),
            // Режим и потолок — RateControlPolicy: «качество» (CQ, потолок и VBV
            // два заданных битрейта) или CBR (буфер на секунду заданного битрейта)
            MaxBitrate = (int)Math.Min(rate.MaxBitrate, int.MaxValue),
            VbvBuffer = (int)Math.Min(rate.VbvBuffer, int.MaxValue),
            RateMode = rate.ConstantQuality ? 1 : 0,
            TargetQuality = (int)Math.Round(rate.TargetQuality * 256),
            TenBit = tenBit ? 1 : 0,
            GopLength = fps * 2,
            Preset = veryHeavy ? 3 : heavy ? 4 : 5,
            // Просмотр вперёд пока выключен. Зависания, которые на него списывали,
            // оказались повторной блокировкой выхода в прослойке (см. aura_nvenc_get);
            // после её исправления просмотр вперёд 16 с B-кадрами прошёл 10 минут без
            // единого эпизода. Включим по умолчанию после проверки в настоящей игре;
            // до тех пор — AURA_NVENC_LOOKAHEAD. Временной AQ отдельно выключен в Aura.
            Lookahead = 0,
            // Второй проход может снизить пропускную способность. На тяжёлых
            // потоках штатно отключены и он, и переупорядочивание B-кадров.
            // Переменные AURA_NVENC_BFRAMES / AURA_NVENC_MULTIPASS для проверок.
            BFrames = extras ? 2 : 0,
            // На 1440p60 и тяжелее без AQ: его возврат регулятором нагрузки совпадал с провалами
            // отправки до 2,4 с под RE4. С выключенными AQ и вторым проходом у регулятора одна
            // ступень, и энкодер на ходу не перенастраивается (8 ноября 2026).
            SpatialAq = heavy ? 0 : 1,
            TemporalAq = 0,
            AqStrength = 8,
            Multipass = extras ? 1 : 0,
            // Запас кадров в полёте, как у OBS (buf_count ~12): с четырьмя одна задержка
            // видеокарты под игрой сразу останавливала подачу новых кадров
            BufferCount = 8,
        }, environment ?? Environment.GetEnvironmentVariable);
    }

    /// <summary>Переопределения для проверочных прогонов: AURA_NVENC_LOOKAHEAD, _BFRAMES, _MULTIPASS.</summary>
    private static Config WithOverrides(Config c, Func<string, string?> environment)
    {
        int? Env(string name) => int.TryParse(environment(name), out int v) ? v : null;
        // Отрицательная глубина превращалась в 65535 в uint16_t прослойки.
        if (Env("AURA_NVENC_LOOKAHEAD") is int lookahead and >= 0)
        {
            c.Lookahead = lookahead;
            if (lookahead == 0) c.TemporalAq = 0;
        }
        if (Env("AURA_NVENC_BFRAMES") is int bFrames and >= 0) c.BFrames = bFrames;
        if (Env("AURA_NVENC_MULTIPASS") is int multipass and >= 0 and <= 2) c.Multipass = multipass;
        return c;
    }

    public static unsafe NvencSession? TryCreate(IntPtr device, Config config, out string error)
    {
        var buffer = new byte[512];
        int ok;
        IntPtr session;
        Applied applied;
        try
        {
            fixed (byte* p = buffer)
                ok = Create(device, config, out applied, out session, p, buffer.Length);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            error = $"прослойка NVENC не загрузилась: {ex.Message}";
            return null;
        }

        if (ok == 0)
        {
            error = System.Text.Encoding.UTF8.GetString(buffer, 0, Math.Max(0, Array.IndexOf(buffer, (byte)0)));
            return null;
        }
        error = "";
        return new NvencSession(session, applied);
    }

    // Обновляется потоком выдачи без контекстного замка D3D11. Watchdog
    // различает зависший вызов Get и отсутствие новых попыток чтения.
    private long _lastPoll, _lastReturn, _timeouts;
    private int _pollThread, _pollResult;

    public int FreeSlotCount => _session == IntPtr.Zero ? 0 : FreeSlots(_session);

    /// <summary>Сколько кадров отправлено и ещё не забрано.</summary>
    public int PendingCount => _session == IntPtr.Zero ? 0 : Settings.BufferCount - FreeSlots(_session);

    /// <summary>Состояние сессии и последние вызовы NVENC (из трассировки прослойки).</summary>
    public unsafe string Trace()
    {
        lock (_traceLifetime)
        {
            var session = _session;
            if (session == IntPtr.Zero) return "сессия закрыта";
            var buffer = new byte[8192];
            int n;
            fixed (byte* p = buffer) n = TraceNative(session, p, buffer.Length);
            long now = Environment.TickCount64;
            long poll = Interlocked.Read(ref _lastPoll), returned = Interlocked.Read(ref _lastReturn);
            string Age(long tick) => tick == 0 ? "нет" : $"{now - tick} мс назад";
            return $"Get: поток CLR {Volatile.Read(ref _pollThread)}, вход {Age(poll)}, выход {Age(returned)}, " +
                $"код {Volatile.Read(ref _pollResult)}, подряд без данных {Interlocked.Read(ref _timeouts)}\n" +
                System.Text.Encoding.UTF8.GetString(buffer, 0, Math.Clamp(n, 0, buffer.Length)).TrimEnd();
        }
    }

    /// <summary>
    /// Отправить кадр. 1 — принят, 2 — принят с NV_ENC_ERR_NEED_MORE_INPUT (это не
    /// ошибка, выход придёт позже), 0 — нет свободного выходного буфера, иначе минус
    /// код NVENCSTATUS (-1000 — текстуру не удалось зарегистрировать).
    /// </summary>
    private bool _hasTimings = true;

    public int Encode(IntPtr texture, long pts, bool forceIdr, out long mapTicks, out long pictureTicks)
    {
        if (_hasTimings)
        {
            try { return EncodeTimed(_session, texture, pts, forceIdr ? 1 : 0, out mapTicks, out pictureTicks); }
            catch (EntryPointNotFoundException) { _hasTimings = false; }
        }
        mapTicks = pictureTicks = -1;
        return EncodeNative(_session, texture, pts, forceIdr ? 1 : 0);
    }

    /// <summary>
    /// Второй проход (0 нет, 1 в четверть разрешения, 2 полный) и пространственный AQ
    /// на ходу, без новой сессии и без ключевого кадра. Звать с потока отправки кадров.
    /// 0 — применено, иначе минус NVENCSTATUS.
    /// </summary>
    public int Reconfigure(int multipass, bool spatialAq)
    {
        try { return _session == IntPtr.Zero ? -1 : ReconfigureNative(_session, multipass, spatialAq ? 1 : 0); }
        catch (EntryPointNotFoundException) { return -1; }   // старая прослойка
    }

    // NVENCSTATUS из nvEncodeAPI.h (порядковые значения перечисления)
    public const int StatusLockBusy = 13;
    public const int StatusNeedMoreInput = 17;
    public const int StatusEncoderBusy = 18;
    // Ошибка прослойки, включая отказ Unmap после временного ENCODER_BUSY.
    public const int StatusUnmapFailed = 1001;

    /// <summary>Encode: кадр принят, но NVENC ждёт ещё входов (NEED_MORE_INPUT).</summary>
    public const int AcceptedNeedMoreInput = 2;

    /// <summary>
    /// Временное состояние, сессия цела. ENCODER_BUSY по nvEncodeAPI.h 12.1: «HW
    /// encoder is busy… call NvEncEncodePicture() again after few milliseconds» —
    /// VideoEncoder повторяет тот же кадр несколько раз и пропускает его, только
    /// если NVENC так и не освободился. LOCK_BUSY бывает лишь при неблокирующей
    /// блокировке выхода (doNotWait), прослойка блокирует с ожиданием. Всё остальное —
    /// неверный вызов, нехватка памяти, пропавшее устройство, общий сбой — считается
    /// поломкой сессии: пропускать кадры дальше бессмысленно, нужен MFT.
    /// </summary>
    public static bool IsTransient(int status) => status is StatusEncoderBusy or StatusLockBusy;

    public static string StatusName(int status) => status switch
    {
        0 => "SUCCESS", 1 => "NO_ENCODE_DEVICE", 2 => "UNSUPPORTED_DEVICE", 3 => "INVALID_ENCODERDEVICE",
        4 => "INVALID_DEVICE", 5 => "DEVICE_NOT_EXIST", 6 => "INVALID_PTR", 7 => "INVALID_EVENT",
        8 => "INVALID_PARAM", 9 => "INVALID_CALL", 10 => "OUT_OF_MEMORY", 11 => "ENCODER_NOT_INITIALIZED",
        12 => "UNSUPPORTED_PARAM", 13 => "LOCK_BUSY", 14 => "NOT_ENOUGH_BUFFER", 15 => "INVALID_VERSION",
        16 => "MAP_FAILED", 17 => "NEED_MORE_INPUT", 18 => "ENCODER_BUSY", 19 => "EVENT_NOT_REGISTERD",
        20 => "GENERIC", 21 => "INCOMPATIBLE_CLIENT_KEY", 22 => "UNIMPLEMENTED", 23 => "RESOURCE_REGISTER_FAILED",
        24 => "RESOURCE_NOT_REGISTERED", 25 => "RESOURCE_NOT_MAPPED", 26 => "NEED_MORE_OUTPUT",
        1000 => "регистрация текстуры не удалась",
        StatusUnmapFailed => "nvEncUnmapInputResource не отпустил вход",
        _ => status.ToString()
    };

    /// <summary>
    /// Последний пропущенный выход был поломкой сессии, а не временным состоянием
    /// (см. <see cref="IsTransient"/>). Читается сразу после TryGet в том же потоке.
    /// </summary>
    public bool LastSkipFatal { get; private set; }

    /// <summary>Причина последнего пропуска — для лога.</summary>
    public string LastSkipReason { get; private set; } = "";

    public void EndOfStream()
    {
        if (_session != IntPtr.Zero) End(_session);
    }

    /// <summary>
    /// Следующий выход. null — ещё не готов (или отправленных кадров нет). Данные
    /// действительны до следующего вызова. Прослойка блокирует каждый выход ровно
    /// один раз и копирует его в свой буфер: повторная блокировка того же выхода
    /// вешала драйвер на крупных ключевых кадрах (см. aura_nvenc_get).
    /// </summary>
    /// <summary>NVENC не отпустил буфер выхода или вход (см. журнал вызовов): сессия непригодна.</summary>
    public bool ReleaseFailed { get; private set; }

    public (ArraySegment<byte> Data, long Pts, int PictureType)? TryGet(uint timeoutMs)
    {
        Volatile.Write(ref _pollThread, Environment.CurrentManagedThreadId);
        Interlocked.Exchange(ref _lastPoll, Environment.TickCount64);
        int result = Get(_session, timeoutMs, out IntPtr data, out int size, out long pts, out int type);
        Volatile.Write(ref _pollResult, result);
        Interlocked.Exchange(ref _lastReturn, Environment.TickCount64);
        if (result == 0) Interlocked.Increment(ref _timeouts);
        else Interlocked.Exchange(ref _timeouts, 0);
        if (result == 2)
        {
            // Кадр цел, но NVENC не отпустил буфер выхода или вход: слот больше
            // нельзя переиспользовать, сессию надо пересоздать
            ReleaseFailed = true;
            result = 1;
        }
        if (result == 1)
        {
            if (_output.Length < size) _output = new byte[Math.Max(size, _output.Length * 2)];
            Marshal.Copy(data, _output, 0, size);
            return (new ArraySegment<byte>(_output, 0, size), pts, type);
        }
        if (result == 0 || result == -2) return null;
        // Выход пропущен (нет памяти под кадр или ошибка блокировки). Прослойка уже
        // сняла отображение входа и перешла к следующему; вызывающему нужно снять
        // метку времени этого кадра и решить, жива ли сессия.
        if (result == -1)
        {
            LastSkipFatal = true;
            LastSkipReason = "кадр не поместился в память";
        }
        else
        {
            int status = -(result + 3);
            LastSkipFatal = !IsTransient(status);
            LastSkipReason = status == StatusUnmapFailed ? StatusName(status) : $"nvEncLockBitstream → {StatusName(status)}";
        }
        return (default, pts, SkippedPicture);
    }

    public unsafe byte[]? SequenceHeader()
    {
        var buffer = new byte[4096];
        fixed (byte* p = buffer)
            if (SequenceHeaderNative(_session, p, buffer.Length, out int size) == 1 && size > 0)
                return buffer[..size];
        return null;
    }

    public void Dispose()
    {
        IntPtr session;
        lock (_traceLifetime)
            session = Interlocked.Exchange(ref _session, IntPtr.Zero);
        if (session != IntPtr.Zero) Destroy(session);
    }

    public string Describe() =>
        $"B-кадров {Settings.BFrames}{(Settings.BFrameRef == 1 ? " (опорные)" : "")}, " +
        $"просмотр вперёд {Settings.Lookahead}, AQ {(Settings.SpatialAq == 1 ? "пространственный" : "нет")}" +
        $"{(Settings.TemporalAq == 1 ? " + временной" : "")}, " +
        $"проходов {(Settings.Multipass == 0 ? "1" : Settings.Multipass == 1 ? "2 (¼ разрешения)" : "2")}, " +
        $"буферов {Settings.BufferCount}{(Settings.TenBit == 1 ? ", 10 бит" : "")}";
}
