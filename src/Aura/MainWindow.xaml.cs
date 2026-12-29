using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Aura.Core.Engine;
using Aura.Core.Settings;
using Aura.Views;

namespace Aura;

public partial class MainWindow : Window
{
    /// <summary>Ниже этой ширины боковая колонка сворачивается в иконки.</summary>
    private const double CompactWidth = 880;

    private readonly Dictionary<string, PageBase> _pages = new();

    /// <summary>С какого раздела открыться (аргумент --page для отладки вёрстки).</summary>
    public string StartPage { get; set; } = "overview";

    /// <summary>
    /// Закрытие окна прячет его в трей, а не уничтожает.
    ///
    /// Крестик в шапке приложения и так звал Hide(), но у окна есть и другие пути
    /// закрытия — Alt+F4, системное меню, «Закрыть» на панели задач. По ним окно
    /// закрывалось по-настоящему, приложение продолжало жить в трее, а следующий
    /// клик по иконке звал Show() у закрытого окна и ронял процесс:
    /// «Cannot set Visibility or call Show after a Window has closed».
    ///
    /// Выйти по-настоящему можно через меню трея — оно зовёт App.ExitApp,
    /// который завершает процесс, не полагаясь на закрытие окна.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }
    private PageBase? _current;
    private string _currentKey = "";

    public MainWindow()
    {
        InitializeComponent();
        VideoFileDrop.Attach(this, VideoFileDrop.Open);

        SizeChanged += (_, _) =>
        {
            UpdateCompact();
            UpdateApplyBarMargin();
        };
        SourceInitialized += (_, _) => RoundCorners();
        StateChanged += (_, _) =>
        {
            UpdateMaximizedPadding();
            SyncActivity();
        };

        ApplyUiScale(Services.Settings.Current.UiScale);

        _statusTick.Tick += (_, _) => SyncMaster();
        IsVisibleChanged += (_, _) => SyncActivity();
        Closed += (_, _) => SetActivity(false);
        Activated += (_, _) => SnowLayer.SetActive(ContentActive);
        Deactivated += (_, _) => SnowLayer.SetActive(false);
        Loaded += (_, _) =>
        {
            if (!IsCompact) Side.Width = WantedSideWidth;
            if (_current is null) Navigate(StartPage);
            SyncActivity();
        };
    }

    private bool ContentActive => IsLoaded && IsVisible && WindowState != WindowState.Minimized;

    private void SyncActivity() => SetActivity(ContentActive);

    private void SetActivity(bool active)
    {
        if (active && !_statusTick.IsEnabled)
        {
            Services.Engine.StateChanged += OnStateChanged;
            Services.Engine.RecordingChanged += OnRecordingChanged;
            Services.Storage.StatsChanged += OnStatsChanged;
            Services.Settings.Changed += OnSettingsChanged;
            Services.Settings.PersistenceChanged += OnPersistenceChanged;
            _statusTick.Start();
            SnowToggle.IsChecked = Services.Settings.Current.SnowEnabled;
            ApplyUiScale(Services.Settings.Current.UiScale);
            SyncMaster();
            ShowDisk(Services.Storage.GetStats());
            UpdateApplyBar();
            RefreshUpdateCard();
        }
        else if (!active && _statusTick.IsEnabled)
        {
            _statusTick.Stop();
            Services.Engine.StateChanged -= OnStateChanged;
            Services.Engine.RecordingChanged -= OnRecordingChanged;
            Services.Storage.StatsChanged -= OnStatsChanged;
            Services.Settings.Changed -= OnSettingsChanged;
            Services.Settings.PersistenceChanged -= OnPersistenceChanged;
        }
        SnowLayer.SetActive(active && IsActive);
        _current?.SetActive(active);
    }

    // При скрытии часть вызовов уже может находиться в очереди Dispatcher.
    // При следующем показе читаем актуальные значения целиком.
    private void OnStateChanged(EngineState _) => Services.Ui.Enqueue(SyncVisibleStatus);
    private void OnRecordingChanged(bool _) => Services.Ui.Enqueue(SyncVisibleStatus);
    private void SyncVisibleStatus() { if (ContentActive) SyncMaster(); }
    private void OnStatsChanged(Core.Storage.StorageStats stats) =>
        Dispatcher.BeginInvoke(() => { if (ContentActive) ShowDisk(stats); });
    private void OnSettingsChanged(string group)
    {
        if (group is "" or "snow")
            Services.Ui.Enqueue(() => { if (ContentActive) SnowToggle.IsChecked = Services.Settings.Current.SnowEnabled; });
        if (group is "" or "scale")
            Services.Ui.Enqueue(() => { if (ContentActive) ApplyUiScale(Services.Settings.Current.UiScale); });
    }
    private void OnPersistenceChanged() =>
        Services.Ui.Enqueue(() => { if (ContentActive) UpdateApplyBar(); });

    // ---------------- Окно ----------------

    /// <summary>Скруглённые углы Windows 11 (на Windows 10 вызов просто игнорируется).</summary>
    private void RoundCorners()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int round = 2; // DWMWCP_ROUND
            int result = Core.Interop.NativeMethods.DwmSetWindowAttribute(
                hwnd, Core.Interop.NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            if (result < 0) System.Diagnostics.Debug.WriteLine($"DWM отказал в скруглении окна: 0x{result:X8}");
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Скругление окна: {ex.Message}"); }
    }

    /// <summary>В развёрнутом окне рамка уезжает за экран — компенсируем полями.</summary>
    private void UpdateMaximizedPadding() =>
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);

    private void Toolbar_Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { Maximize_Click(sender, e); return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void SnowToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = SnowToggle.IsChecked == true;
        Services.Settings.Update(settings => settings.SnowEnabled = enabled, "snow");
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>Крестик прячет окно в трей: запись продолжается, приложение живёт дальше.</summary>
    private void Close_Click(object sender, RoutedEventArgs e) => Hide();

    // ---------------- Масштаб и компактность ----------------

    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact), typeof(bool), typeof(MainWindow), new PropertyMetadata(false));
    public bool IsCompact { get => (bool)GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }

    /// <summary>Границы ширины колонки: уже — не помещаются подписи, шире — отъедает страницу.</summary>
    private const double MinSideWidth = 180, MaxSideWidth = 360;

    /// <summary>
    /// Ширина развёрнутой колонки из настроек, приведённая к допустимой. 236 —
    /// ширина прежнего оформления по умолчанию: её не трогали руками, значит
    /// берём ширину нового (208).
    /// </summary>
    private static double WantedSideWidth
    {
        get
        {
            double width = Services.Settings.Current.SidebarWidth;
            if (Math.Abs(width - 236) < 0.5) width = 208;
            return Math.Clamp(width, MinSideWidth, MaxSideWidth);
        }
    }

    private void UpdateCompact()
    {
        bool compact = ActualWidth / UiScale.ScaleX < CompactWidth;
        if (compact == IsCompact) return;
        IsCompact = compact;

        SideGrip.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Side.BeginAnimation(WidthProperty,
            new DoubleAnimation(compact ? 64 : WantedSideWidth, TimeSpan.FromSeconds(0.32))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        // В свёрнутой колонке поля ужимаются: иначе переключатель шириной 44 px
        // не помещался в 64 px колонки и обрезался краем окна.
        SideContent.Margin = compact ? new Thickness(8, 12, 8, 10) : new Thickness(10, 12, 10, 12);
        UpdateCardBox.Padding = compact ? new Thickness(6) : new Thickness(10, 8, 10, 8);
        Dispatcher.BeginInvoke(MoveIndicator, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Масштаб интерфейса. 0 — подобрать по монитору: на Full HD обычный,
    /// на 2K крупнее, на 4K ещё крупнее. В WPF это масштаб корневого элемента,
    /// поэтому меняется всё сразу и ничего не разъезжается.
    /// </summary>
    public void ApplyUiScale(double scale)
    {
        double value = scale > 0 ? scale : AutoScale();
        if (UiScale.ScaleX == value && UiScale.ScaleY == value) return;
        UiScale.ScaleX = UiScale.ScaleY = value;
        UpdateCompact();
        UpdateApplyBarMargin();
    }

    private static double AutoScale()
    {
        double height = SystemParameters.PrimaryScreenHeight;   // уже с учётом системного DPI
        return height switch
        {
            >= 1900 => 1.35,   // 4K без масштабирования Windows
            >= 1300 => 1.15,   // 2K
            <= 800  => 0.9,    // ноутбучные 1366×768 и подобные
            _       => 1.0
        };
    }

    // ---------------- Ширина боковой колонки ----------------

    private void SideGrip_Drag(object sender, DragDeltaEventArgs e)
    {
        if (IsCompact) return;

        // Анимацию сначала снимаем: она держит Width своим значением, и присвоение
        // из кода на ней бы просто не отразилось.
        Side.BeginAnimation(WidthProperty, null);
        Side.Width = Math.Clamp(Side.Width + e.HorizontalChange, MinSideWidth, MaxSideWidth);
        UpdateApplyBarMargin();
        Dispatcher.BeginInvoke(MoveIndicator, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Сохраняем в конце перетаскивания, а не на каждый пиксель движения.</summary>
    private void SideGrip_Done(object sender, DragCompletedEventArgs e)
    {
        Services.Settings.Update(s => s.SidebarWidth = Side.Width, "layout");
    }

    // ---------------- Навигация ----------------

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string key }) Navigate(key);
    }

    public void Navigate(string key)
    {
        // Отметку синхронизируем ДО раннего выхода: разделы лежат в двух панелях,
        // это две независимые группы переключателей, и нажатие в одной не снимает
        // отметку в другой. Если уйти отсюда раньше, подсветка останется на чужом.
        SyncNavChecks(key);
        if (_currentKey == key) { MoveIndicator(); return; }

        if (!_pages.TryGetValue(key, out var page))
        {
            try
            {
                page = key switch
                {
                    "overview" => new OverviewPage(),
                    "clips" => new ClipsPage(),
                    "capture" => new CapturePage(),
                    "audio" => new AudioPage(),
                    "keys" => new KeysPage(),
                    "plugins" => new PluginsPage(),
                    "files" => new FilesPage(),
                    "app" => new AppSettingsPage(),
                    "system" => new SystemPage(),
                    _ => new OverviewPage()
                };
            }
            catch (Exception ex)
            {
                // Раздел не должен падать молча в пустой экран: пишем в лог и
                // показываем, что именно сломалось.
                Core.Logging.Log.Error("UI", ex);
                page = new BrokenPage(key, ex);
            }
            _pages[key] = page;
        }

        _current?.SetActive(false);
        _current = page;
        _currentKey = key;

        Scroll.VerticalScrollBarVisibility = page.FillsWindow ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        PageHost.Content = page;
        ToolTitle.Text = page.Title;
        ToolActions.Children.Clear();
        foreach (var action in page.ToolbarActions) ToolActions.Children.Add(action);
        Scroll.ScrollToTop();
        page.SetActive(ContentActive);
        UpdateApplyBar();

        // Страница въезжает снизу с лёгким проявлением
        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.28)));
        PageShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(10, 0, TimeSpan.FromSeconds(0.42))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        SyncNavChecks(key);
        Dispatcher.BeginInvoke(MoveIndicator, System.Windows.Threading.DispatcherPriority.Loaded);
        UpdateToolbarTitle();
    }

    internal void RefreshLanguage()
    {
        foreach (var page in _pages.Values) page.OnLanguageChanged();
        if (_current != null)
        {
            ToolTitle.Text = _current.Title;
            ToolActions.Children.Clear();
            foreach (var action in _current.ToolbarActions) ToolActions.Children.Add(action);
        }
        if (ContentActive)
        {
            SyncMaster();
            ShowDisk(Services.Storage.GetStats());
            RefreshUpdateCard();
            UpdateApplyBar();
        }
    }

    private void SyncNavChecks(string key)
    {
        foreach (var button in NavButtons())
            button.IsChecked = (string?)button.Tag == key;
    }

    private IEnumerable<RadioButton> NavButtons() =>
        Nav1.Children.OfType<RadioButton>().Concat(Nav2.Children.OfType<RadioButton>());

    /// <summary>
    /// Подсветка активного раздела переезжает, а не мигает.
    ///
    /// Плашка одна на всю колонку, поэтому подсвеченным может быть ровно один
    /// раздел — даже если отметка почему-то осталась на двух переключателях.
    /// Координата считается относительно NavArea: в неё входят и заголовки групп,
    /// так что плашка спокойно переезжает из «Главного» в «Настройку».
    /// </summary>
    private void MoveIndicator()
    {
        var active = NavButtons().FirstOrDefault(b => b.IsChecked == true);
        if (active is null)
        {
            // Именно анимацией: локальное значение анимация бы перекрыла
            Indicator.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromSeconds(0.15)));
            return;
        }

        active.BringIntoView();
        double y = active.TranslatePoint(new Point(0, 0), NavArea).Y;
        if (Indicator.Opacity < 0.5)
        {
            IndicatorShift.BeginAnimation(TranslateTransform.YProperty, null);
            IndicatorShift.Y = y;
            Indicator.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromSeconds(0.2)));
        }
        else
        {
            IndicatorShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(y, TimeSpan.FromSeconds(0.4))
                { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 } });
        }
    }

    // ---------------- Панель несохранённых изменений ----------------

    /// <summary>Страницы с неприменёнными правками, в порядке правки.</summary>
    private readonly List<PageBase> _pendingPages = [];
    private bool _applying;

    /// <summary>
    /// Страница сообщает о своих неприменённых правках. Плашка одна на окно и живёт
    /// дольше страницы: ушёл в другой раздел, а правки «Видео» остались и видны
    /// внизу. Раньше плашка пряталась при переходе, а при возврате страница
    /// перечитывала настройки, и правки молча пропадали.
    /// </summary>
    public void SetPending(PageBase page, bool pending)
    {
        _pendingPages.Remove(page);
        if (pending) _pendingPages.Add(page);
        UpdateApplyBar();
    }

    private void UpdateApplyBarMargin()
    {
        double sideWidth = Side.ActualWidth > 0 ? Side.ActualWidth : double.IsNaN(Side.Width) ? 208 : Side.Width;
        double pageWidth = Scroll.ActualWidth > 0 ? Scroll.ActualWidth : ActualWidth / Math.Max(0.1, UiScale.ScaleX) - sideWidth;
        bool hasAside = _current is CapturePage or AudioPage or FilesPage && pageWidth >= 820;
        ApplyBar.Margin = new Thickness(0, 0, hasAside ? 300 : 0, 18);
    }

    private void UpdateApplyBar()
    {
        UpdateApplyBarMargin();
        if (_applying) return;
        var settings = Services.Settings;
        bool failedSave = settings.LastWriteError is not null;
        bool failedApply = settings.LastApplyError is not null;
        ApplyRevert.Visibility = _pendingPages.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyOk.Content = failedSave || failedApply ? Loc.Text("Повторить", "Retry") : Loc.Text("Применить", "Apply");
        ApplyText.ToolTip = settings.LastWriteError ?? settings.LastApplyError;
        if (failedSave || failedApply)
        {
            ApplyText.Text = settings.ReadFailed
                ? Loc.Text("Профиль не прочитан", "Could not read settings")
                : failedSave ? Loc.Text("Настройки не сохранены", "Settings not saved")
                : Loc.Text("Настройки не применены", "Settings not applied");
            ShowApplyBar();
            return;
        }
        if (_pendingPages.Count == 0) { HideApplyBar(); return; }

        var names = _pendingPages.Select(p => $"«{p.Title}»").ToList();
        bool here = _pendingPages.Count == 1 && ReferenceEquals(_pendingPages[0], _current);
        ApplyText.Text = here ? Loc.Text("Изменения ещё не применены", "You have unapplied changes")
            : names.Count == 1 ? (Loc.English ? $"Unapplied changes in {names[0]}" : $"Не применены изменения в {names[0]}")
            : (Loc.English ? $"Unapplied changes in {string.Join(" and ", names)}" : $"Не применены изменения в {string.Join(" и ", names)}");
        ShowApplyBar();
    }

    /// <summary>Показать плашку «есть несохранённое» внизу окна.</summary>
    private void ShowApplyBar()
    {
        if (ApplyBar.Visibility == Visibility.Visible && ApplyBar.Opacity > 0.5) return;
        ApplyBar.Visibility = Visibility.Visible;
        ApplyBar.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromSeconds(0.25)));
        ApplyShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, TimeSpan.FromSeconds(0.45))
            { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 } });
    }

    private void HideApplyBar()
    {
        if (ApplyBar.Visibility != Visibility.Visible) return;

        var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.2));
        fade.Completed += (_, _) => { if (ApplyBar.Opacity < 0.05) ApplyBar.Visibility = Visibility.Collapsed; };
        ApplyBar.BeginAnimation(OpacityProperty, fade);
        ApplyShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(90, TimeSpan.FromSeconds(0.3)));
    }

    private async void ApplyOk_Click(object sender, RoutedEventArgs e)
    {
        if (_applying) return;
        var settings = Services.Settings;
        if (settings.ReadFailed && !Dialogs.Ask(
            Loc.Text("Перечитать профиль?", "Reload settings?"),
            Loc.Text("Несохранённые изменения в памяти заменятся значениями с диска.",
                     "Unsaved changes in memory will be replaced with the values on disk."))) return;
        using var saving = App.Installation.TryBeginWrite();
        if (saving is null) return;
        var pages = _pendingPages.ToArray();
        _applying = true;
        ApplyOk.IsEnabled = ApplyRevert.IsEnabled = false;
        ApplyText.Text = Loc.Text("Применяю настройки…", "Applying settings…");
        try
        {
            if (settings.ReadFailed)
            {
                await Task.Run(() =>
                {
                    settings.Load();
                    if (!settings.ReadFailed) settings.NotifyChanged("");
                });
                if (!settings.ReadFailed) RevertAllPending();
                return;
            }
            if (pages.Length == 0)
            {
                var retry = await settings.RetryFailedAsync();
                if (_current is AppSettingsPage page) page.UpdateStartupStatus();
                if (!retry.Succeeded) ReportFailure();
                return;
            }

            var video = pages.OfType<CapturePage>().SingleOrDefault();
            var audio = pages.OfType<AudioPage>().SingleOrDefault();
            var videoChange = video?.CollectPending();
            var audioChange = audio?.CollectPending();
            if (audio is not null && audioChange is null) return;
            foreach (var page in pages) page.IsEnabled = false;
            var result = await settings.ApplyAsync(s =>
            {
                videoChange?.Invoke(s);
                audioChange?.Invoke(s);
            }, video is not null ? "video" : "audio");
            if (result.Succeeded)
            {
                video?.AcceptPending();
                audio?.AcceptPending();
            }
            else ReportFailure();
        }
        catch (Exception ex)
        {
            Core.Logging.Log.Error("Settings", ex);
            if (!App.Installation.Closing)
                Dialogs.Say(Loc.Text("Не удалось применить настройки", "Could not apply settings"), ex.Message);
        }
        finally
        {
            foreach (var page in pages) page.IsEnabled = true;
            _applying = false;
            ApplyOk.IsEnabled = ApplyRevert.IsEnabled = true;
            UpdateApplyBar();
        }

        void ReportFailure()
        {
            if (App.Installation.Closing) return;
            Dialogs.Say(settings.LastWriteError is not null
                    ? Loc.Text("Настройки не сохранены", "Could not save settings")
                    : Loc.Text("Настройки не применены", "Could not apply settings"),
                settings.LastWriteError ?? settings.LastApplyError ??
                Loc.Text("Повторите попытку. Подробности есть в журнале.", "Please retry. See the log for details."));
        }
    }

    private void ApplyRevert_Click(object sender, RoutedEventArgs e) => RevertAllPending();

    /// <summary>
    /// Отбросить неприменённые правки на всех страницах. После сброса настроек
    /// они иначе оставались на экране вместе с панелью «Применить», и одно
    /// нажатие возвращало то, что человек только что сбросил.
    /// </summary>
    public void RevertAllPending()
    {
        foreach (var page in _pendingPages.ToList()) page.RevertPending();
        _pendingPages.Clear();
        UpdateApplyBar();
    }

    // ---------------- Шапка ----------------

    private void Scroll_Changed(object sender, ScrollChangedEventArgs e) => UpdateToolbarTitle();

    /// <summary>Название раздела в шапке проявляется, когда заголовок страницы ушёл за край.</summary>
    private void UpdateToolbarTitle()
    {
        bool show = Scroll.VerticalOffset > 40;
        double target = show ? 1 : 0;
        if (Math.Abs(ToolTitle.Opacity - target) < 0.01) return;

        ToolTitle.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromSeconds(0.25)));
    }

    // ---------------- Главный переключатель ----------------

    private readonly System.Windows.Threading.DispatcherTimer _statusTick =
        new() { Interval = TimeSpan.FromMilliseconds(500) };

    private void Master_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleEngine();
        SyncMaster();
    }

    /// <summary>
    /// Плашка состояния в шапке: красная точка и накопленное время, пока повтор
    /// пишется; серая «Повтор выключен», когда нет. Время буфера здесь, а не на
    /// одной странице: оно нужно из любого раздела.
    /// </summary>
    private void SyncMaster()
    {
        var engine = Services.Engine;
        bool on = engine.ReplayActive;
        StatusText.Text = on ? Loc.Text("Повтор", "Replay") : Loc.Text("Повтор выключен", "Replay off");
        StatusTime.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        StatusTime.Text = FormatSpan(engine.BufferedDuration);
        StatusDot.Fill = (Brush)FindResource(on ? "RecBrush" : "Tx3Brush");
        StatusHalo.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Foreground = (Brush)FindResource(on ? "TxBrush" : "Tx2Brush");

        // Запись могла начаться в трее до создания окна.
        bool recording = engine.IsRecordingToFile;
        RecChip.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        if (recording) RecTime.Text = RecordingTime(engine.RecordingStartedUtc, engine.RecordingElapsed, DateTime.UtcNow);
    }

    internal static string RecordingTime(DateTime? startedUtc, TimeSpan? part, DateTime nowUtc)
    {
        var elapsed = nowUtc - (startedUtc ?? nowUtc);
        // При делении файла секундомер очередной части начинается заново.
        // Если системные часы переведены назад, доступен хотя бы секундомер.
        return FormatSpan(elapsed > part.GetValueOrDefault() ? elapsed : part.GetValueOrDefault());
    }

    private static string FormatSpan(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{(int)span.TotalMinutes}:{span.Seconds:00}";

    /// <summary>Место на диске внизу боковой колонки.</summary>
    private void ShowDisk(Core.Storage.StorageStats stats)
    {
        string drive = System.IO.Path.GetPathRoot(stats.RootPath)?.TrimEnd('\\') ?? "";
        DiskFree.Text = (Loc.English ? $"{drive} {Core.Storage.ByteSize.Format(stats.FreeDiskBytes)} free" : $"Диск {(drive.Length > 0 ? drive + " " : "")}свободно {Core.Storage.ByteSize.Format(stats.FreeDiskBytes)}");
        DiskUsed.Text = $"{stats.ClipCount} {Plural(stats.ClipCount)}, {Core.Storage.ByteSize.Format(stats.FolderBytes)}";
    }

    private static string Plural(int n)
    {
        if (Loc.English) return n == 1 ? "recording" : "recordings";
        int m10 = n % 10, m100 = n % 100;
        return m10 == 1 && m100 != 11 ? "запись"
            : m10 is >= 2 and <= 4 && m100 is < 12 or > 14 ? "записи"
            : "записей";
    }

    // ---------------- Обновление ----------------

    // Сеть вызывается из App. При открытии из трея берём уже известный результат.
    internal void RefreshUpdateCard()
    {
        if (Services.Updates.Available is { } info)
        {
            UpdateTitle.Text = (Loc.English ? $"Version {info.Version}" : $"Версия {info.Version}");
            UpdateCard.Visibility = Visibility.Visible;
            if (_current is AppSettingsPage page) page.ShowAvailableUpdate(info);
        }
        else UpdateCard.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Карточка «Есть обновление» в боковой колонке: открываем «Приложение» и
    /// сразу запускаем установку. Ставим через диспетчер — страница к этому моменту
    /// только назначена содержимым окна, а кнопку установки она включает в OnShown.
    /// </summary>
    private void Update_Click(object sender, RoutedEventArgs e)
    {
        Navigate("app");
        if (_current is AppSettingsPage page)
            Dispatcher.BeginInvoke(page.StartInstall, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
