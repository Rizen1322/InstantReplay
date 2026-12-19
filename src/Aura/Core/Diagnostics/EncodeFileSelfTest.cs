using System.Diagnostics;
using Aura.Core.Encoding;
using Aura.Core.Logging;
using Aura.Core.Settings;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Aura.Core.Diagnostics;

/// <summary>
/// Проверка в --dev: настоящий кодировщик Aura (хост NVENC, общий пул, пейсер) в
/// реальном времени получает сначала <c>warmup</c> секунд статичного кадра, как
/// рабочий стол перед игрой, а потом кадры из видеофайла (ffmpeg, 60 с с 60-й
/// секунды). Пишет в лог битрейт по 10 секунд и память процесса.
///
/// ЗАЧЕМ. Обычный VBR NVENC после минут статичного рабочего стола тратил на игре
/// вдвое больше заданного. Стенд rc_probe проверяет прослойку отдельно, а здесь
/// тот же сценарий проходит весь путь кадра в Aura.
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

        using var encoder = new VideoEncoder { BitrateMode = mode };
        string? failure = null;
        encoder.Failed += message => Interlocked.CompareExchange(ref failure, message, null);
        long encodedBytes = 0, gameBytes = 0, gameStart = long.MaxValue, lastSubmit = 0;
        var perTen = new Dictionary<long, long>();
        long baseTicks = -1;
        encoder.FrameEncoded += f =>
        {
            Interlocked.Add(ref encodedBytes, f.Length);
            if (f.PtsTicks >= Interlocked.Read(ref gameStart)) Interlocked.Add(ref gameBytes, f.Length);
            if (baseTicks < 0) baseTicks = f.PtsTicks;
            long bucket = (f.PtsTicks - baseTicks) / 100_000_000;   // 10 с
            lock (perTen) perTen[bucket] = perTen.GetValueOrDefault(bucket) + f.Length;
        };
        encoder.Initialize(device, width, height, fps, mbps * 1_000_000L, VideoCodec.HEVC, preferTenBit: true);
        bool tenBit = encoder.TenBit;
        Log.Info("SelfTest", $"кодировщик: {encoder.EncoderName}, {width}x{height}, {(tenBit ? "10" : "8")} бит, режим {mode}, {mbps} Мбит/с");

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

        long interval = Stopwatch.Frequency / fps;
        long next = Stopwatch.GetTimestamp();
        void Submit(bool firstGameFrame = false)
        {
            unsafe
            {
                fixed (byte* p = frame)
                    lock (device) context!.UpdateSubresource(texture, 0, null, (IntPtr)p, (uint)(width * bpp), 0);
            }
            long ticks = (long)(Stopwatch.GetTimestamp() * (10_000_000.0 / Stopwatch.Frequency));
            if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException(error);
            if (firstGameFrame)
            {
                Interlocked.Exchange(ref gameStart, ticks);
                next = Stopwatch.GetTimestamp();
            }
            lastSubmit = ticks;
            encoder.SubmitFrame(texture, ticks, context!);
            next += interval;
            long wait = next - Stopwatch.GetTimestamp();
            if (wait > 0) Thread.Sleep(TimeSpan.FromTicks(wait * 10_000_000 / Stopwatch.Frequency));
        }

        for (int i = 0; i < warmupSeconds * fps; i++) Submit();
        long warmBytes = Interlocked.Read(ref encodedBytes);
        Log.Info("SelfTest", $"статичный кадр {warmupSeconds} с: {warmBytes * 8.0 / Math.Max(1, warmupSeconds) / 1e6:F2} Мбит/с");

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
            while (EncodeFileInput.ReadFrame(ffmpeg.StandardOutput.BaseStream, frame))
            {
                Submit(firstGameFrame: frames == 0);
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
        EncodeFileInput.Validate(ffmpeg.ExitCode, frames, Interlocked.Read(ref gameBytes));
        Log.Info("SelfTest", $"кодировано {encoder.FramesEncoded}, дубли {encoder.FramesDuplicated}, " +
                             $"потери очереди {encoder.FramesDroppedRealQueue}, опоздания {encoder.FramesDroppedLate}");

        string buckets;
        lock (perTen) buckets = string.Join(" ", perTen.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value * 8 / 10 / 1_000_000}"));
        using var self = Process.GetCurrentProcess();
        Log.Info("SelfTest", $"кадры игры: {frames}, средний {gameBytes * 8.0 / Math.Max(1, frames / (double)fps) / 1e6:F1} Мбит/с; " +
                             $"по 10 с от начала: {buckets}; частная память Aura {self.PrivateMemorySize64 >> 20} МБ");
    }
}
