using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Aura.Core.Notifications;
using Aura.Core.Settings;
using Aura.Core.SystemIntegration;

namespace Aura.Views;

/// <summary>Настройки приложения. Всё применяется сразу — кнопки «Применить» здесь нет.</summary>
public partial class AppSettingsPage : PageBase
{
    private bool _loading;
    private readonly Button[] _positions = new Button[6];

    /// <summary>Порядок кнопок в сетке 3×2: верх слева → низ справа.</summary>
    private static readonly NotificationPosition?[] PositionOrder =
    [
        NotificationPosition.TopLeft, NotificationPosition.TopCenter, NotificationPosition.TopRight,
        NotificationPosition.BottomLeft, null, NotificationPosition.BottomRight
    ];

    public override string Title => Loc.Text("Приложение", "App");

    public override bool FillsWindow => true;

    public AppSettingsPage()
    {
        InitializeComponent();
        AddTips(Aside, "app");
        HideAsideWhenNarrow(AsideCol, Aside);
        Duration.ValueChanged += Duration_Changed;
        BuildPositions();
        Loaded += (_, _) => Load();
    }

    public override void OnShown() => Load();

    public override void OnLanguageChanged()
    {
        for (int i = 0; i < _positions.Length; i++)
            _positions[i].ToolTip = PositionName(PositionOrder[i]);
        UpdateStatus.Text = "";
        Load();
    }

    private void BuildPositions()
    {
        for (int i = 0; i < PositionOrder.Length; i++)
        {
            // Каждое место — плашка размером с уведомление у своего края экрана,
            // а не заливка всей клетки: так схема похожа на настоящий экран.
            var button = new Button
            {
                Style = (Style)FindResource("PositionCell"),
                Tag = PositionOrder[i],
                IsEnabled = PositionOrder[i] is not null,
                Visibility = PositionOrder[i] is null ? Visibility.Hidden : Visibility.Visible,
                Width = 58,
                Height = 16,
                HorizontalAlignment = (i % 3) switch { 0 => HorizontalAlignment.Left, 1 => HorizontalAlignment.Center, _ => HorizontalAlignment.Right },
                VerticalAlignment = i < 3 ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                ToolTip = PositionName(PositionOrder[i])
            };
            button.Click += Position_Click;
            _positions[i] = button;
            PositionGrid.Children.Add(button);
        }
    }

    private void Load()
    {
        _loading = true;
        var s = Services.Settings.Current;

        SelectTag(LanguageChoice, s.Language.ToString());
        AutoStart.IsChecked = s.AutoStartWithWindows;
        StartInTray.IsChecked = s.StartMinimizedToTray;
        AutoBuffer.IsChecked = s.AutoStartReplayBuffer;

        ShowNotifications.IsChecked = s.ShowNotifications;
        UpdateNotificationOptions();
        Duration.Value = s.NotificationDurationSeconds;
        DurationValue.Text = s.NotificationDurationSeconds.ToString("0.#", Loc.Culture) + Loc.Text(" с", " s");
        MarkOn(Sounds, s.SaveSound.ToString());
        HighlightPosition(s.NotificationPosition);

        MarkOn(Themes, s.Theme.ToString());
        ShowScreenBackdrop();
        SelectTag(Scale, s.UiScale switch
        {
            0 => "0", 0.9 => "0.9", 1 => "1", 1.15 => "1.15", 1.35 => "1.35", _ => "0"
        });

        CheckUpdates.IsChecked = s.CheckForUpdates;
        DriverWatch.IsChecked = s.CheckNvidiaDriver;
        VersionText.Text = (Loc.English ? $"Version {typeof(App).Assembly.GetName().Version?.ToString(3)} · release notes" : $"Версия {typeof(App).Assembly.GetName().Version?.ToString(3)} · что нового");
        // Обновление могли уже найти при запуске — показываем его сразу, вместе
        // с кнопкой установки. Иначе переход по карточке «Есть обновление»
        // приводил на страницу, где ничего про обновление не сказано.
        if (Services.Updates.Available is { } found)
        {
            UpdateStatus.Text = (Loc.English ? $"Version {found.Version} available" : $"Доступна версия {found.Version}");
            UpdateStatus.Foreground = (Brush)FindResource("AccentTxBrush");
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.Tag = found;
        }
        else if (UpdateStatus.Text.Length == 0) UpdateStatus.Text = Loc.Text("Обновлений не искали", "No checks yet");

        ShowThumbCacheSize();
        _loading = false;
    }

    // ---------------- Кэш превью ----------------

    /// <summary>Размер кэша считаем в фоне: это обход папки, иногда на тысячи файлов.</summary>
    private void ShowThumbCacheSize()
    {
        ThumbCacheSize.Text = Loc.Text("считаю…", "calculating…");
        _ = Task.Run(() =>
        {
            long bytes = Core.Library.ClipThumbnails.CacheBytes();
            Dispatcher.BeginInvoke(() => ThumbCacheSize.Text = bytes == 0
                ? Loc.Text("кэш пуст", "cache is empty")
                : (Loc.English ? $"{Core.Storage.ByteSize.Format(bytes)} · thumbnails will be regenerated" : $"{Core.Storage.ByteSize.Format(bytes)}: кадры карточек, соберутся заново"));
        });
    }

    private void ClearThumbs_Click(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(() =>
        {
            Core.Library.ClipThumbnails.ClearCache();
            Dispatcher.BeginInvoke(ShowThumbCacheSize);
        });
    }

    /// <summary>Отметить выбранную кнопку в ряду: Tag="on" включает подсветку стиля.</summary>
    private static void MarkOn(Panel row, string uid)
    {
        foreach (var child in row.Children)
            if (child is Button button) button.Tag = button.Uid == uid ? "on" : null;
    }

    /// <summary>
    /// Фон схемы экрана: настоящий кадр из игры, если он есть. Сначала свежий
    /// кадр из ленты буфера, иначе последний скриншот. Места уведомлений на фоне
    /// игры понятнее, чем на пустом прямоугольнике.
    /// </summary>
    private void ShowScreenBackdrop()
    {
        var frames = ReplayFilmstrip.Snapshot();
        if (frames.Count > 0)
        {
            SetBackdrop(frames[^1].Image);
            return;
        }
        string folder = Services.Settings.Current.ScreenshotFolder;
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                var file = new DirectoryInfo(folder)
                    .EnumerateFiles("*.*", SearchOption.AllDirectories)
                    .Where(f => f.Extension is ".png" or ".jpg" or ".jpeg")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (file is null) return;
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(file.FullName);
                image.DecodePixelWidth = 320;
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                Dispatcher.BeginInvoke(() => SetBackdrop(image));
            }
            catch { }
        });
    }

    private void SetBackdrop(ImageSource image) =>
        PositionScreen.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill, Opacity = 0.75 };

    private static void SelectTag(ItemsControl control, string tag)
    {
        foreach (var item in control.Items)
            if (item is FrameworkElement element && (string?)element.Tag == tag)
            {
                if (control is ListBox list) list.SelectedItem = item;
                if (control is ComboBox combo) combo.SelectedItem = item;
                return;
            }
        if (control is ListBox l) l.SelectedIndex = 0;
        if (control is ComboBox c) c.SelectedIndex = 0;
    }

    // ---------------- Обработчики ----------------

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageChoice.SelectedItem is not ComboBoxItem { Tag: string tag } ||
            !Enum.TryParse<AppLanguage>(tag, out var language) || Services.Settings.Current.Language == language) return;
        Services.Settings.Update(s => s.Language = language, "language");
    }

    private void System_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Services.Settings.Update(s =>
        {
            s.AutoStartWithWindows = AutoStart.IsChecked == true;
            s.StartMinimizedToTray = StartInTray.IsChecked == true;
            s.AutoStartReplayBuffer = AutoBuffer.IsChecked == true;
            s.ShowNotifications = ShowNotifications.IsChecked == true;
            s.CheckForUpdates = CheckUpdates.IsChecked == true;
            s.CheckNvidiaDriver = DriverWatch.IsChecked == true;
        }, "system");
    }

    /// <summary>Общий выключатель уведомлений заодно убирает их настройки с глаз.</summary>
    private void Notifications_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNotificationOptions();
        System_Changed(sender, e);
    }

    private void UpdateNotificationOptions()
    {
        var visible = ShowNotifications.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        NotificationOptions.Visibility = visible;
        PositionPanel.Visibility = visible;
        PreviewPanel.Visibility = visible;
    }

    private static string PositionName(NotificationPosition? position) => position switch
    {
        NotificationPosition.TopLeft => Loc.Text("слева вверху", "top left"),
        NotificationPosition.TopCenter => Loc.Text("сверху по центру", "top center"),
        NotificationPosition.TopRight => Loc.Text("справа вверху", "top right"),
        NotificationPosition.BottomLeft => Loc.Text("слева внизу", "bottom left"),
        NotificationPosition.BottomRight => Loc.Text("справа внизу", "bottom right"),
        _ => ""
    };

    private void Duration_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        DurationValue.Text = Duration.Value.ToString("0.#", Loc.Culture) + Loc.Text(" с", " s");
        if (_loading) return;
        Services.Settings.UpdateDeferred(s => s.NotificationDurationSeconds = Duration.Value, "ui");
    }

    private void Position_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not NotificationPosition position) return;
        Services.Settings.Update(s => s.NotificationPosition = position, "ui");
        HighlightPosition(position);
        Services.Notifications.Show(NotificationKind.ReplayOn, Loc.Text("Уведомления теперь здесь", "Notifications will appear here"));
    }

    private void HighlightPosition(NotificationPosition current)
    {
        for (int i = 0; i < _positions.Length; i++)
        {
            bool active = PositionOrder[i] == current;
            _positions[i].Background = active
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("TrackBrush");
        }
        PositionNote.Text = (Loc.English ? $"Click a position on the display. Current position — {PositionName(current)}." : $"Нажми на место на экране. Сейчас: {PositionName(current)}.");
    }

    private void Sound_Click(object sender, RoutedEventArgs e)
    {
        var sound = Enum.Parse<SaveSound>(((Button)sender).Uid);

        string? customPath = null;
        if (sound == SaveSound.Custom)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.Text("Звук сохранения", "Save sound"),
                Filter = Loc.Text("Звук (*.wav)|*.wav", "Audio (*.wav)|*.wav")
            };
            if (dialog.ShowDialog() == true)
                customPath = dialog.FileName;
            else return;
        }

        Services.Settings.Update(s =>
        {
            s.SaveSound = sound;
            if (customPath is not null) s.CustomSaveSoundPath = customPath;
        }, "ui");
        MarkOn(Sounds, sound.ToString());
        PlaySound_Click(sender, e);
    }

    private void PlaySound_Click(object sender, RoutedEventArgs e)
    {
        var s = Services.Settings.Current;
        NotificationSounds.Play(s.SaveSound, s.CustomSaveSoundPath);
    }

    private void DemoReplay_Click(object sender, RoutedEventArgs e) =>
        Services.Notifications.Show(NotificationKind.Saved, Loc.Text("Повтор сохранён, 3:00", "Replay saved, 3:00"), Loc.Text("Counter-Strike 2, 214 МБ", "Counter-Strike 2, 214 MB"));

    private void DemoShot_Click(object sender, RoutedEventArgs e) =>
        Services.Notifications.Show(NotificationKind.Screenshot, Loc.Text("Скриншот сохранён", "Screenshot saved"), Loc.Text("2560×1440, 4,1 МБ", "2560×1440, 4.1 MB"));

    private void DemoError_Click(object sender, RoutedEventArgs e) =>
        Services.Notifications.Show(NotificationKind.Warning, Loc.Text("Повтор не включён: нет места", "Replay off · disk full"),
                                    Loc.Text("На диске E: осталось 1,2 ГБ. Освободи место или смени папку", "Drive E has 1.2 GB left. Free space or change folders."));

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        var theme = Enum.Parse<AppTheme>(((Button)sender).Uid);
        MarkOn(Themes, theme.ToString());
        Services.Settings.Update(s => s.Theme = theme, "ui");
        App.ApplyTheme(theme);
    }

    private void Scale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Scale.SelectedItem is not ListBoxItem item) return;
        double value = double.Parse((string)item.Tag, System.Globalization.CultureInfo.InvariantCulture);
        Services.Settings.Update(s => s.UiScale = value, "ui");
        (Window.GetWindow(this) as MainWindow)?.ApplyUiScale(value);
    }

    // ---------------- Обновления ----------------

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        UpdateStatus.ClearValue(TextBlock.ForegroundProperty);
        UpdateStatus.Text = Loc.Text("Проверяю…", "Checking…");
        try
        {
            var info = await Services.Updates.CheckAsync(manual: true);
            if (info is null)
            {
                UpdateStatus.Text = (Loc.English ? $"Up to date · {UpdateService.CurrentVersion.ToString(3)} · {DateTime.Now:HH:mm:ss}" : $"Установлена последняя версия {UpdateService.CurrentVersion.ToString(3)} · {DateTime.Now:HH:mm:ss}");
                InstallButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                UpdateStatus.Text = (Loc.English ? $"Version {info.Version} available" : $"Доступна версия {info.Version}");
                UpdateStatus.Foreground = (Brush)FindResource("AccentTxBrush");
                InstallButton.Visibility = Visibility.Visible;
                InstallButton.Tag = info;
            }
        }
        catch (Exception ex) { UpdateStatus.Text = Loc.Text("Не удалось проверить: ", "Check failed · ") + ex.Message; }
        finally { CheckButton.IsEnabled = true; }
    }

    /// <summary>
    /// Начать установку сразу, без второго клика.
    ///
    /// Зовётся из карточки «Есть обновление» в боковой колонке: она уже подписана
    /// «Нажми, чтобы поставить», и требовать после неё ещё одного нажатия по
    /// «Обновить» на открывшейся странице — обманывать эту подпись.
    /// Если обновления нет или установка уже идёт, ничего не делаем.
    /// </summary>
    public void StartInstall()
    {
        if (InstallButton.Visibility != Visibility.Visible || !InstallButton.IsEnabled) return;
        Install_Click(InstallButton, new RoutedEventArgs());
    }

    /// <summary>Все прошлые изменения, от новой версии к старой.</summary>
    private void Version_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        Dialogs.ShowChangelog(Core.SystemIntegration.Changelog.Entries);

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (InstallButton.Tag is not Core.SystemIntegration.UpdateInfo info) return;

        InstallButton.IsEnabled = false;
        UpdateProgress.Visibility = Visibility.Visible;
        try
        {
            var progress = new Progress<double>(value => UpdateProgress.Value = value);

            // Установщик приезжает под замком и остаётся под ним до Process.Start:
            // подменить проверенный файл между проверкой и запуском нельзя.
            // LaunchInstaller снимает замок сам, поэтому using — только на случай,
            // когда до запуска дело не дошло.
            using var installer = await Services.Updates.DownloadAsync(info, progress);

            // Установщик сам погасит приложение, обновит файлы и запустит новую версию
            string? root = Core.SystemIntegration.UpdateService.InstallRoot;
            // В фоне: запуск ждёт до 2.5 с, не упал ли установщик сразу
            if (root is null || !await Task.Run(() => Core.SystemIntegration.UpdateService.LaunchInstaller(installer, root)))
                throw new InvalidOperationException(Loc.Text("не удалось запустить установщик. Скачай его вручную: ", "Could not start the installer. Download it manually from ") +
                                                    "github.com/Rizen1322/InstantReplay/releases");

            // Закрываемся сами и штатно, настройки сохраняются. Идущая запись в
            // файл при этом выбрасывается: человек сам нажал «Обновить».
            Services.Engine.DiscardRecordingForExit();
            (Application.Current as App)?.ExitApp();
        }
        catch (Exception ex)
        {
            UpdateStatus.Text = Loc.Text("Не удалось обновить: ", "Update failed · ") + ex.Message;
            UpdateProgress.Visibility = Visibility.Collapsed;
            InstallButton.IsEnabled = true;
        }
    }

    // ---------------- Обслуживание ----------------

    private void OpenLogs_Click(object sender, RoutedEventArgs e) =>
        Open(Path.Combine(SettingsManager.Dir, "logs"));

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        Open(Path.Combine(SettingsManager.Dir, "settings.json"));

    private static void Open(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Ask(Loc.Text("Сбросить настройки?", "Reset settings?"),
                Loc.Text("Все настройки вернутся к исходным. Клипы и скриншоты останутся на месте.", "All settings will return to their defaults. Clips and screenshots will be kept."), Loc.Text("Сбросить", "Reset"))) return;

        Services.Settings.Reset();
        (Window.GetWindow(this) as MainWindow)?.RevertAllPending();
        App.ApplyTheme(Services.Settings.Current.Theme);
        (Window.GetWindow(this) as MainWindow)?.ApplyUiScale(Services.Settings.Current.UiScale);
        Load();
    }
}
