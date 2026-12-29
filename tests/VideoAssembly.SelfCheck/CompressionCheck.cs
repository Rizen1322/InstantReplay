using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Aura.Core.Library;
using Aura.Core.Notifications;
using Aura.Core.Saving.Mp4;
using Aura.Core.Tools;
using Aura.Views;

internal static class CompressionCheck
{
    // Только окно уведомления и штатная команда меню. Не запускаем App.OnStartup,
    // захват, проверку обновлений, установку хоткеев или загрузку настроек.
    internal static async Task Run(string root, string? ffmpeg)
    {
        Environment.SetEnvironmentVariable("AURA_DATA_DIR", root);
        string source = Path.Combine(root, "source.mp4");
        var frames = new RedFrames();
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 64, 64, [], frames.Data(0)) with { FrameRate = 60 };
        using (var file = File.Create(source)) Mp4ProgressiveWriter.Write(file, format, frames, []);
        var hash = SHA256.HashData(File.ReadAllBytes(source));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                try { await CheckControls(source, root, ffmpeg); done.SetResult(); }
                catch (Exception e) { done.TrySetException(e); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        if (!thread.Join(5000)) throw new Exception("UI dispatcher did not stop.");

        VideoSegment[] parts = [new(source, TimeSpan.Zero, TimeSpan.FromSeconds(4))];
        string output = Path.Combine(root, "out.mp4");
        using var cancel = new CancellationTokenSource();
        try
        {
            await VideoAssembly.RenderAsync(parts, output, targetMegabytes: 2, copyOnly: true,
                progress: new CancelOnProgress(cancel), ct: cancel.Token);
            throw new Exception("Cancelled export was published.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        if (File.Exists(output) || Directory.GetFiles(root, "*.part.mp4").Length != 0 ||
            !hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(source)))) throw new Exception("Cancellation damaged files.");
        await VideoAssembly.RenderAsync(parts, output, targetMegabytes: 2, copyOnly: true);
        var info = await VideoAssembly.ReadInfoAsync(output);
        if (Math.Abs(info.Duration.TotalSeconds - 4) > 0.05) throw new Exception("Retry produced wrong duration.");
        Console.WriteLine("PASS: cancelled size-limited remux, intact original, no partial output, successful retry");
    }

    private static string CreateTwoToneSource(string root)
    {
        string source = Path.Combine(root, "two tracks.mp4");
        var frames = new RedFrames();
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 64, 64, [], frames.Data(0)) with { FrameRate = 60 };
        static Mp4AudioInput Track(string name, int hz)
        {
            var (audio, encoded) = SyncCheck.EncodeToneAac(4.0, t => .24 * Math.Sin(2 * Math.PI * hz * t));
            if (encoded.Count < 187) throw new Exception($"Missing {name} AAC frames: {encoded.Count}");
            return new(audio with { Name = name }, encoded.Take(188).ToArray(), 0);
        }
        using (var file = File.Create(source))
            Mp4ProgressiveWriter.Write(file, format, frames, [Track("Game", 440), Track("Mic", 880)]);
        return source;
    }

    internal static async Task CheckVlcAudio(string root, string? source = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        source ??= CreateTwoToneSource(root);
        var frames = new RedFrames();
        var format = Mp4VideoFormat.FromBitstream(Mp4VideoCodec.H264, 64, 64, [], frames.Data(0)) with { FrameRate = 60 };
        // The VLC fallback produces an audio-only file. Keep video validation strict.
        string videoOnly = Path.Combine(root, "picture.mp4");
        using (var file = File.Create(videoOnly)) Mp4ProgressiveWriter.Write(file, format, frames, []);
        bool correct = true;
        for (int track = 0; track < 2; track++)
        {
            string normalized = Path.Combine(root, $"normalized-{track}.m4a");
            var duration = await VideoAssembly.NormalizeAudioWithVlcAsync(source, normalized, track, limit.Token);
            if (Math.Abs(duration.TotalSeconds - 4.0) > .15) throw new Exception("Wrong normalized audio duration " + duration);
            try { await VideoAssembly.ReadInfoAsync(normalized); throw new Exception("M4A was accepted as video."); }
            catch (InvalidDataException) { }
            string assembled = Path.Combine(root, $"normalized-{track}.mp4");
            var sound = new AudioEvent(0, TimeSpan.Zero, TimeSpan.FromSeconds(3)) { SourcePath = normalized, Position = TimeSpan.Zero };
            var picture = new VideoSegment(videoOnly, TimeSpan.Zero, TimeSpan.FromSeconds(4))
            { AudioLinked = false, AudioDetached = true, AudioEvents = [sound] };
            await SyncCheck.RenderBy("windows", [picture], assembled, null);
            foreach (string file in new[] { normalized, assembled })
            {
                var clip = Mp4Trim.ReadAudio(file).Single();
                var pcm = SyncCheck.DecodeAudioPcm(file, out int rate);
                double game = SyncCheck.Amplitude(pcm, clip.Channels, rate, 440, 1);
                double mic = SyncCheck.Amplitude(pcm, clip.Channels, rate, 880, 1);
                Console.WriteLine($"{Path.GetFileName(file)}: {rate} Hz x {clip.Channels}, {pcm.Count} samples, 440={game:F4} 880={mic:F4}");
                correct &= track == 0 ? game > .05 && mic < .01 : mic > .05 && game < .01;
            }
        }
        if (!correct) throw new Exception("Wrong normalized audio track.");
        Console.WriteLine("PASS: VLC audio-only normalization, strict video validation and Windows render with each selected tone");
    }

    internal static async Task CheckFfmpeg(string root, string ffmpeg)
    {
        if (Ffmpeg.Find(ffmpeg, null) != ffmpeg) throw new Exception("Test FFmpeg path is not protected.");
        string source = CreateTwoToneSource(root);
        var hash = SHA256.HashData(File.ReadAllBytes(source));
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        string preview = Path.Combine(root, "preview.m4a");
        await Ffmpeg.MixAudioAsync(ffmpeg, source, preview, 2, limit.Token);
        if (Mp4Trim.ReadAudio(preview) is not [{ SampleRate: 48000, Channels: 2, Frames.Count: >= 187 and <= 191 }])
            throw new Exception("Audio-only preview is not four seconds of stereo AAC.");
        CheckMix(preview);
        Console.WriteLine("PASS: packaged FFmpeg preview with both tones in one AAC output");
        string trim = await Ffmpeg.TrimLosslessAsync(ffmpeg, source, TimeSpan.Zero, TimeSpan.FromSeconds(3),
            audioTrackCount: 2, ct: limit.Token);
        Check(await VideoAssembly.ReadInfoAsync(trim), 3);
        CheckMix(trim);
        Console.WriteLine("PASS: packaged FFmpeg stream copy with mixed tracks");
        VideoSegment[] parts = [new(source, TimeSpan.Zero, TimeSpan.FromSeconds(4))];
        string destination = Path.Combine(root, "render.mp4");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        try
        {
            await VideoAssembly.RenderAsync(parts, destination, ffmpeg, targetMegabytes: 2,
                progress: new CancelOnProgress(cancel), forceRender: true, ct: cancel.Token)
                .WaitAsync(TimeSpan.FromSeconds(30));
            throw new Exception("Cancelled encode was published.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && !limit.IsCancellationRequested) { }
        if (File.Exists(destination) || Directory.GetFiles(root, ".aura-*").Length != 0 ||
            !hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(source)))) throw new Exception("Cancelled encode left artifacts.");
        Console.WriteLine("PASS: cancelled forced encode on progress, original intact, no partial or filter script");
        var output = await VideoAssembly.RenderAsync(parts, destination, ffmpeg,
            targetMegabytes: 2, forceRender: true, ct: limit.Token);
        var result = await VideoAssembly.ReadInfoAsync(output);
        Check(result, 4);
        CheckMix(output);
        if (!hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(source))) || new FileInfo(output).Length > 2 * 1024 * 1024)
            throw new Exception("Source changed or output exceeds the size limit.");
        Console.WriteLine($"PASS: forced render, {result.VideoCodec}, {result.Duration}, {new FileInfo(output).Length} B, mixed audio");

        await CheckVlcAudio(root, source);

        static void CheckMix(string file)
        {
            var pcm = SyncCheck.DecodeAudioPcm(file, out int rate);
            foreach (int hz in new[] { 440, 880 })
                if (SyncCheck.Amplitude(pcm, 2, rate, hz, 1) < .08) throw new Exception($"Missing {hz} Hz in {file}");
        }

        static void Check(VideoFileInfo info, int seconds)
        {
            if (info.AudioTracks != 1 || Math.Abs(info.Duration.TotalSeconds - seconds) > 0.1)
                throw new Exception("Wrong mixed output: " + info);
        }
    }

    private static async Task CheckControls(string source, string root, string? ffmpeg)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] { "Palette.Dark", "Icons", "Base", "Controls", "Clips" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/Aura;component/Theme/{resource}.xaml", UriKind.Relative) });
        var settings = Aura.Services.Settings;
        settings.Current.SaveRootPath = root;
        settings.Current.NotificationDurationSeconds = 1;
        var dispatcher = new UiDispatcher(Dispatcher.CurrentDispatcher);
        typeof(Aura.Services).GetProperty("Ui")!.SetValue(null, dispatcher);
        var notifications = new NotificationService(settings, dispatcher);
        string? copied = null;
        int copies = 0;
        var command = ClipCommands.CreateCompressionCommand(path =>
        {
            copied = path;
            copies++;
            return false; // Занятый буфер обмена. Настоящий буфер пользователя не меняем.
        });
        int calls = 0;
        var toast = notifications.ShowCompression("Сжатие", () => calls++) ?? throw new Exception("Missing toast.");
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(12));
            var button = (Button)toast.FindName("CancelButton");
            if (!toast.IsVisible || !button.IsVisible || !button.IsEnabled || button.ActualWidth <= 0)
                throw new Exception("Cancel unavailable after 12 s.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (calls != 1 || button.IsVisible) throw new Exception("Cancel did not fire exactly once.");
        }
        finally { toast.Close(); }
        Console.WriteLine("PASS: compression toast still cancellable after 12 s, callback invoked once");

        var field = typeof(ClipCommands).GetField("_compression", BindingFlags.Static | BindingFlags.NonPublic)!;
        if (ffmpeg is not null)
        {
            if (Ffmpeg.Find(ffmpeg, null) != ffmpeg) throw new Exception("Test FFmpeg path is not protected.");
            settings.Current.FfmpegPath = ffmpeg;
            settings.Current.AttachmentSizeMb = 2;
            settings.Current.SaveSound = Aura.Core.Settings.SaveSound.None;
            using var storage = new Aura.Core.Storage.StorageManager(settings);
            typeof(Aura.Services).GetProperty("Storage")!.SetValue(null, storage);
            typeof(Aura.Services).GetProperty("Notifications")!.SetValue(null, notifications);
            var original = SHA256.HashData(File.ReadAllBytes(source));
            var item = new ClipItem(source, root) { Duration = TimeSpan.FromSeconds(4) };
            int published = 0;
            void OnSaved() => published++;
            async Task WaitIdle()
            {
                for (int i = 0; i < 400 && field.GetValue(null) is not null; i++) await Task.Delay(20);
                if (field.GetValue(null) is not null) throw new Exception("Clip compression did not return to idle.");
            }
            static void BrokenSubscriber() => throw new InvalidOperationException("test view");
            ClipCommands.LibraryChanged += BrokenSubscriber;
            ClipCommands.LibraryChanged += OnSaved;
            try
            {
                // ClipAction ставит запуск в очередь ApplicationIdle после закрытия меню.
                // Нажимаем сразу после этого вызова, до следующего продолжения задачи.
                Aura.Notifications.ToastWindow? busy = null;
                CancellationTokenSource? job = null;
                void Started(object? sender, DispatcherHookEventArgs e)
                {
                    if (job is not null || e.Operation.Priority != DispatcherPriority.ApplicationIdle ||
                        field.GetValue(null) is not CancellationTokenSource current) return;
                    busy = app.Windows.OfType<Aura.Notifications.ToastWindow>().FirstOrDefault(w => w.IsVisible && w.CancelAction is not null);
                    if (busy is null) return;
                    job = current;
                    ((Button)busy.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                app.Dispatcher.Hooks.OperationCompleted += Started;
                try
                {
                    command.Execute(item);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                }
                finally { app.Dispatcher.Hooks.OperationCompleted -= Started; }
                if (busy is null || job?.IsCancellationRequested != true) throw new Exception("No cancellable command toast.");
                await WaitIdle();
                if (busy.IsVisible || published != 0 || copies != 0 || Directory.GetFiles(root, "*.mp4").Length != 1 ||
                    Directory.GetFiles(root, ".aura-*").Length != 0) throw new Exception("Cancelled job left output.");
                settings.Current.ShowNotifications = false;
                command.Execute(item);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                await WaitIdle();
                if (published != 1) throw new Exception($"Expected one completed clip command, got {published}.");
                string output = Directory.GetFiles(root, "*.mp4").Single(f => f != source);
                if (copied != output || copies != 1 || new FileInfo(output).Length > 2 * 1024 * 1024 ||
                    !original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(source))) ||
                    Math.Abs((await VideoAssembly.ReadInfoAsync(output)).Duration.TotalSeconds - 4) > .05)
                    throw new Exception("Clip command retry failed.");
                Console.WriteLine("PASS: real clip command cancelled from its own toast, idle, intact source and one successful retry");
            }
            finally
            {
                ClipCommands.LibraryChanged -= BrokenSubscriber;
                ClipCommands.LibraryChanged -= OnSaved;
            }
        }

        settings.Current.ShowNotifications = false;
        using var active = new CancellationTokenSource();
        if (notifications.ShowCompression("Сжатие", active.Cancel) is not null) throw new Exception("Muted toast shown.");
        // Держим отдельную задачу активной всё время, пока открыт модальный диалог.
        field.SetValue(null, active);
        var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        poll.Tick += (_, _) =>
        {
            foreach (var dialog in app.Windows.Cast<Window>().ToArray())
                if (ConfirmButton(dialog) is { } yes)
                {
                    poll.Stop();
                    yes.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
        };
        try
        {
            poll.Start();
            command.Execute(new ClipItem(source, root));
            for (int i = 0; i < 100 && !active.IsCancellationRequested; i++) await Task.Delay(50);
            if (!active.IsCancellationRequested) throw new Exception("Menu did not cancel the active job.");
            Console.WriteLine("PASS: clip menu confirmation cancels with notifications disabled");
        }
        finally
        {
            poll.Stop();
            field.SetValue(null, null);
            foreach (var window in app.Windows.Cast<Window>().ToArray()) window.Close();
        }
    }

    private static Button? ConfirmButton(DependencyObject parent)
    {
        if (parent is Button { Content: "Остановить" } button) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
            if (ConfirmButton(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }

    // Декодируемый красный 64x64 IDR из test fixture FFmpeg color=red:s=64x64:r=60, libx264 -g 1.
    private sealed class RedFrames : IMp4VideoSource
    {
        private readonly byte[] _frame = Convert.FromHexString(
            "000000016764100aacb884d80880000003008000003c020000000168ee0fcb00000165888404bfe4ff05e0fa8181608dff6fca2c88bd23237bd92eb20e95fa3c47035e93f0f262c4886d01e7");
        public int Count => 240;
        public ReadOnlySpan<byte> Data(int i) => _frame;
        public long Pts(int i) => i * TimeSpan.TicksPerSecond / 60;
        public long Dts(int i) => Pts(i);
        public bool IsKeyframe(int i) => true;
        public long LastDuration => TimeSpan.TicksPerSecond / 60;
    }
}
