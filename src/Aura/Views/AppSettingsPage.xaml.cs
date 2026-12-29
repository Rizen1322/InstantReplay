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
    private int _visit;
    private readonly Brush _defaultBackdrop;
    private readonly Func<long> _measureThumbnails;
    private readonly Func<ImageSource?> _latestFrame;
    private Task<long>? _thumbnailSize;
    private readonly Button[] _positions = new Button[6];

    /// <summary>Порядок кнопок в сетке 3×2: верх слева → низ справа.</summary>
    private static readonly NotificationPosition?[] PositionOrder =
    [
        NotificationPosition.TopLeft, NotificationPosition.TopCenter, NotificationPosition.TopRight,
        NotificationPosition.BottomLeft, null, NotificationPosition.BottomRight
    ];

    public override string Title => Loc.Text("Приложение", "App");

    public override bool FillsWindow => true;

    public AppSettingsPage() : this(Core.Library.ClipThumbnails.CacheBytes,
        () => ReplayFilmstrip.Snapshot().LastOrDefault()?.Image) { }

    internal AppSettingsPage(Func<long> measureThumbnails, Func<ImageSource?> latestFrame)
    {
        InitializeComponent();
        _measureThumbnails = measureThumbnails;
        _latestFrame = latestFrame;
        _defaultBackdrop = PositionScreen.Background;
        AddTips(Aside, "app");
        HideAsideWhenNarrow(AsideCol, Aside);
        Duration.ValueChanged += Duration_Changed;
        BuildPositions();
    }

    public override void OnShown()
    {
        _visit++;
        Load();
        ShowScreenBackdrop();
        _ = ShowThumbCacheSizeAsync();
    }

    public override void OnHidden()
    {
        _visit++;
        PositionScreen.Background = _defaultBackdrop;
    }

    public override void OnLanguageChanged()
    {
        for (int i = 0; i < _positions.Length; i++)
            _positions[i].ToolTip = PositionName(PositionOrder[i]);
        UpdateStatus.Text = "";
        if (IsPageActive) Load();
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
        UpdateStartupStatus();
        StartInTray.IsChecked = s.StartMinimizedToTray;
        AutoBuffer.IsChecked = s.AutoStartReplayBuffer;

        ShowNotifications.IsChecked = s.ShowNotifications;
        UpdateNotificationOptions();
        Duration.Value = s.NotificationDurationSeconds;
        DurationValue.Text = s.NotificationDurationSeconds.ToString("0.#", Loc.Culture) + Loc.Text(" с", " s");
        MarkOn(Sounds, s.SaveSound.ToString());
        HighlightPosition(s.NotificationPosition);

        MarkOn(Themes, s.Theme.ToString());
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
        if (Services.Updates.Available is { } found) ShowAvailableUpdate(found);
        else if (UpdateStatus.Text.Length == 0) UpdateStatus.Text = Loc.Text("Обновлений не искали", "No checks yet");
        _loading = false;
    }

    // ---------------- Кэш превью ----------------

    /// <summary>Размер кэша считаем в фоне: это обход папки, иногда на тысячи файлов.</summary>
    private async Task ShowThumbCacheSizeAsync()
    {
        int visit = _visit;
        ThumbCacheSize.Text = Loc.Text("считаю…", "calculating…");
        var pending = _thumbnailSize is { IsCompleted: false } current ? current :
            _thumbnailSize = Task.Run(_measureThumbnails);
        try
        {
            long bytes = await pending;
            if (_visit != visit || pending != _thumbnailSize) return;
            ThumbCacheSize.Text = bytes == 0 ? Loc.Text("кэш пуст", "cache is empty")
                : (Loc.English ? $"{Core.Storage.ByteSize.Format(bytes)} · thumbnails will be regenerated" : $"{Core.Storage.ByteSize.Format(bytes)}: кадры карточек, соберутся заново");
        }
        catch (Exception ex)
        {
            if (_visit != visit || pending != _thumbnailSize) return;
            Core.Logging.Log.Warn("UI", $"Подсчёт кэша: {ex.Message}");
            ThumbCacheSize.Text = Loc.Text("размер недоступен", "size unavailable");
        }
    }

    private async void ClearThumbs_Click(object sender, RoutedEventArgs e)
    {
        try { await Task.Run(Core.Library.ClipThumbnails.ClearCache); }
        catch (Exception ex) { Core.Logging.Log.Warn("UI", $"Очистка кэша: {ex.Message}"); }
        _thumbnailSize = null;
        if (IsPageActive) await ShowThumbCacheSizeAsync();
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
        if (_latestFrame() is { } frame)
        {
            SetBackdrop(frame);
            return;
        }
        int visit = _visit;
        string folder = Services.Settings.Current.ScreenshotFolder;
        _ = Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                FileInfo? file = null;
                foreach (var candidate in new DirectoryInfo(folder).EnumerateFiles("*", options))
                {
                    if (Volatile.Read(ref _visit) != visit) return;
                    if (candidate.Extension.ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg")) continue;
                    if (file is null || candidate.LastWriteTimeUtc > file.LastWriteTimeUtc) file = candidate;
                }
                if (file is null) return;
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(file.FullName);
                image.DecodePixelWidth = 320;
                image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                Dispatcher.BeginInvoke(() => { if (_visit == visit) SetBackdrop(image); });
            }
            catch (Exception ex) { Core.Logging.Log.Warn("UI", $"Фон уведомлений: {ex.Message}"); }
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

    internal void UpdateStartupStatus()
    {
        bool wanted = Services.Settings.Current.AutoStartWithWindows;
        AutoStart.IsChecked = StartupManager.Actual ?? wanted;
        StartupWarning.Visibility = StartupManager.Error is null ? Visibility.Collapsed : Visibility.Visible;
        StartupWarning.Text = StartupManager.Error is not { } error ? "" :
            (StartupManager.Actual is null
                ? Loc.Text("Не удалось проверить автозапуск. ", "Startup status unavailable. ")
                : Loc.Text("Не удалось изменить автозапуск. ", "Startup change failed. ")) +
            (wanted ? Loc.Text("Выбрано включение. ", "Requested on. ") : Loc.Text("Выбрано отключение. ", "Requested off. ")) + error;
    }

    private void System_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Services.Settings.Update(s =>
        {
            if (ReferenceEquals(sender, AutoStart)) s.AutoStartWithWindows = AutoStart.IsChecked == true;
            s.StartMinimizedToTray = StartInTray.IsChecked == true;
            s.AutoStartReplayBuffer = AutoBuffer.IsChecked == true;
            s.ShowNotifications = ShowNotifications.IsChecked == true;
            s.CheckForUpdates = CheckUpdates.IsChecked == true;
            s.CheckNvidiaDriver = DriverWatch.IsChecked == true;
        }, "system");
        UpdateStartupStatus();
    }

    /// <summary>Общий выключатель уведомлений заодно убирает их настройки с глаз.</summary>
    private void Notifications_Changed(object sender, RoutedEventArgs e)
    {
        UpdateNotificationOptions();
        if (!_loading) Services.Settings.Update(s => s.ShowNotifications = ShowNotifications.IsChecked == true,
            "notifications");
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
        Services.Settings.UpdateDeferred(s => s.NotificationDurationSeconds = Duration.Value, "notifications");
    }

    private void Position_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is not NotificationPosition position) return;
        Services.Settings.Update(s => s.NotificationPosition = position, "notifications");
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
        }, "notifications");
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
        if (theme == Services.Settings.Current.Theme) return;
        MarkOn(Themes, theme.ToString());
        Services.Settings.Update(s => s.Theme = theme, "ui");
    }

    private void Scale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || Scale.SelectedItem is not ListBoxItem item) return;
        double value = double.Parse((string)item.Tag, System.Globalization.CultureInfo.InvariantCulture);
        if (value != Services.Settings.Current.UiScale) Services.Settings.Update(s => s.UiScale = value, "scale");
    }

    // ---------------- Обновления ----------------

    internal void ShowAvailableUpdate(UpdateInfo found, bool manual = false)
    {
        if (UpdateProgress.Visibility == Visibility.Visible || (!manual && !CheckButton.IsEnabled)) return;
        UpdateStatus.Text = UpdateAvailableText(found.Version);
        UpdateStatus.Foreground = (Brush)FindResource("AccentTxBrush");
        InstallButton.Visibility = Visibility.Visible;
        InstallButton.Tag = found;
    }

    private static string UpdateAvailableText(string version) => Loc.English
        ? $"Version {version} available. Aura will restart to install it."
        : $"Доступна версия {version}. Для установки Aura перезапустится.";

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
                InstallButton.Tag = null;
            }
            else ShowAvailableUpdate(info, manual: true);
            (Window.GetWindow(this) as MainWindow)?.RefreshUpdateCard();
        }
        catch (Exception ex) { UpdateStatus.Text = Loc.Text("Не удалось проверить: ", "Check failed · ") + ex.Message; }
        finally { CheckButton.IsEnabled = true; }
    }

    /// <summary>
    /// Начать установку сразу, без второго клика.
    ///
    /// Зовётся из карточки «Есть обновление» в боковой колонке: она уже подписана
    /// «Обновить и перезапустить», и требовать после неё ещё одного нажатия по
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
            string busy = Loc.Text("Завершите запись или сохранение файла и повторите.",
                                   "Finish recording or saving and try again.");
            if (!App.Installation.CanInstall) throw new InvalidOperationException(busy);
            string? root = Core.SystemIntegration.UpdateService.InstallRoot;
            if (root is null)
                throw new InvalidOperationException(Loc.Text(
                    "Не найдена папка установки Aura.", "Could not locate the Aura installation folder."));

            string app = Path.Combine(root, "app");
            void CheckStorageFolders()
            {
                var settings = Services.Settings.Current;
                if (Core.SystemIntegration.InstallLocation.IsInside(settings.ConfiguredSaveRootPath, app) ||
                    Core.SystemIntegration.InstallLocation.IsInside(settings.ScreenshotFolder, app))
                    throw new IOException(Loc.Text(
                        "Перенесите записи и снимки из папки приложения и выберите новые папки в настройках.",
                        "Move recordings and screenshots outside the application folder and select new folders in Settings."));
            }
            CheckStorageFolders();
            var progress = new Progress<double>(value => UpdateProgress.Value = value);
            UpdateStatus.Text = Loc.Text("Скачивание. Перед установкой Aura закроется.",
                                         "Downloading. Aura will close before installation.");
            using var installer = await Services.Updates.DownloadAsync(info, progress);
            CheckStorageFolders();
            UpdateStatus.Text = Loc.Text("Ожидание установщика…", "Waiting for the installer…");
            // Пока шло скачивание, могла начаться запись. Повторно проверяем
            // состояние уже под той же блокировкой, что и команды старта записи.
            if (!await App.Installation.TryLaunchAsync(() => Task.Run(() =>
                    Core.SystemIntegration.UpdateService.LaunchInstallerAsync(installer, root))))
                throw new InvalidOperationException(busy);
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn("Update", $"Установка обновления: {ex}");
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
            string args = Directory.Exists(path) ? $"\"{path}\"" :
                File.Exists(path) ? $"/select,\"{path}\"" :
                throw new FileNotFoundException(Loc.Text("Файл или папка пока не созданы.", "The file or folder does not exist yet."));
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn("UI", $"Открытие папки настроек: {ex.Message}");
            Dialogs.Say(Loc.Text("Не удалось открыть папку", "Could not open folder"), ex.Message);
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Ask(Loc.Text("Сбросить настройки?", "Reset settings?"),
                Loc.Text("Все настройки вернутся к исходным. Клипы и скриншоты останутся на месте.", "All settings will return to their defaults. Clips and screenshots will be kept."), Loc.Text("Сбросить", "Reset"))) return;

        Services.Settings.Reset();
        (Window.GetWindow(this) as MainWindow)?.RevertAllPending();
        Load();
    }
}
