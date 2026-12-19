using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Aura.Core.Encoding;
using Aura.Core.Logging;
using Aura.Core.Settings;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Проверка в --dev: кодировщик Aura (тот же выбор NVENC или MFT, пул, пейсер) в
/// реальном времени получает сначала <c>warmup</c> секунд статичного кадра, как
/// рабочий стол перед игрой, а потом кадры из видеофайла (ffmpeg, 60 с с 60-й
/// секунды). Пишет в лог битрейт по 10 секунд и память процесса.
///
/// ЗАЧЕМ. Обычный VBR NVENC после минут статичного рабочего стола тратил на игре
/// вдвое больше заданного. Стенд rc_probe проверяет прослойку отдельно, а здесь
/// тот же сценарий проходит от текстуры NV12/P010 до выхода, без захвата.
/// </summary>
internal static class EncodeFileSelfTest
{
    public static int RunCommand(string[] args)
    {
        try
        {
            Log.Init(fileSuffix: "-encode-test");
            var input = EncodeFileInput.Parse(args);
            if (!File.Exists(input.Path)) throw new FileNotFoundException("Не найден файл проверки.", input.Path);
            string? custom = Environment.GetEnvironmentVariable("AURA_SELFTEST_FFMPEG");
            string? ffmpeg = string.IsNullOrWhiteSpace(custom) ? Tools.Ffmpeg.Find(null, null)
                : Tools.ExecutableTrust.RequireProtected(custom);
            if (ffmpeg is null || !Tools.Ffmpeg.SupportsRawVideoOutput(ffmpeg))
                throw new NotSupportedException("Для проверки укажите AURA_SELFTEST_FFMPEG с полным ffmpeg.exe (rawvideo) в защищённой папке.");
            if (args.Contains("--force-mft")) VideoEncoder.DirectNvencDisabled = true;
            if (args.Contains("--nvenc-host")) Environment.SetEnvironmentVariable("AURA_NVENC_HOST", "1");
            Vortice.MediaFoundation.MediaFactory.MFStartup();
            try { Task.Run(() => Run(input, ffmpeg)).GetAwaiter().GetResult(); }
            finally { Vortice.MediaFoundation.MediaFactory.MFShutdown(); }
            return 0;
        }
        catch (Exception ex) { Log.Error("SelfTest", ex); return 1; }
        finally { Log.Shutdown(); }
    }

    private static void Run(EncodeFileInput input, string ffmpegPath)
    {
        var (file, warmupSeconds, mbps, mode, height) = input;
        const int fps = EncodeFileInput.Fps;
        int width = height * 16 / 9;
        D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            [Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0],
            out ID3D11Device? device, out _, out ID3D11DeviceContext? context).CheckError();
        using var ownedDevice = device;
        using var ownedContext = context;
        using (var mt = device!.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);

        // Удерживаем файл только для чтения, пока FFmpeg читает тот же клип.
        using var source = input.Report is not null ? File.OpenRead(file) : null;
        string? hash = source is null ? null : Convert.ToHexString(SHA256.HashData(source));
        using var encoder = new VideoEncoder { BitrateMode = mode };
        string? failure = null;
        encoder.Failed += message => Interlocked.CompareExchange(ref failure, message, null);
        encoder.Initialize(device, width, height, fps, mbps * 1_000_000L, input.Codec, input.PreferTenBit);
        bool tenBit = encoder.TenBit;
        var opened = encoder.SessionInfo ?? throw new InvalidOperationException("Нет параметров открытой сессии.");
        Log.Info("SelfTest", $"Файловый вход, {opened.Details}");

        var desc = new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = tenBit ? Format.P010 : Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        };
        using var texture = device.CreateTexture2D(desc);
        int bpp = tenBit ? 2 : 1;
        var frame = new byte[width * height * bpp * 3 / 2];
        Array.Fill(frame, (byte)0x80);

        using var timer = new Interop.PreciseTimer();
        long baseQpc = 0, lastSubmit = 0, motionStart = long.MaxValue;
        long firstMotionUtc = 0;
        var window = new EncodeFileWindow();
        var read = new LatencyStats();
        var upload = new LatencyStats();
        var lateness = new LatencyStats();
        var inputGaps = new LatencyStats();
        int missedDeadlines = 0;
        long submitted = 0, duplicates = 0, dropped = 0, late = 0, noSlot = 0;
        long candidates = 0, skipped = 0, blocked = 0;
        NvencStats.Snapshot nvencStart = default;

        using var recorder = input.Clip is null ? null : new EncodeFileRecording(input.Clip,
            input.Codec, width, height, fps, encoder.TryGetSequenceHeader);
        encoder.FrameEncoded += f =>
        {
            recorder?.OnFrame(f);
            long start = Interlocked.Read(ref motionStart);
            if (start != long.MaxValue) window.Add(f, start);
        };

        void BeginMotion()
        {
            // Измерения задержек привязаны к моменту вызова. Крайние вызовы
            // могут обслуживать хвост разгона или закрытие. Пакеты фильтруем по PTS.
            encoder.TakeSubmitLatency();
            encoder.TakeEncodeLatency();
            encoder.TakeQueuePerformance();
            encoder.TakeQueueMinute();
            encoder.TakeNvencCallTimes();
            encoder.TakeFreezeMinute();
            nvencStart = NvencStats.Take();
            submitted = Interlocked.Read(ref encoder.FramesSubmitted);
            duplicates = Interlocked.Read(ref encoder.FramesDuplicated);
            dropped = Interlocked.Read(ref encoder.FramesDroppedRealQueue);
            late = Interlocked.Read(ref encoder.FramesDroppedLate);
            noSlot = Interlocked.Read(ref encoder.FramesDroppedNoSlot);
            candidates = Interlocked.Read(ref encoder.PullCandidatesWindow);
            skipped = Interlocked.Read(ref encoder.PullSkippedWindow);
            blocked = Interlocked.Read(ref encoder.PacerBlocked);
            Interlocked.Exchange(ref encoder.PullMaxSlotAgeTicks, 0);
        }

        void Submit(int index, bool motion)
        {
            if (motion && index == 0) BeginMotion();
            if (index == 0) baseQpc = Stopwatch.GetTimestamp();
            long target = baseQpc + index * Stopwatch.Frequency / fps;
            long wait = target - Stopwatch.GetTimestamp();
            if (wait > 0) timer.Wait((long)(wait * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)));
            long beforeUpload = Stopwatch.GetTimestamp();
            unsafe
            {
                fixed (byte* p = frame)
                    lock (device) context!.UpdateSubresource(texture, 0, null, (IntPtr)p, (uint)(width * bpp), 0);
            }
            long now = Stopwatch.GetTimestamp();
            long ticks = (long)(now * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency));
            if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException(error);
            if (motion)
            {
                if (index == 0)
                {
                    firstMotionUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Interlocked.Exchange(ref motionStart, ticks);
                }
                else inputGaps.Add((ticks - lastSubmit) / 10_000.0);
                upload.Add(Stopwatch.GetElapsedTime(beforeUpload, now).TotalMilliseconds);
                double delay = Math.Max(0, Stopwatch.GetElapsedTime(target, now).TotalMilliseconds);
                lateness.Add(delay);
                if (delay >= 1000.0 / fps) missedDeadlines++;
            }
            lastSubmit = ticks;
            encoder.SubmitFrame(texture, ticks, context!);
        }

        for (int i = 0; i < warmupSeconds * fps; i++) Submit(i, motion: false);
        Log.Info("SelfTest", $"Подано статичных кадров {warmupSeconds * fps}");

        var psi = new ProcessStartInfo(Tools.ExecutableTrust.RequireProtected(ffmpegPath))
        {
            WorkingDirectory = Path.GetDirectoryName(ffmpegPath),
            Environment = { ["PATH"] = Path.GetDirectoryName(ffmpegPath) + Path.PathSeparator + Environment.SystemDirectory },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string arg in EncodeFileInput.Arguments(file, width, height, tenBit)) psi.ArgumentList.Add(arg);
        using var ffmpeg = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить ffmpeg.");
        void StopDecoder()
        {
            try { if (!ffmpeg.HasExited) ffmpeg.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
        int frames = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var stop = timeout.Token.Register(StopDecoder);
        try
        {
            // stderr нужно вычитывать параллельно с кадрами, даже при ошибке декодера.
            ffmpeg.ErrorDataReceived += (_, a) => { if (a.Data is not null) Log.Warn("SelfTest", $"ffmpeg: {a.Data}"); };
            ffmpeg.BeginErrorReadLine();
            // Вычитываем следующий кадр до его срока, а не после ожидания.
            // Опоздавший декодер виден отдельно от времени кодирования на GPU.
            while (true)
            {
                long beforeRead = Stopwatch.GetTimestamp();
                if (!EncodeFileInput.ReadFrame(ffmpeg.StandardOutput.BaseStream, frame)) break;
                if (frames > 0) read.Add(Stopwatch.GetElapsedTime(beforeRead).TotalMilliseconds);
                Submit(frames, motion: true);
                if (++frames % (fps * 10) == 0) Log.Info("SelfTest", $"подано {frames} кадров при 60 Гц");
            }
            if (!ffmpeg.WaitForExit(5000) || timeout.IsCancellationRequested)
                throw new TimeoutException("ffmpeg не завершился вовремя.");
        }
        finally { StopDecoder(); }

        if (frames > 0) encoder.WaitForOutputThrough(lastSubmit);
        // Пейсер дублирует кадры через контекст. Сначала завершаем его и дочитываем выход.
        encoder.Dispose();
        if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException(error);
        if (encoder.ResourcesAbandoned)
            throw new InvalidOperationException("Кодировщик не закрыл сессию. Проверка прервана.");
        var output = window.Finish();
        EncodeFileInput.Validate(ffmpeg.ExitCode, frames, output.Bytes);
        recorder?.Complete();

        var queue = encoder.TakeQueueMinute();
        var freezes = encoder.TakeFreezeMinute();
        var counts = new
        {
            Fresh = encoder.FramesSubmitted - submitted,
            Repeated = encoder.FramesDuplicated - duplicates,
            Dropped = encoder.FramesDroppedRealQueue - dropped,
            Late = encoder.FramesDroppedLate - late,
            NoSlot = encoder.FramesDroppedNoSlot - noSlot,
            // Слоты, которые не удалось закрыть, не равны числу входных кадров.
            // Включая хвост после последней подачи. Содержимое проверяется по меткам MP4.
            PullCandidates = encoder.PullCandidatesWindow - candidates,
            PullSkipped = encoder.PullSkippedWindow - skipped,
            PacerBlocked = encoder.PacerBlocked - blocked,
            MaxSelectedAgeMs = encoder.PullMaxSlotAgeTicks / 10_000.0,
            freezes.Over50, freezes.Over100, freezes.Over250, freezes.LongestMs
        };
        string buckets = string.Join(" ", output.MbpsPerTenSeconds.Select(v => v.ToString("F1")));
        Log.Info("SelfTest", $"Подача {frames}, за 60 с по PTS пакетов {output.Packets}, пустых слотов {output.MissingSlots}, " +
                             $"добавлено повторов {counts.Repeated}, потерь {counts.Dropped}, опозданий {counts.Late}, " +
                             $"вход отстал на кадр {missedDeadlines} раз. Битрейт {output.Mbps:F1} Мбит/с, по 10 с {buckets}");
        if (input.Report is null) return;

        var report = new
        {
            EncodeFileInput.Schema, SourceSha256 = hash, Source = "file", SeekSeconds = 60, DurationSeconds = 60,
            input.Warmup, RequestedBits = input.PreferTenBit ? 10 : 8, RecordMp4 = input.Clip is not null,
            Opened = opened, Final = encoder.SessionInfo, encoder.EncoderName, encoder.PullPacingEnabled,
            Feed = new
            {
                Frames = frames, StartUnixMs = firstMotionUtc, SpanMs = (lastSubmit - motionStart) / 10_000.0,
                timer.IsHighResolution, Read = read.Take(), Upload = upload.Take(),
                Gap = inputGaps.Take(), Lateness = lateness.Take(), MissedDeadlines = missedDeadlines
            },
            Output = output, Counts = counts,
            Queue = new { queue.MaxDepth, queue.MaxAgeMs, Wait = encoder.TakeQueuePerformance().Wait },
            Submit = encoder.TakeSubmitLatency(), ToOutput = encoder.TakeEncodeLatency(),
            Calls = encoder.TakeNvencCallTimes(), NvencCounters = NvencStats.Take().Since(nvencStart),
            SessionMaxInFlight = encoder.MaxInFlight
        };
        using var fileOut = new FileStream(input.Report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(fileOut, report, new JsonSerializerOptions { WriteIndented = true });
    }
}
