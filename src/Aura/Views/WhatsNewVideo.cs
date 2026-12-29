using Aura.Core.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LibVLCSharp.Shared;
using Player = LibVLCSharp.Shared.MediaPlayer;
using VideoView = LibVLCSharp.WPF.VideoView;
using System.Windows.Threading;
using Aura.Core.Logging;

namespace Aura.Views;

/// <summary>
/// Ролик «что нового», который показывается один раз: при первом открытии окна
/// Aura после обновления на версию, к которой он приложен. Не при самом обновлении:
/// у многих Aura после обновления сразу уходит в трей, и ролик никто бы не увидел.
///
/// Досмотреть обязательно: закрыть окно до конца ролика нельзя, громкость
/// регулируется. Если ролик не проигрывается (например, в Windows N без
/// медиакомпонентов), окно сразу разрешает закрыться, чтобы не запереть человека.
/// После показа файл удаляется: второй раз он не нужен и место занимает зря.
/// </summary>
public static class WhatsNewVideo
{
    private static string Folder => Path.Combine(AppContext.BaseDirectory, "Assets");

    /// <summary>Ролик для этой версии; null — его нет.</summary>
    public static string? FileFor(Version version) => FileBetween(new Version(0, 0), version);

    /// <summary>
    /// Самый свежий ролик из версий после <paramref name="last"/> и не новее
    /// <paramref name="current"/>. Ролик едет и в следующих сборках: кто обновился
    /// сразу через несколько версий, тоже его увидит. null — роликов нет.
    /// </summary>
    public static string? FileBetween(Version last, Version current)
    {
        try
        {
            if (!Directory.Exists(Folder)) return null;
            return Directory.EnumerateFiles(Folder, "whatsnew-*.mp4")
                .Select(f => (File: f, Version: Version.TryParse(
                    Path.GetFileNameWithoutExtension(f)["whatsnew-".Length..], out var v) ? v : null))
                .Where(x => x.Version is not null && x.Version > last && x.Version <= current)
                .OrderByDescending(x => x.Version)
                .Select(x => x.File)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("App", $"Список роликов обновления: {ex.Message}");
            return null;
        }
    }

    /// <summary>Удалять можно только ролики, которые привёз установщик.</summary>
    public static void DeleteAll() => DeletePackagedVideos(AppContext.BaseDirectory);

    internal static void DeletePackagedVideos(string app)
    {
        try
        {
            var folder = new DirectoryInfo(Path.Combine(app, "Assets"));
            string inventory = Path.Combine(app, ".aura-package-files");
            if (!folder.Exists || !File.Exists(inventory) ||
                (folder.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(inventory) & FileAttributes.ReparsePoint) != 0) return;
            var files = new HashSet<string>(File.ReadLines(inventory), StringComparer.OrdinalIgnoreCase);
            foreach (var file in folder.EnumerateFiles("whatsnew-*.mp4"))
            {
                if (!files.Contains("Assets/" + file.Name) || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                try { file.Delete(); Log.Info("App", $"Ролик «что нового» удалён: {file.Name}"); }
                catch (Exception ex) { Log.Warn("App", $"Ролик не удалён ({ex.Message}): {file.Name}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("App", $"Очистка роликов обновления: {ex.Message}");
        }
    }

    /// <summary>Показать ролик модально и дождаться конца.</summary>
    public static async Task ShowAsync(string path)
    {
        var window = Create(path);
        Log.Info("App", $"Показываю ролик «что нового»: {Path.GetFileName(path)}");
        window.ShowDialog();
        // LibVLC освобождается в фоне; файл можно удалить, только когда он отпущен
        if (window.Tag is Task released) await released.WaitAsync(TimeSpan.FromSeconds(3));
    }

    /// <summary>
    /// Окно ролика; отдельно от показа, чтобы снимать вёрстку в --dev.
    ///
    /// Играет LibVLC, как предпросмотр в редакторе, а не WPF MediaElement: тот
    /// работает только через Windows Media Player, которого нет в Windows LTSC и
    /// редакциях N («Windows Media Player version 10 or later is required»).
    /// Окно без прозрачности: VideoView из LibVLC это отдельное окно Win32, и в
    /// прозрачном окне WPF оно не рисуется.
    /// </summary>
    internal static Window Create(string path, bool offscreenTest = false)
    {
        var app = Application.Current;
        var window = CreateWindow(app, offscreenTest);

        var view = new VideoView
        {
            Height = (window.Width - 2 - 32) * 9.0 / 16,
            Background = Brushes.Black
        };

        var volumeLabel = new TextBlock
        {
            Text = Loc.Text("Громкость", "Volume"),
            Style = (Style)app.FindResource("RowSub"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var volume = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            Value = offscreenTest ? 0 : 60,
            Width = 180,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var progress = new ProgressBar { Maximum = 1, Height = 4, Margin = new Thickness(0, 12, 0, 0) };
        var button = new Button
        {
            Content = Loc.Text("Досмотри до конца", "Watch to the end"),
            Style = (Style)app.FindResource("BtnPri"),
            MinWidth = 180,
            Height = 38,
            IsEnabled = false,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        button.Click += (_, _) => window.Close();

        var bar = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition());
        bar.Children.Add(volumeLabel);
        Grid.SetColumn(volume, 1);
        bar.Children.Add(volume);
        Grid.SetColumn(button, 2);
        bar.Children.Add(button);

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(view);
        panel.Children.Add(progress);
        panel.Children.Add(bar);
        window.Content = panel;

        window.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) window.DragMove(); };
        AttachPlayback(window, view, volume, progress, button, path, offscreenTest);
        return window;
    }

    private static Window CreateWindow(Application app, bool offscreenTest)
    {
        const double width = 1000;
        var owner = app.Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible);
        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)app.FindResource("CanvasBrush"),
            BorderBrush = (Brush)app.FindResource("HairBrush"),
            BorderThickness = new Thickness(1),
            ShowInTaskbar = !offscreenTest && owner is null,
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        if (owner is not null && !offscreenTest)
            try { window.Owner = owner; } catch (InvalidOperationException) { window.WindowStartupLocation = WindowStartupLocation.CenterScreen; }
        if (offscreenTest)
        {
            // Проверка в --dev: окно за пределами экрана, без звука и само закрывается
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -30000;
            window.Top = -30000;
            window.ShowActivated = false;
        }

        return window;
    }

    private sealed record Playback(LibVLC Engine, Player Player, Media Media) : IDisposable
    {
        internal static Playback Open(string path, bool silent)
        {
            LibVLCSharp.Shared.Core.Initialize();
            string[] options = ["--no-video-title-show", "--quiet", "--audio-resampler=speex_resampler"];
            var engine = new LibVLC(silent ? [.. options, "--aout=dummy"] : options);
            Player? player = null;
            Media? media = null;
            try
            {
                player = new Player(engine);
                player.EnableHardwareDecoding = true;
                media = new Media(engine, new Uri(path));
                return new(engine, player, media);
            }
            catch
            {
                PreviewCleanup.ReleaseMedia(player, media, disposePlayer: true);
                PreviewCleanup.Run("Закрытие VLC", engine.Dispose);
                throw;
            }
        }

        public void Dispose()
        {
            PreviewCleanup.ReleaseMedia(Player, Media, disposePlayer: true);
            PreviewCleanup.Run("Закрытие VLC", Engine.Dispose);
        }
    }

    private static void AttachPlayback(Window window, VideoView view, Slider volume, ProgressBar progress,
        Button button, string path, bool offscreenTest)
    {
        bool canClose = false, closed = false;
        Task<Playback>? opening = null;
        Player? player = null;
        var tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        tick.Tick += (_, _) =>
        {
            if (player is { Length: > 0 } p) progress.Value = Math.Clamp(p.Position, 0, 1);
        };
        volume.ValueChanged += (_, e) => { if (player != null) player.Volume = (int)e.NewValue; };
        window.Closing += (_, e) => { if (!canClose) e.Cancel = true; };

        var safety = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        safety.Tick += (_, _) => AllowClose(Loc.Text("Закрыть", "Close"));

        void AllowClose(string label)
        {
            safety.Stop();
            if (closed || canClose) return;
            canClose = true;
            button.IsEnabled = true;
            button.Opacity = 1;
            button.Content = label;
            button.Focus();
        }

        void Fail(string why)
        {
            Log.Warn("App", $"Ролик «что нового» не проигрывается: {why}");
            if (closed) return;
            AllowClose(Loc.Text("Закрыть", "Close"));
            window.Close();
        }

        // События с потоков VLC могут уже ждать в очереди при закрытии окна.
        void OnUi(Action action) => window.Dispatcher.BeginInvoke(() => { if (!closed) action(); });

        window.Loaded += async (_, _) =>
        {
            if (closed || opening != null) return;
            if (!offscreenTest) window.Activate();
            safety.Start();
            try
            {
                opening = Task.Run(() => Playback.Open(path, offscreenTest));
                var session = await opening;
                if (closed) return;
                player = session.Player;
                player.EndReached += (_, _) => OnUi(() =>
                {
                    progress.Value = 1;
                    Log.Info("App", "Ролик «что нового» досмотрен до конца");
                    AllowClose(Loc.Text("Отлично", "Great"));
                    if (offscreenTest) window.Close();
                });
                player.EncounteredError += (_, _) => OnUi(() => Fail(Loc.Text("ошибка LibVLC", "LibVLC error")));
                player.Playing += (_, _) => OnUi(() => session.Player.Volume = (int)volume.Value);
                view.MediaPlayer = player;
                if (!player.Play(session.Media)) { Fail(Loc.Text("LibVLC не принял файл", "LibVLC rejected this file")); return; }
                tick.Start();
            }
            catch (Exception ex) { Fail(ex.Message); }
        };

        window.Closed += (_, _) =>
        {
            closed = true;
            tick.Stop();
            safety.Stop();
            player = null;
            PreviewCleanup.Run("Отключение ролика", () => view.MediaPlayer = null);
            // Учитываем и закрытие, пока VLC ещё загружает модули.
            window.Tag = opening is { } pending ? Task.Run(async () =>
            {
                try { (await pending.ConfigureAwait(false)).Dispose(); }
                catch (Exception ex) when (pending.IsFaulted) { Log.Warn("App", $"Загрузка VLC: {ex.Message}"); }
            }) : Task.CompletedTask;
        };
    }
}
