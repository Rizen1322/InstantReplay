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
    internal static async Task Run(string root)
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
                try { await CheckControls(source, root); done.SetResult(); }
                catch (Exception e) { done.TrySetException(e); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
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

    private static async Task CheckControls(string source, string root)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] { "Palette.Dark", "Icons", "Base", "Controls", "Clips" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/Aura;component/Theme/{resource}.xaml", UriKind.Relative) });
        var settings = Aura.Services.Settings;
        settings.Current.SaveRootPath = root;
        settings.Current.NotificationDurationSeconds = 1;
        var notifications = new NotificationService(settings, new UiDispatcher(Dispatcher.CurrentDispatcher));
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

        settings.Current.ShowNotifications = false;
        using var active = new CancellationTokenSource();
        if (notifications.ShowCompression("Сжатие", active.Cancel) is not null) throw new Exception("Muted toast shown.");
        var field = typeof(ClipCommands).GetField("_compression", BindingFlags.Static | BindingFlags.NonPublic)!;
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
            ClipCommands.Compress.Execute(new ClipItem(source, root));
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
