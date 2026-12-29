using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Aura.Core.Buffering;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Core.Storage;

internal static class MediaSetupCheck
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Set(ReplayEngine engine, string name, object value) =>
        typeof(ReplayEngine).GetField(name, Private)!.SetValue(engine, value);
    private static T Get<T>(ReplayEngine engine, string name) =>
        (T)typeof(ReplayEngine).GetField(name, Private)!.GetValue(engine)!;

    internal static void Run(string root)
    {
        ReconfigureCheck.Run();
        Metrics();
        FormatNegotiation();
        SurfaceLimits();
        GameHistory();
        var settings = new SettingsManager();
        settings.Current.SaveRootPath = root;
        settings.Current.GroupByGame = true;
        settings.Current.ReplayBufferOnDisk = false;
        settings.Current.CaptureGameAudio = settings.Current.CaptureMicrophone = false;
        using var storage = new StorageManager(settings);
        using var engine = new ReplayEngine(settings, storage);
        RecordingBoundary(engine);
        FormatChangeWindow(engine, settings.Current, root);
        InlineHeader(engine, VideoCodec.H264, true);
        InlineHeader(engine, VideoCodec.HEVC, true);
        InlineHeader(engine, VideoCodec.H264, false);
        InlineHeader(engine, VideoCodec.HEVC, false);
        Console.WriteLine("PASS: format negotiation, NV12/P010 memory limits, clip naming, output reset and inline SPS/PPS/VPS");
    }

    private static void Metrics()
    {
        var gpu = new Aura.Core.Capture.GpuInfo.Adapter("Capture GPU", 7);
        if (Aura.Core.Capture.GpuInfo.ForEncoder(gpu, true, null) != gpu ||
            Aura.Core.Capture.GpuInfo.ForEncoder(gpu, false, 7) != gpu ||
            Aura.Core.Capture.GpuInfo.ForEncoder(gpu, false, null) != null)
            throw new Exception("Unfiltered MFT must not inherit the capture GPU");
        var stream = new ActiveVideoStream(4, "GPU #2", 123, "Synthetic Windows encoder", false,
            VideoCodec.HEVC, false, "CBR", 1920, 1080, 60, null, 2, 11, 12, 19, 3, 42);
        var fallback = Aura.Views.SystemMetricsText.Video(stream);
        if (!fallback.Contains("HEVC") || !fallback.Contains("NV12") || fallback.Contains("P010") ||
            !fallback.Contains("CBR") || !fallback.Contains("MFT"))
            throw new Exception("HEVC 8-bit fallback rendered as a capability");
        var active = Aura.Views.SystemMetricsText.Video(stream with
        {
            Codec = VideoCodec.AV1, TenBit = true, DirectNvenc = true, EncoderHostPid = 5, RateControl = null
        });
        if (!active.Contains("AV1") || !active.Contains("P010") || active.Contains("CBR") ||
            !active.Contains("NVENC")) throw new Exception("Changed stream mode did not update");
        var reasons = Aura.Views.SystemMetricsText.PipelineDetails(stream, 0);
        if (!reasons.Contains("11") || !reasons.Contains("19") || !reasons.Contains("42") ||
            reasons.Contains("без потерь") || reasons.Contains("no drops"))
            throw new Exception("Zero queue drops hid late or deferred frames");
        var storage = new ReplayStorageUsage(true, true, 1048576, 2097152, 4096,
            TimeSpan.FromSeconds(61), 3, 4, 5, 6, TimeSpan.FromMilliseconds(100));
        string disk = Aura.Views.SystemMetricsText.Storage(storage);
        if ((!disk.Contains("диск") && !disk.Contains("disk")) || !disk.Contains("1:01") ||
            Aura.Views.SystemMetricsText.Storage(storage with { OnDisk = false }) == disk ||
            Aura.Views.SystemMetricsText.BufferDetails(storage with { Enabled = false }) != "")
            throw new Exception("Disk, memory and disabled replay storage must have distinct labels");
        Console.WriteLine("PASS: effective HEVC/AV1, host, rate control, separate loss counters and storage labels");
    }

    private static void FormatNegotiation()
    {
        const int badType = unchecked((int)0xc00d36b4);
        foreach (var (reject, requested, expected) in new[]
        {
            ("", true, "Main10 P010"),
            ("Main10", true, "Main10 Main8 NV12"),
            ("P010", true, "Main10 P010 Main8 NV12"),
            ("Main8", false, "Main8"),
            ("NV12", false, "Main8 NV12"),
            ("P010 NV12", true, "Main10 P010 Main8 NV12"),
            ("Main10 Main8", true, "Main10 Main8")
        })
        {
            var calls = new List<string>();
            void Attempt(string type)
            {
                calls.Add(type);
                if (reject.Split(' ').Contains(type)) throw new COMException("Synthetic media type refusal", badType);
            }
            try
            {
                bool ten = MftFormatNegotiation.Configure(requested, VideoCodec.HEVC,
                    b => Attempt(b ? "Main10" : "Main8"), b => Attempt(b ? "P010" : "NV12"));
                if (ten != (reject.Length == 0) || reject.Contains("NV12") || reject.Contains("Main8"))
                    throw new Exception($"Incorrect final format after '{reject}'");
            }
            catch (InvalidOperationException ex) when (ex.HResult == badType &&
                (reject.Contains("NV12") || reject.Contains("Main8")) && ex.Message.Contains(calls.Last())) { }
            if (string.Join(" ", calls) != expected) throw new Exception("MFT selected the wrong format pair");
        }
    }

    private static void SurfaceLimits()
    {
        foreach (var (width, height) in new[] { (1920, 1080), (2560, 1440), (3840, 2160) })
        foreach (bool tenBit in new[] { false, true })
        foreach (long limit in new[] { 64L << 20, 220L << 20 })
        foreach (int inputs in new[] { 0, EncoderSurfaceBudget.RequestedInputs(limit, width, height, tenBit, true, 8) })
        {
            var plan = EncoderSurfaceBudget.Plan(limit, width, height, tenBit, true, inputs);
            long expected = (long)(inputs + 2 + plan.Slots) * width * height * 3 / (tenBit ? 1 : 2);
            if (plan.CapacityBytes != expected || plan.QueueLength >= plan.Slots || plan.QueueLength < 1 ||
                (plan.OverBudget && plan.Slots != (inputs > 0 ? 3 : 6)))
                throw new Exception($"Wrong pixel budget at {width}x{height}, 10-bit={tenBit}: {plan}");
        }
        if (EncoderSurfaceBudget.Available(8L << 30, (8L << 30) - (55L << 20)) != (55L << 20))
            throw new Exception("Occupied surfaces ignored");
        var p010 = EncoderSurfaceBudget.Plan(220L << 20, 3840, 2160, true, true);
        if (p010.Slots != 7 || p010.OverBudget) throw new Exception("4K P010 should stay inside 220 MiB");
    }

    private static void GameHistory()
    {
        var history = new ClipGameHistory();
        long S(long seconds) => seconds * TimeSpan.TicksPerSecond;
        history.Observe(S(0), "First", S(180));
        history.Observe(S(150), "Second", S(180));
        if (history.ForClip(S(0), S(180)) != "First" || history.ForClip(S(148), S(180)) != "Second")
            throw new Exception("Quick replay used a game outside its interval");
        history.Observe(S(180), "Desktop", S(180));
        history.Observe(S(205), "Third", S(180));
        if (history.ForClip(S(177), S(210)) != "Desktop" || history.ForClip(S(205), S(215)) != "Third")
            throw new Exception("Game history was not trimmed to the actual clip");

        // Первая игра длится 40 с, вторая — 20 с. При смене формата
        // сохраняем интервал, а потом запрашиваем только последние 10 с.
        var previous = history.Snapshot(S(110), S(170));
        history.Clear();
        history.Observe(S(170), "New format", S(180));
        if (previous.ForClip(S(110), S(170)) != "First" ||
            previous.ForClip(S(160), S(170)) != "Second" ||
            previous.ForClip(S(100), S(110)) is not null ||
            previous.ForClip(S(170), S(180)) is not null ||
            history.Snapshot(S(110), S(170)).ForClip(S(160), S(170)) is not null)
            throw new Exception("Previous format used the wrong clip's game history");
    }

    private static void FormatChangeWindow(ReplayEngine engine, AppSettings settings, string root)
    {
        var video = Get<ReplayVideoBuffer>(engine, "_videoBuffer");
        var audio = Get<ReplayAudioBuffer>(engine, "_audioBuffer");
        string directory = ReplayVideoBuffer.DiskDirectory;
        var previous = (settings.ReplayBufferOnDisk, settings.ReplayLengthSeconds, settings.BitrateMbps);
        string blocked = Path.Combine(root, "format-change-blocked");
        File.WriteAllText(blocked, "fixture");
        int warnings = 0;
        void Warn(string message) => warnings++;
        engine.Warning += Warn;
        try
        {
            ReplayVideoBuffer.DiskDirectory = blocked;
            settings.ReplayBufferOnDisk = true;
            settings.BitrateMbps = 200;
            settings.ReplayLengthSeconds = 1800;
            video.Allocate(1_000_000, 5);
            long original = video.MaxDurationTicks = audio.MaxDurationTicks = 1800 * TimeSpan.TicksPerSecond;
            video.Add(new EncodedFrame([3], 0, 1, 0, 333333, true));
            using var snapshot = video.PinReplay(long.MaxValue, long.MaxValue, out long token);
            Set(engine, "_pendingAudioReads", 1);
            typeof(ReplayEngine).GetMethod("ClearReplayForFormatChange", Private)!.Invoke(engine, [snapshot.TotalBytes]);
            if (video.OnDisk || video.MaxDurationTicks >= original || audio.MaxDurationTicks != original ||
                warnings != 1 || snapshot[0].Span[0] != 3 || File.ReadAllText(blocked) != "fixture")
                throw new Exception("Unavailable second file either lost an active snapshot or did not shorten the RAM window");
            Set(engine, "_pendingAudioReads", 0);
            typeof(ReplayEngine).GetMethod("ReleaseInactiveAudioBuffer", Private)!.Invoke(engine, null);
            if (video.MaxDurationTicks != audio.MaxDurationTicks)
                throw new Exception("The audio window was not synchronized after the outstanding read");
            video.ReleaseSnapshot(token);
        }
        finally
        {
            engine.Warning -= Warn;
            Set(engine, "_pendingAudioReads", 0);
            ReplayVideoBuffer.DiskDirectory = directory;
            (settings.ReplayBufferOnDisk, settings.ReplayLengthSeconds, settings.BitrateMbps) = previous;
            video.Release();
            audio.Release();
        }
        Console.WriteLine("PASS: format change falls back to RAM and waits for pending AAC snapshots before shortening the audio window");
    }

    private static void RecordingBoundary(ReplayEngine engine)
    {
        var size = Get<RecordingOutputLock>(engine, "_outputLock");
        (int, int) Choose(int width, int height) => size.Resolve("TEST", 1440, (width, height), (640, 360), out _);
        if (Choose(1920, 1080) != (1920, 1080)) throw new Exception("Wrong initial size");
        Set(engine, "_recordingOnly", true);
        typeof(ReplayEngine).GetMethod("StopLocked", Private)!.Invoke(engine, [PipelineStopIntent.CaptureRestart]);
        if (Choose(2560, 1440) != (1920, 1080)) throw new Exception("Capture restart changed recording size");
        engine.StopRecordingToFile();
        if (Choose(2560, 1440) != (2560, 1440)) throw new Exception("Manual stop retained the previous session size");
    }

    // Такие же искусственные наборы параметров, как в Mp4MuxerTests.
    private static void InlineHeader(ReplayEngine engine, VideoCodec codec, bool include)
    {
        bool h264 = codec == VideoCodec.H264;
        byte[] key = Convert.FromHexString((include ? h264
            ? "000000016764001facb201405ff2e022000003000200000300f01e3064900000000168ebc3cb22c0"
            : "0000000140010c01ffff01600000030090000003000003005a928090" +
              "0000000142010101600000030090000003000003005aa0050201696592a4932bc05a020000030002000003007810000000014401c172b46240"
            : "") + (h264 ? "0000000165aabbeeff" : "000000012601aabbeeff"));
        var buffer = Get<ReplayVideoBuffer>(engine, "_videoBuffer");
        const long start = 100_000_000;
        buffer.MaxDurationTicks = TimeSpan.FromSeconds(5).Ticks;
        buffer.Allocate(1_000_000, 5);
        for (int i = 0; i < 30; i++)
            buffer.Add(new EncodedFrame(key, 0, key.Length, start + i * 333333, 333333, true));
        Set(engine, "_bufferCodec", codec);
        Set(engine, "_bufferWidth", h264 ? 1920 : 640);
        Set(engine, "_bufferHeight", h264 ? 1080 : 360);
        Set(engine, "_bufferFps", 30);
        Set(engine, "_state", EngineState.Running);
        Get<ClipGameHistory>(engine, "_gameHistory").Observe(start, "Synthetic", buffer.MaxDurationTicks);
        string? failure = null, path = null;
        void Failed(string message) => failure = message;
        void Saved(string file, int seconds) => path = file;
        engine.SaveFailed += Failed;
        engine.ReplaySaved += Saved;
        try
        {
            engine.SaveReplay(1);
            Get<Task?>(engine, "_saveTask")?.GetAwaiter().GetResult();
            if (include && (failure != null || !File.Exists(path) || !path.Contains("Synthetic")))
                throw new Exception($"Inline {codec} parameters not saved: {failure}");
            if (!include && (path != null || failure == null || failure.Contains("пуст") || failure.Contains("empty")))
                throw new Exception($"Missing {codec} parameters were reported as an empty replay");
            if (h264 && include)
            {
                path = null;
                SaveTrimmedPreviousFormat(engine, buffer, key);
                if (failure != null || !File.Exists(path) || !path.Contains("SecondGame"))
                    throw new Exception($"The previous ten seconds were not saved under the second game: {failure}");
            }
        }
        finally
        {
            engine.SaveFailed -= Failed;
            engine.ReplaySaved -= Saved;
            buffer.Release();
        }
    }

    private static void SaveTrimmedPreviousFormat(ReplayEngine engine, ReplayVideoBuffer buffer, byte[] key)
    {
        const long second = TimeSpan.TicksPerSecond;
        long end = (long)typeof(ReplayEngine).GetMethod("NowTicks", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, null)!;
        long start = end - 60 * second;
        buffer.MaxDurationTicks = 60 * second;
        buffer.Allocate(1_000_000, 60);
        for (int i = 0; i < 1800; i++)
        {
            long pts = start + i * second / 30;
            buffer.Add(new EncodedFrame(key, 0, key.Length, pts, start + (i + 1L) * second / 30 - pts, true));
        }
        var history = Get<ClipGameHistory>(engine, "_gameHistory");
        history.Clear();
        history.Observe(start, "FirstGame", 60 * second);
        history.Observe(start + 40 * second, "SecondGame", 60 * second);
        typeof(ReplayEngine).GetMethod("RescuePreviousFormat", Private)!.Invoke(engine, null);
        history.Clear();
        var reserved = typeof(ReplayEngine).GetMethod("PreviousFormatBytes", Private)!;
        try
        {
            var parts = Get<List<ReplayEngine.RescuedPart>>(engine, "_rescued");
            if (parts.Count != 1 || parts[0].Game != "FirstGame" ||
                (long)reserved.Invoke(engine, null)! < 1800L * key.Length)
                throw new Exception("The old format disappeared from the clip size estimate");
            engine.SaveReplay(new ReplayEngine.SaveRequest(DateTime.Now, long.MinValue) { PressedTicks = end }, 10);
            Get<Task>(engine, "_saveTask").GetAwaiter().GetResult();
        }
        finally { typeof(ReplayEngine).GetMethod("ExpireRescued", Private)!.Invoke(engine, [true]); }
        if ((long)reserved.Invoke(engine, null)! != 0)
            throw new Exception("Released history still counts towards the clip size");
        Console.WriteLine("PASS: the final ten seconds of a previous format use their own game and disk budget");
    }
}
