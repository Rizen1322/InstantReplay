using Aura.Core.Settings;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Aura.Controls;
using Aura.Core.Engine;
using Aura.Core.Library;

namespace Aura.Views;

/// <summary>
/// Главный экран: живой кадр того, что пишет повтор, лента буфера, управление
/// повтором и последние клипы.
///
/// Живой кадр берётся у работающего конвейера раз в две секунды и только пока
/// этот экран открыт: своя сессия захвата ради картинки не поднимается, а на
/// свёрнутом окне и в других разделах кадр не вычитывается вовсе.
/// </summary>
public partial class OverviewPage : PageBase
{
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _frameTick = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _loadedClips;
    private int _recentLoadVersion;
    private bool _grabbing;
    private double _gameDb = LevelMeter.FloorDb, _micDb = LevelMeter.FloorDb;
    private int _recentColumns = 5;

    /// <summary>Выделение на ленте: доля от левого края, с которой оно начинается (1 — нет выделения).</summary>
    private double _pickStart = 1;
    private bool _picking;

    public override string Title => Loc.Text("Повтор", "Replay");

    public override bool FillsWindow => true;

    public OverviewPage()
    {
        InitializeComponent();

        _tick.Tick += (_, _) => Refresh();
        _frameTick.Tick += async (_, _) => await GrabFrameAsync();
        Action onLibraryChanged = () => Dispatcher.BeginInvoke(() => _ = LoadRecentAsync());
        Action<string> onClipAdded = path => Dispatcher.BeginInvoke(() => { _ = path; _ = LoadRecentAsync(); });
        Action onFilmstripChanged = () => Dispatcher.BeginInvoke(BuildStrip);
        ClipCommands.LibraryChanged += onLibraryChanged;
        ClipCommands.ClipAdded += onClipAdded;
        ReplayFilmstrip.Changed += onFilmstripChanged;

        bool hookedWindowClose = false;
        Loaded += (_, _) =>
        {
            if (hookedWindowClose || Window.GetWindow(this) is not { } window) return;
            hookedWindowClose = true;
            window.Closed += (_, _) =>
            {
                _tick.Stop();
                _frameTick.Stop();
                ClipCommands.LibraryChanged -= onLibraryChanged;
                ClipCommands.ClipAdded -= onClipAdded;
                ReplayFilmstrip.Changed -= onFilmstripChanged;
            };
        };

        SizeChanged += (_, _) => Relayout();

        // Клик по карточке в «Последних» открывает файл, как в «Клипах»
        Recent.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Card_Click));
        Recent.AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(Card_ContextMenuOpening));
    }

    public override void OnLanguageChanged() => _loadedClips = false;

    public override void OnShown()
    {
        Refresh();
        BuildStrip();
        _tick.Start();
        _frameTick.Start();
        _ = GrabFrameAsync();
        if (!_loadedClips) _ = LoadRecentAsync();
    }

    public override void OnHidden()
    {
        _tick.Stop();
        _frameTick.Stop();
    }

    /// <summary>Узкое окно: панель управления уже, клипов в ряду меньше.</summary>
    private void Relayout()
    {
        double width = ActualWidth;
        ControlCol.Width = new GridLength(width < 760 ? 260 : 300);
        int columns = width < 700 ? 3 : width < 940 ? 4 : 5;
        if (columns == _recentColumns) return;
        _recentColumns = columns;
        _ = LoadRecentAsync();
    }

    // ---------------- Состояние ----------------

    private void Refresh()
    {
        var engine = Services.Engine;
        bool on = engine.ReplayActive;
        bool blocked = engine.CaptureBlocked;
        var s = Services.Settings.Current;
        bool canSave = engine.ReplayBufferAvailable;

        Master.IsChecked = on;
        bool busy = App.EngineCommandPending;
        Master.IsEnabled = !busy;
        BlockedBanner.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        BlockedText.Text = blocked
            ? (engine.CaptureBlockedReason is { Length: > 0 } reason
                ? (Loc.English ? $"You can still save the replay. Restart Aura to continue. Reason — {reason}" : $"Накопленный повтор можно сохранить. Для продолжения перезапустите Aura. Причина: {reason}")
                : Loc.Text("Накопленный повтор можно сохранить. Для продолжения перезапустите Aura.", "You can still save the replay. Restart Aura to continue."))
            : "";
        var buffered = engine.BufferedDuration;
        // Запись в файл без повтора: крупное время — сколько идёт запись, без
        // «из 3:00». Предел повтора к записи отношения не имеет и только путал.
        bool recordingOnly = engine.IsRecordingToFile && !on;
        if (recordingOnly)
        {
            var since = engine.RecordingStartedUtc ?? DateTime.UtcNow;
            BufferTime.Text = Format(DateTime.UtcNow - since);
            BufferOf.Text = Loc.Text("запись в файл", "recording to file");
            BufferTime.Foreground = (Brush)FindResource("TxBrush");
        }
        else
        {
            BufferTime.Text = Format(buffered);
            BufferOf.Text = (Loc.English ? $"of {Format(TimeSpan.FromSeconds(s.ReplayLengthSeconds))}" : $"из {Format(TimeSpan.FromSeconds(s.ReplayLengthSeconds))}");
            BufferTime.Foreground = (Brush)FindResource(on ? "TxBrush" : "Tx3Brush");
        }
        // Лента и выделение — про буфер повтора; при записи без повтора их нет
        Strip.Visibility = recordingOnly ? Visibility.Collapsed : Visibility.Visible;

        LengthText.Text = LengthWords(s.ReplayLengthSeconds);
        QualityText.Text = (Loc.English ? $"{Resolution(s.VerticalResolution)}{s.Fps}, {s.BitrateMbps} Mbps" : $"{Resolution(s.VerticalResolution)}{s.Fps}, {s.BitrateMbps} Мбит/с");
        SoundText.Text = Sound(s);
        SourceText.Text = (Loc.English ? $"Display {s.MonitorIndex + 1}" : $"Экран {s.MonitorIndex + 1}");

        SaveKey.Text = s.HotkeySaveReplay;
        SaveKeyBox.Visibility = string.IsNullOrEmpty(s.HotkeySaveReplay) ? Visibility.Collapsed : Visibility.Visible;
        Save30Key.Text = s.HotkeySaveLast30;
        // Сохранить накопленный повтор можно и в терминальной блокировке —
        // для этого она и существует. В Running это привычное поведение.
        SaveButton.IsEnabled = canSave && !busy;
        Save30.IsEnabled = canSave && !busy;

        bool recording = engine.IsRecordingToFile;
        RecordLabel.Text = busy ? Loc.Text("Подождите…", "Please wait…") : recording ? Loc.Text("Стоп", "Stop") : Loc.Text("Запись", "Record");
        RecordDot.Fill = (Brush)FindResource(recording ? "TxBrush" : "RecBrush");
        // Запись в файл не требует включённого повтора: конвейер поднимется сам
        RecordButton.IsEnabled = !busy;

        // Живой кадр нужен, пока работает захват, а не только повтор: запись в
        // файл без повтора тоже поднимает захват, и картинка должна быть видна.
        // В терминальной блокировке захвата нет — не показываем «Жду кадр» и не
        // оставляем ощущение, что картинка вот-вот появится.
        bool capturing = engine.State is not (EngineState.Stopped or EngineState.CaptureBlocked);
        FrameIdle.Visibility = capturing && FrameImage.Background is ImageBrush ? Visibility.Collapsed : Visibility.Visible;
        IdleTitle.Text = blocked ? Loc.Text("Захват не восстановился", "Capture could not resume")
                       : capturing ? Loc.Text("Жду кадр", "Waiting for a frame") : Loc.Text("Повтор выключен", "Replay off");
        IdleSub.Text = blocked ? Loc.Text("Повтор до сбоя можно сохранить кнопкой ниже", "You can still save the replay using the button below")
                     : capturing ? Loc.Text("Картинка появится через пару секунд", "The preview will appear in a few seconds")
                     : Loc.Text("Включи, чтобы не упустить момент", "Turn it on to catch your next moment");
        if (!capturing) FrameImage.Background = null;

        // Шкала ленты: слева самое старое, что лежит в буфере
        double total = Math.Max(1, buffered.TotalSeconds);
        Scale.Visibility = on && buffered.TotalSeconds >= 3 ? Visibility.Visible
                         : recordingOnly ? Visibility.Collapsed : Visibility.Hidden;
        Scale0.Text = "−" + Format(TimeSpan.FromSeconds(total));
        Scale1.Text = "−" + Format(TimeSpan.FromSeconds(total * 2 / 3));
        Scale2.Text = "−" + Format(TimeSpan.FromSeconds(total / 3));
        UpdatePick();
        if (recordingOnly)
            PickInfo.Text = Loc.Text("Идёт запись в файл. «Стоп» сохранит её", "Recording to file. Click Stop to save.");

        ShowLevels(capturing, s);
    }

    private void ShowLevels(bool on, Core.Settings.AppSettings s)
    {
        GameMeterRow.Visibility = s.CaptureGameAudio ? Visibility.Visible : Visibility.Collapsed;
        MicMeterRow.Visibility = s.CaptureMicrophone ? Visibility.Visible : Visibility.Collapsed;
        var (game, mic) = on ? Services.Engine.AudioLevels : (0f, 0f);
        _gameDb = Smooth(_gameDb, LevelMeter.ToDb(game));
        _micDb = Smooth(_micDb, LevelMeter.ToDb(mic));
        GameMeter.LevelDb = _gameDb;
        MicMeter.LevelDb = _micDb;
        GameDb.Text = DbText(_gameDb);
        MicDb.Text = DbText(_micDb);
    }

    private static double Smooth(double shown, double now) => now > shown ? now : Math.Max(now, shown - 2);

    private static string DbText(double db) =>
        db <= LevelMeter.FloorDb + 0.5 ? Loc.Text("тихо", "silent") : (Loc.English ? $"−{Math.Abs(Math.Round(db)):0} dB" : $"−{Math.Abs(Math.Round(db)):0} дБ");

    // ---------------- Живой кадр и лента ----------------

    private async Task GrabFrameAsync()
    {
        if (_grabbing) return;
        if (Services.Engine.State is EngineState.Stopped or EngineState.CaptureBlocked) return;
        if (Window.GetWindow(this) is not { IsVisible: true, WindowState: not WindowState.Minimized }) return;
        _grabbing = true;
        try
        {
            var image = await LivePreview.GrabAsync(960);
            if (image is null) return;
            FrameImage.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            FrameIdle.Visibility = Visibility.Collapsed;
        }
        finally { _grabbing = false; }
    }

    private void BuildStrip()
    {
        var frames = ReplayFilmstrip.Snapshot();
        // Не больше восьми: на ленте шириной 600 px кадр уже меньше спички
        if (frames.Count > 8) frames = frames.Skip(frames.Count - 8).ToList();
        StripFrames.Children.Clear();
        StripFrames.Columns = Math.Max(1, frames.Count);
        foreach (var frame in frames)
            StripFrames.Children.Add(new Border
            {
                Margin = new Thickness(0, 0, 2, 0),
                Opacity = 0.6,
                Background = new ImageBrush(frame.Image) { Stretch = Stretch.UniformToFill }
            });
        StripEmpty.Visibility = frames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Strip_Down(object sender, MouseButtonEventArgs e)
    {
        if (Services.Engine.State is EngineState.Stopped or EngineState.CaptureBlocked) return;
        _picking = true;
        Strip.CaptureMouse();
        SetPick(e.GetPosition(Strip).X);
    }

    private void Strip_Move(object sender, MouseEventArgs e)
    {
        if (_picking) SetPick(e.GetPosition(Strip).X);
    }

    private void Strip_Up(object sender, MouseButtonEventArgs e)
    {
        _picking = false;
        Strip.ReleaseMouseCapture();
    }

    private void SetPick(double x)
    {
        _pickStart = Math.Clamp(x / Math.Max(1, Strip.ActualWidth), 0, 1);
        UpdatePick();
    }

    /// <summary>Сколько секунд выделено на ленте (от начала выделения до «сейчас»).</summary>
    private int PickSeconds()
    {
        double total = Services.Engine.BufferedDuration.TotalSeconds;
        return (int)Math.Round(total * (1 - _pickStart));
    }

    private void UpdatePick()
    {
        int seconds = PickSeconds();
        bool has = seconds >= 2 && _pickStart < 0.995;
        Pick.Width = has ? Strip.ActualWidth * (1 - _pickStart) : 0;
        SavePick.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SavePick.Content = (Loc.English ? $"Save {Format(TimeSpan.FromSeconds(seconds))}" : $"Сохранить {Format(TimeSpan.FromSeconds(seconds))}");
        PickInfo.Text = has
            ? (Loc.English ? $"Selected the last {Format(TimeSpan.FromSeconds(seconds))}" : $"Выделено {Format(TimeSpan.FromSeconds(seconds))} до текущего момента")
            : Loc.Text("Потяни по ленте, чтобы сохранить только последние секунды", "Drag on the timeline to save only the last few seconds");
    }

    private void SavePick_Click(object sender, RoutedEventArgs e)
    {
        int seconds = PickSeconds();
        if (seconds < 2) return;
        Services.Engine.SaveReplay(seconds);
        _pickStart = 1;
        UpdatePick();
    }

    // ---------------- Последние клипы ----------------

    private async Task LoadRecentAsync()
    {
        int version = ++_recentLoadVersion;
        var s = Services.Settings.Current;
        string root = s.SaveRootPath, shots = s.ScreenshotFolder;
        int take = _recentColumns;
        var all = await Task.Run(() => ClipLibrary.ScanAll(root, shots));
        if (version != _recentLoadVersion) return;
        var items = all.Take(take).ToList();

        _loadedClips = true;
        Recent.ItemsSource = items;
        if (Recent.ItemsPanel is not null)
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (FindPanel(Recent) is UniformGrid grid) grid.Columns = take;
            }, DispatcherPriority.Loaded);
        RecentEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int today = all.Count(i => i.Created.Date == DateTime.Today);
        RecentCount.Text = today > 0 ? (Loc.English ? $"{today} today" : $"сегодня {today}") : "";

        foreach (var item in items) _ = ClipThumbnails.LoadAsync(item);
    }

    private static Panel? FindPanel(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UniformGrid grid) return grid;
            if (FindPanel(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>Перечитать список после сохранения нового клипа.</summary>
    public void ReloadRecent() => _ = LoadRecentAsync();

    // ---------------- Действия ----------------

    private void Master_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleEngine();
        Refresh();
    }

    private void SaveReplay_Click(object sender, RoutedEventArgs e) => Services.Engine.SaveReplay();

    private void Save30_Click(object sender, RoutedEventArgs e) => Services.Engine.SaveReplay(30);

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (Services.Engine.IsRecordingToFile) App.SafeStopRecording();
        else App.SafeStartRecording();
        Refresh();
    }

    private void Go_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page })
            (Window.GetWindow(this) as MainWindow)?.Navigate(page);
    }

    private void AllClips_Click(object sender, RoutedEventArgs e) =>
        (Window.GetWindow(this) as MainWindow)?.Navigate("clips");

    private void Card_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement source) return;
        var card = source as Button ?? FindCard(source) as Button;
        var menu = source.ContextMenu ?? card?.ContextMenu;
        if (menu is null) return;

        var clip = (source.DataContext ?? card?.DataContext) as ClipItem;
        ClipCommands.AddPluginCommands(menu, clip);
        foreach (var element in menu.Items)
        {
            if (element is not FrameworkElement named) continue;
            switch (named.Name)
            {
                case "SelectItem":
                case "ManySeparator":
                case "DeleteManyItem":
                    named.Visibility = Visibility.Collapsed;
                    break;
                case "VegasItem":
                    named.Visibility = clip is { IsScreenshot: false } &&
                                       Core.Saving.Mp4.Mp4Defragment.NeedsVegasFix(clip.FullPath)
                        ? Visibility.Visible : Visibility.Collapsed;
                    break;
            }
        }
    }

    private static DependencyObject? FindCard(DependencyObject? source)
    {
        while (source is not null and not Button) source = VisualTreeHelper.GetParent(source);
        return source;
    }

    /// <summary>
    /// Открываем через explorer.exe, а не напрямую: приложение работает с правами
    /// администратора, а упакованные плееры Windows из такого процесса
    /// активируются криво и жалуются на «файл не найден».
    /// </summary>
    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: ClipItem clip }) return;
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{clip.FullPath}\"")
                { UseShellExecute = true });
        }
        catch { }
    }

    // ---------------- Текст ----------------

    private static string Resolution(int height) => height >= 2160 ? "4K" : $"{height}p";

    private static string Sound(Core.Settings.AppSettings s) =>
        s.CaptureGameAudio && s.CaptureMicrophone ? Loc.Text("Игра и микрофон", "Game and mic")
        : s.CaptureGameAudio ? Loc.Text("Только игра", "Game only")
        : s.CaptureMicrophone ? Loc.Text("Только микрофон", "Mic only") : Loc.Text("Без звука", "Muted");

    private static string LengthWords(int seconds) =>
        seconds < 60 ? (Loc.English ? $"{seconds} sec" : $"{seconds} с") : seconds % 60 == 0 ? (Loc.English ? $"{seconds / 60} min" : $"{seconds / 60} мин") : (Loc.English ? $"{seconds / 60} min {seconds % 60} sec" : $"{seconds / 60} мин {seconds % 60} с");

    private static string Format(TimeSpan span) =>
        span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
}
