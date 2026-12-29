using Aura.Core.Settings;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Aura.Core.Library;
using Aura.Core.Storage;

namespace Aura.Views;

/// <summary>
/// Панорама записей: секции по датам, сетка карточек, фильтры.
/// Своего плеера нет — клик открывает файл тем, что назначено в системе.
/// </summary>
public partial class ClipsPage : PageBase
{
    private List<ClipItem> _all = [];
    private sealed record ClipRow(string? Title, string? Subtitle, ClipItem[] Items)
    {
        public Visibility HeaderVisibility => Title == null ? Visibility.Collapsed : Visibility.Visible;
        public bool IsLast { get; init; }
    }

    private int _columns;
    private bool _changingFilter, _loadingThumbs, _reloadInProgress;
    private readonly HashSet<ItemsControl> _rows = [];
    private readonly Queue<ClipItem> _decoded = new();
    private readonly System.Windows.Threading.DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private bool _loaded, _libraryDirty, _renderPending;
    private int _reloadVersion;
    private (string Videos, string Shots) _roots;
    private readonly Dictionary<string, ClipItem> _savedDuringScan = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _metadataRead;

    // Порядок карточек на экране — по нему считается диапазон для Shift-клика.
    private List<ClipItem> _shown = [];
    private ClipItem? _anchor;

    /// <summary>
    /// Режим выделения. Включается пунктом «Выделить» в меню карточки; пока он
    /// включён, обычный клик выделяет, а не открывает файл. Выключается кнопкой
    /// «Готово» на панели или когда снято последнее выделение.
    /// </summary>
    private bool _selecting;

    public override string Title => Loc.Text("Клипы", "Clips");

    public override bool FillsWindow => true;

    public override UIElement[] ToolbarActions
    {
        get
        {
            var button = new Button { Content = Loc.Text("Открыть папку", "Open folder") };
            Controls.Deco.SetIcon(button, (Geometry)FindResource("Ico.FolderOpen"));
            button.Click += OpenFolder_Click;
            return [button];
        }
    }

    public ClipsPage()
    {
        InitializeComponent();
        Groups.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(Card_Click));
        Groups.AddHandler(ContextMenuOpeningEvent, new ContextMenuEventHandler(Card_ContextMenuOpening));
        Groups.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => ScheduleThumbs()));
        Groups.SizeChanged += (_, _) => { if (_loaded && ColumnCount != _columns) BuildRows(); };
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); Render(); };
        SearchBox.IsKeyboardFocusWithinChanged += (_, _) => UpdateSearchHint();
        // Пока страница скрыта, события только помечают данные устаревшими.
        // При первом Loaded уже известен владелец, снимающий эти подписки.
        Action onProtection = () => Dispatcher.BeginInvoke(() => { if (_loaded) Render(); });
        Action onLibraryChanged = () => Dispatcher.BeginInvoke(() => _ = ReloadAsync());
        Action<string> onClipAdded = path => Dispatcher.BeginInvoke(() => InsertClip(path));
        Action<string> onSettings = group =>
        {
            if (group is "" or "storage") Dispatcher.BeginInvoke(() =>
            {
                var s = Services.Settings.Current;
                if (_roots != (s.SaveRootPath, s.ScreenshotFolder)) _ = ReloadAsync();
            });
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsPageActive && IsVisible && _loaded) ScheduleMetadata(CurrentFilter());
            else _metadataRead?.Cancel();
        };
        Action<ClipItem> onSelectRequested = clip =>
            Dispatcher.BeginInvoke(() => { if (IsPageActive) ToggleSelection(clip); });
        bool hookedWindowClose = false;
        Loaded += (_, _) =>
        {
            if (!hookedWindowClose && Window.GetWindow(this) is { } window)
            {
                hookedWindowClose = true;
                ClipCommands.LibraryChanged += onLibraryChanged;
                ClipCommands.ProtectionChanged += onProtection;
                ClipCommands.ClipAdded += onClipAdded;
                Services.Settings.Changed += onSettings;
                ClipCommands.SelectRequested += onSelectRequested;
                window.Closed += (_, _) =>
                {
                    ClipCommands.LibraryChanged -= onLibraryChanged;
                    ClipCommands.ProtectionChanged -= onProtection;
                    ClipCommands.ClipAdded -= onClipAdded;
                    Services.Settings.Changed -= onSettings;
                    _metadataRead?.Cancel();
                    ++_reloadVersion;
                    ClipCommands.SelectRequested -= onSelectRequested;
                };
            }
        };
        SizeChanged += (_, _) => UpdateBarLayout();
    }

    public override void OnLanguageChanged()
    {
        if (!_loaded) return;
        if (!IsPageActive) { _renderPending = true; return; }
        FillGameFilter();
        Render();
    }

    public override void OnShown()
    {
        if (_libraryDirty || (!_loaded && !_reloadInProgress)) _ = ReloadAsync();
        else if (_loaded)
        {
            if (_renderPending) { FillGameFilter(); Render(); }
            else ScheduleMetadata(CurrentFilter());
            ScheduleThumbs();
        }

        // Клавиши вешаем на окно и снимаем при уходе: у страницы своего фокуса нет,
        // курсор обычно стоит в прокрутке, и KeyDown до карточек просто не дошёл бы.
        if (Window.GetWindow(this) is Window window)
        {
            window.PreviewKeyDown -= Keys_Down;
            window.PreviewKeyDown += Keys_Down;
        }
    }

    /// <summary>
    /// Ctrl+A — выделить всё, Delete — удалить выделенное, Esc — снять выделение.
    /// В файловых панелях это те же клавиши, и рука тянется к ним сама.
    /// </summary>
    private void Keys_Down(object sender, KeyEventArgs e)
    {
        // Escape завершает выбор и после ввода поисковой строки. Остальные сочетания принадлежат полю.
        if (Keyboard.FocusedElement is TextBoxBase input &&
            !(ReferenceEquals(input, SearchBox) && e.Key == Key.Escape)) return;

        switch (e.Key)
        {
            case Key.A when Keyboard.Modifiers == ModifierKeys.Control && _shown.Count > 0:
                // Ctrl+A всегда выделяет всё, а не переключает: так это работает везде
                _selecting = true;
                foreach (var item in _shown) item.IsSelected = true;
                UpdateSelectionBar(keepMode: true);
                e.Handled = true;
                break;
            case Key.Delete when _selecting:
                DeleteSelected_Click(this, e);
                e.Handled = true;
                break;
            case Key.Escape when _selecting:
                ClearSelection();
                e.Handled = true;
                break;
        }
    }

    public override void OnHidden()
    {
        _renderPending |= _searchDelay.IsEnabled;
        _searchDelay.Stop();
        _metadataRead?.Cancel();
        if (Window.GetWindow(this) is Window window) window.PreviewKeyDown -= Keys_Down;
    }

    // ---------------- Загрузка ----------------

    private async Task ReloadAsync()
    {
        if (!IsPageActive) { _libraryDirty = true; return; }
        _libraryDirty = false;
        int version = ++_reloadVersion;
        var s = Services.Settings.Current;
        string root = s.SaveRootPath, shots = s.ScreenshotFolder;
        _reloadInProgress = true;
        _savedDuringScan.Clear();
        if (_roots != (root, shots))
        {
            ResetSelection();
            _roots = (root, shots);
            _all = [];
            _loaded = false;
            _decoded.Clear();
            _metadataRead?.Cancel();
            FillGameFilter();
            Render();
        }
        try
        {
            if (!_loaded)
            {
                var cached = await Task.Run(() => Services.Storage.LibrarySnapshot(root)
                    .Select(f => new ClipItem(f, ClipLibrary.RootFor(f.Path, root, shots) ?? root)).ToList());
                if (version != _reloadVersion) return;
                if (!IsPageActive) { _libraryDirty = true; return; }
                if (cached.Count != 0)
                {
                    _all = ClipLibrary.Merge(_all, cached, _savedDuringScan.Values);
                    _loaded = true;
                    FillGameFilter();
                    Render();
                }
            }

            bool complete = false;
            var clips = await Task.Run(() =>
            {
                var scanned = ClipLibrary.ScanAll(root, shots, out complete);
                ClipThumbnails.PreloadCachedMeta(scanned);
                return scanned;
            });
            if (version != _reloadVersion) return;
            if (!IsPageActive) { _libraryDirty = true; return; }
            _all = ClipLibrary.Merge(_all, clips, _savedDuringScan.Values);
            _loaded = true;
            FillGameFilter();
            Render();
            if (!complete) return;
            var snapshot = _all.ToList();
            _ = Task.Run(() =>
            {
                if (Services.Settings.CanPruneThumbnails(root, shots))
                    ClipThumbnails.PruneOrphans(snapshot);
            });
        }
        catch (Exception ex) { Core.Logging.Log.Error("Library", ex); }
        finally
        {
            if (version == _reloadVersion)
            {
                _reloadInProgress = false;
                _savedDuringScan.Clear();
            }
        }
    }

    private void InsertClip(string path)
    {
        if (!IsPageActive) { _libraryDirty = true; return; }
        if (!ClipIndex.IsLibraryFile(path)) return;
        var s = Services.Settings.Current;
        string? root = ClipLibrary.RootFor(path, s.SaveRootPath, s.ScreenshotFolder);
        if (root is null) return;
        if (_roots != (s.SaveRootPath, s.ScreenshotFolder)) _ = ReloadAsync();
        try
        {
            var item = new ClipItem(path, root);
            if (_reloadInProgress) _savedDuringScan[item.FullPath] = item;
            _all.RemoveAll(c => string.Equals(c.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));
            _all.Insert(0, item);
            if (!_loaded && !_reloadInProgress) _ = ReloadAsync();
            FillGameFilter();
            Render();
        }
        catch (Exception ex) { Core.Logging.Log.Warn("Library", $"Не удалось добавить {path}: {ex.Message}"); }
    }

    private static string Describe(List<ClipItem> items)
    {
        int videos = items.Count(i => !i.IsScreenshot);
        int shots = items.Count - videos;

        // «видео» не склоняется, поэтому число к нему приписывается как есть
        string video = (Loc.English ? $"{videos} {(videos == 1 ? "video" : "videos")}" : $"{videos} видео");
        string shot = Loc.English ? $"{shots} {(shots == 1 ? "screenshot" : "screenshots")}" : Plural(shots, "скриншот", "скриншота", "скриншотов");

        if (videos > 0 && shots > 0) return (Loc.English ? $"{video} and {shot}" : $"{video} и {shot}");
        return videos > 0 ? video : shot;
    }

    /// <summary>Русское склонение после числа: 1 скриншот, 2 скриншота, 5 скриншотов.</summary>
    private static string Plural(int count, string one, string few, string many)
    {
        int hundred = count % 100, ten = count % 10;
        if (hundred is >= 11 and <= 14) return $"{count} {many}";
        return ten switch
        {
            1 => $"{count} {one}",
            2 or 3 or 4 => $"{count} {few}",
            _ => $"{count} {many}"
        };
    }

    private void FillGameFilter()
    {
        _changingFilter = true;
        try { RebuildFilter(); }
        finally { _changingFilter = false; }
    }

    private void RebuildFilter()
    {
        string? previous = (GameFilter.SelectedItem as ComboBoxItem)?.Content?.ToString();
        GameFilter.Items.Clear();
        GameFilter.Items.Add(new ComboBoxItem { Content = Loc.Text("Все игры", "All games") });
        foreach (var game in _all.Select(i => i.Game).Distinct().OrderBy(g => g))
            GameFilter.Items.Add(new ComboBoxItem { Content = game });

        GameFilter.SelectedIndex = 0;
        if (previous is null) return;
        foreach (ComboBoxItem item in GameFilter.Items)
            if ((string?)item.Content == previous) { GameFilter.SelectedItem = item; return; }
    }

    private ClipFilter CurrentFilter() => new(
        Type: (ClipTypeFilter)Math.Max(0, TypeFilter.SelectedIndex),
        Game: GameFilter.SelectedIndex > 0 && GameFilter.SelectedItem is ComboBoxItem game ? (string?)game.Content : null,
        Query: SearchBox.Text,
        Date: (ClipDateFilter)Math.Max(0, DateFilter.SelectedIndex),
        Duration: (ClipDurationFilter)Math.Max(0, DurationFilter.SelectedIndex),
        Size: (ClipSizeFilter)Math.Max(0, SizeFilter.SelectedIndex),
        Sort: (ClipSortOrder)Math.Max(0, SortOrder.SelectedIndex));

    private async void ScheduleMetadata(ClipFilter filter)
    {
        _metadataRead?.Cancel();
        if (!IsPageActive || !IsVisible || !_loaded ||
            (filter.Duration == ClipDurationFilter.All && !ClipQuery.MayMatchResolution(filter.Query))) return;
        using var request = new CancellationTokenSource();
        _metadataRead = request;
        try
        {
            await ClipLibrary.FillFilterMetadataAsync(_all.ToArray(), filter, () => Render(metadataOnly: true), request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception ex) { Core.Logging.Log.Warn("Library", "Свойства записей: " + ex.Message); }
        finally { if (ReferenceEquals(_metadataRead, request)) _metadataRead = null; }
    }

    private void Render(bool metadataOnly = false)
    {
        if (!IsPageActive) { _renderPending = true; return; }
        _renderPending = false;
        var filter = CurrentFilter();
        if (!metadataOnly) ScheduleMetadata(filter);
        ResetFiltersButton.Visibility = filter.HasActiveFilters ? Visibility.Visible : Visibility.Collapsed;

        var items = ClipQuery.Apply(_all, filter, i => new ClipQueryFields(
            i.Title, i.Game, i.FileName, i.Created, i.SizeBytes,
            i.IsScreenshot, i.IsProtected, i.Duration, i.Resolution, i.IsGif));
        _shown = items;
        if (_anchor is not null && !_shown.Contains(_anchor)) _anchor = null;
        UpdateSelectionBar();   // список сменился — пересчитываем панель
        long bytes = items.Sum(i => i.SizeBytes);
        Summary.Text = items.Count == 0
            ? (filter.HasActiveFilters && _all.Count > 0 ? Loc.Text("По фильтрам ничего не найдено.", "No results match the filters.") : Loc.Text("Пока ничего не сохранено.", "Nothing saved yet."))
            : $"{Describe(items)}, {ByteSize.Format(bytes)}.";

        EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (items.Count == 0)
        {
            Groups.ItemsSource = null;
            bool filtered = _all.Count > 0;
            EmptyTitle.Text = filtered ? Loc.Text("Ничего не найдено", "No matches") : Loc.Text("Здесь пока пусто", "Nothing here yet");
            EmptyHint.Text = filtered
                ? Loc.Text("Попробуй убрать часть фильтров или нажми «Сбросить».", "Try removing a filter or click Reset.")
                : Loc.Text("Включи мгновенный повтор и сохрани момент: запись появится здесь.", "Enable instant replay and save a moment to see it here.");
            return;
        }

        BuildRows();
    }

    private int ColumnCount => Math.Max(1, (int)((Groups.ActualWidth - SystemParameters.VerticalScrollBarWidth) / 222));

    // Виртуализируем строки, а не даты: даже тысяча клипов за один день
    // не должна порождать тысячу WPF-карточек. Выделение хранится в ClipItem.
    private void BuildRows()
    {
        _columns = ColumnCount;
        var rows = new List<ClipRow>();
        foreach (var group in ClipLibrary.GroupByDate(_shown))
        {
            bool first = true;
            foreach (var items in group.Items.Chunk(_columns))
            {
                rows.Add(new ClipRow(first ? group.Title : null, first ? group.Subtitle : null, items));
                first = false;
            }
        }
        if (rows.Count > 0) rows[^1] = rows[^1] with { IsLast = true };
        Groups.ItemsSource = rows;
    }

    private void Row_Loaded(object sender, RoutedEventArgs e)
    {
        _rows.Add((ItemsControl)sender);
        ScheduleThumbs();
    }

    private void Row_Unloaded(object sender, RoutedEventArgs e) => _rows.Remove((ItemsControl)sender);
    private void Row_Changed(object sender, DependencyPropertyChangedEventArgs e) => ScheduleThumbs();

    // После каждого await снова выбираем ближайшую к центру строку. При
    // прокрутке не остаётся очереди запросов от давно исчезнувших карточек.
    private async void ScheduleThumbs()
    {
        if (!IsPageActive || _loadingThumbs) return;
        _loadingThumbs = true;
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            while (IsPageActive && IsVisible)
            {
                var item = _rows.Where(r => r.IsVisible && r.DataContext is ClipRow && Groups.IsAncestorOf(r))
                    .OrderBy(r => Math.Abs(r.TranslatePoint(new Point(0, r.ActualHeight / 2), Groups).Y - Groups.ActualHeight / 2))
                    .SelectMany(r => ((ClipRow)r.DataContext).Items).FirstOrDefault(i => !i.ThumbRequested);
                if (item == null) break;
                var filter = CurrentFilter();
                bool waiting = item.Duration is null && filter.Duration != ClipDurationFilter.All ||
                    item.Resolution is null && ClipQuery.MayMatchResolution(filter.Query);
                await ClipThumbnails.LoadAsync(item);
                if (waiting && (item.Duration is not null || item.Resolution is not null)) Render(metadataOnly: true);
                if (!item.ThumbRequested) { await Task.Delay(100); continue; }
                if (item.Thumbnail == null) continue;
                _decoded.Enqueue(item);
                var gc = GC.GetGCMemoryInfo();
                int limit = gc.MemoryLoadBytes > gc.HighMemoryLoadThresholdBytes * 0.9 ? 64 : 160;
                // На большом окне нельзя вытеснять видимую строку по кругу.
                limit = Math.Max(limit, _rows.Count * _columns);
                while (_decoded.Count > limit)
                {
                    var old = _decoded.Dequeue();
                    old.Thumbnail = null;
                    old.ThumbRequested = false;
                }
            }
        }
        catch (Exception ex) { Core.Logging.Log.Warn("Library", $"Миниатюры: {ex.Message}"); }
        finally { _loadingThumbs = false; }
    }

    private void ResetFilters_Click(object sender, RoutedEventArgs e)
    {
        _changingFilter = true;
        try
        {
            TypeFilter.SelectedIndex = 0;
            GameFilter.SelectedIndex = 0;
            DateFilter.SelectedIndex = 0;
            DurationFilter.SelectedIndex = 0;
            SizeFilter.SelectedIndex = 0;
            SearchBox.Text = "";
        }
        finally { _changingFilter = false; }
        _searchDelay.Stop();
        UpdateSearchHint();
        Render();
    }

    // ---------------- Действия ----------------

    private void Recover_Click(object sender, RoutedEventArgs e)
    {
        Recover.ContextMenu.PlacementTarget = Recover;
        Recover.ContextMenu.IsOpen = true;
    }

    private async void CheckRecoveryFolder_Click(object sender, RoutedEventArgs e) => await RecoverAsync(null);

    private async void ChooseRecoveryFile_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.Text("Выберите незавершённую запись", "Choose unfinished recording"),
            Filter = "MP4 (*.mp4.part)|*.mp4.part"
        };
        if (picker.ShowDialog() == true) await RecoverAsync(picker.FileName);
    }

    private async Task RecoverAsync(string? path)
    {
        Recover.IsEnabled = false;
        string root = Services.Settings.Current.SaveRootPath;
        try
        {
            var pending = await Task.Run(() => ClipRecovery.AsUser(() => path is null
                ? ClipRecovery.Find(root) : ClipRecovery.Inspect(path) is { } item ? [item] : new List<ClipRecovery.Candidate>()));
            if (pending.Count == 0) Dialogs.Say(Loc.Text("Восстановление", "Recovery"), Loc.Text("Незавершённых записей не найдено.", "No unfinished recordings found."));
            foreach (var file in pending)
            {
                var times = await Task.Run(() => ClipRecovery.AsUser(() => Core.Saving.Mp4.Mp4Trim.ReadTrackTimings(file.Path)));
                double seconds = times.FirstOrDefault(t => !t.Audio)?.MediaDurationSeconds ?? 0;
                string duration = seconds is > 0 and < 8640000 ? (Loc.English ? $" · about {TimeSpan.FromSeconds(seconds):g}" : $" · около {TimeSpan.FromSeconds(seconds):g}") : "";
                if (!Dialogs.Ask(Loc.Text("Незавершённая запись", "Unfinished recording"), $"{Path.GetFileName(file.Path)}\n{ByteSize.Format(file.Bytes)}{duration}\n" +
                    Loc.Text("Сохранить целые кадры в отдельную копию рядом с записью? Исходный .part останется на диске.", "Save complete frames to a separate copy beside the recording? The original .part will be kept."), Loc.Text("Создать копию", "Create copy"))) continue;
                string? result;
                using (var saving = App.Installation.TryBeginWrite())
                {
                    if (saving is null) return;
                    result = await Task.Run(() => ClipRecovery.AsUser(() => ClipRecovery.Restore(file)));
                }
                if (result == null) Dialogs.Say(Loc.Text("Не удалось восстановить", "Recovery failed"), Loc.Text("Нет целых фрагментов. Исходный файл оставлен на диске.", "No complete segments found. The original file is untouched."));
                else
                {
                    ClipCommands.RegisterSavedVideo(result);
                    Dialogs.Say(Loc.Text("Запись восстановлена", "Recording recovered"), result);
                }
            }
        }
        catch (Exception ex) { Dialogs.Say(Loc.Text("Восстановление", "Recovery"), ex.Message); }
        finally { Recover.IsEnabled = true; }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _changingFilter) return;
        Render();
    }

    /// <summary>
    /// Подпись в поле видна, только пока поле пустое и не в фокусе: иначе курсор
    /// стоит вплотную к подписи, и она читается как уже набранный текст.
    /// </summary>
    private void UpdateSearchHint() =>
        SearchHint.Visibility = SearchBox.Text.Length == 0 && !SearchBox.IsKeyboardFocusWithin
            ? Visibility.Visible : Visibility.Collapsed;

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        UpdateSearchHint();
        if (!_loaded || _changingFilter) return;
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => App.OpenRecordingsFolder();

    /// <summary>
    /// Вне режима выделения клик открывает файл — это главное действие карточки.
    /// В режиме выделения тот же клик отмечает запись, а Shift берёт диапазон
    /// от предыдущей отмеченной.
    /// </summary>
    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { DataContext: ClipItem clip }) return;

        // Ctrl+ЛКМ включает выделение сразу, без захода в меню.
        if (!_selecting)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { ToggleSelection(clip); return; }
            Open(clip.FullPath);
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _anchor is not null)
        {
            SelectRange(_anchor, clip);
            return;
        }

        clip.IsSelected = !clip.IsSelected;
        _anchor = clip;
        UpdateSelectionBar();
    }

    /// <summary>
    /// Пункт «Выделить» из меню карточки. Работает как переключатель: на уже
    /// выделенной записи он снимает выделение. Иначе с карточки, отмеченной по
    /// ошибке, отметку было не убрать — меню предлагало выделить её ещё раз.
    /// </summary>
    private void ToggleSelection(ClipItem clip)
    {
        if (!_shown.Contains(clip)) return;

        if (clip.IsSelected)
        {
            clip.IsSelected = false;
            if (ReferenceEquals(_anchor, clip)) _anchor = null;
            UpdateSelectionBar();
            return;
        }

        _selecting = true;
        clip.IsSelected = true;
        _anchor = clip;
        UpdateSelectionBar();
    }

    private void SelectRange(ClipItem from, ClipItem to)
    {
        int a = _shown.IndexOf(from), b = _shown.IndexOf(to);
        if (a < 0 || b < 0) return;
        if (a > b) (a, b) = (b, a);

        foreach (var item in _all) item.IsSelected = false;
        for (int i = a; i <= b; i++) _shown[i].IsSelected = true;
        UpdateSelectionBar();
    }

    private List<ClipItem> SelectedItems() => !_selecting ? [] : _shown.Where(i => i.IsSelected)
        .DistinctBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase).ToList();

    private void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        { Title = Loc.Text("Открыть видео", "Open video"), Filter = Core.Tools.VideoFiles.Filter, Multiselect = true };
        if (picker.ShowDialog() == true) VideoFileDrop.Open(picker.FileNames);
    }

    private void AssembleSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedItems();
        if (selected.Count > 0) ClipCommands.EditMany.Execute(selected);
    }

    private void ResetSelection()
    {
        // Отфильтрованные карточки остаются в _all и вернутся при сбросе фильтра.
        foreach (var item in _all) item.IsSelected = false;
        _anchor = null;
        _selecting = false;
    }

    private void ClearSelection()
    {
        ResetSelection();
        UpdateSelectionBar();
    }

    /// <summary>
    /// Панель над сеткой: сколько выделено и что с этим можно сделать.
    /// keepMode — не выключать режим на пустом выделении (нажали «Снять всё»).
    /// </summary>
    private void UpdateSelectionBar(bool keepMode = false)
    {
        var selected = SelectedItems();

        // Завершаем выбор и при скрытии всех выбранных карточек фильтром.
        if (_selecting && selected.Count == 0 && !keepMode) ResetSelection();

        SelectionBar.Visibility = _selecting ? Visibility.Visible : Visibility.Collapsed;
        if (!_selecting) return;

        // Кнопка-выключатель показывает то действие, которое сделает следующий клик
        bool all = AllShownSelected();
        _selectAllLabel = all ? Loc.Text("Снять всё", "Deselect all") : Loc.Text("Выбрать всё", "Select all");
        Controls.Deco.SetIcon(SelectAllButton, (Geometry)FindResource(all ? "Ico.X" : "Ico.CheckSquare"));
        UpdateBarLayout();
        ApplyBarLabels();

        SelectionText.Text = (Loc.English ? $"{selected.Count} selected, {ByteSize.Format(selected.Sum(i => i.SizeBytes))}" : $"Выбрано {selected.Count}, {ByteSize.Format(selected.Sum(i => i.SizeBytes))}");
    }

    // ---------------- Действия над выделением ----------------

    /// <summary>
    /// Кнопка работает как выключатель: выделено не всё — выделяем всё, выделено
    /// всё — снимаем. Так одно и то же место отвечает за оба действия, и не нужно
    /// искать, чем отменить случайное «выбрать всё».
    /// </summary>
    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_shown.Count == 0) return;

        bool selectAll = !AllShownSelected();
        foreach (var item in selectAll ? _shown : _all) item.IsSelected = selectAll;

        // Снятие последнего выделения обычно гасит режим — здесь этого не нужно:
        // человек нажал «Снять всё», а не «Готово», и продолжает выбирать.
        _selecting = true;
        if (!selectAll) _anchor = null;
        UpdateSelectionBar(keepMode: true);
    }

    private bool AllShownSelected() => _shown.Count > 0 && _shown.All(i => i.IsSelected);

    private void ClearSelection_Click(object sender, RoutedEventArgs e) => ClearSelection();

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedItems();
        if (selected.Count > 0) ClipCommands.DeleteMany.Execute(selected);
    }

    // ---------------- Ширина панели ----------------

    /// <summary>
    /// На узком окне подписи с кнопок снимаются — остаются иконки с подсказками.
    /// Панель висит поверх карточек, и растянутый на всю ширину ряд кнопок закрывал
    /// бы собой ровно то, что человек выделяет.
    /// </summary>
    private bool _barCompact;
    private string _selectAllLabel = Loc.Text("Выбрать всё", "Select all");

    private void UpdateBarLayout()
    {
        bool compact = ActualWidth > 0 && ActualWidth < 700;
        if (compact == _barCompact && SelectAllButton.ToolTip is not null) return;
        _barCompact = compact;
        ApplyBarLabels();
    }

    private void ApplyBarLabels()
    {
        SetLabel(SelectAllButton, _selectAllLabel);
        SetLabel(DeleteButton, Loc.Text("Удалить", "Delete"));
        SetLabel(DoneButton, Loc.Text("Готово", "Done"));
        SelectAllButton.MinWidth = _barCompact ? 0 : 150;
    }

    private void SetLabel(Button button, string text)
    {
        button.ToolTip = text;
        // Content = null включает в шаблоне кнопки правило «только иконка»:
        // отступ справа от контура убирается, и он встаёт по центру.
        button.Content = _barCompact ? null : text;
        button.Width = _barCompact ? 34 : double.NaN;
        button.Padding = _barCompact ? new Thickness(0) : new Thickness(14, 0, 14, 0);
    }

    /// <summary>
    /// Правый клик ничего не выделяет — он только показывает меню. Пункты для
    /// пачки появляются, лишь когда выделение уже есть.
    /// </summary>
    private void Card_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement source) return;

        var selected = SelectedItems();
        var menu = (source as FrameworkElement)?.ContextMenu
                   ?? (FindCard(source) as FrameworkElement)?.ContextMenu;
        if (menu is null) return;

        bool many = selected.Count > 0;
        var clip = (source.DataContext ?? (FindCard(source) as FrameworkElement)?.DataContext) as ClipItem;

        ClipCommands.AddPluginCommands(menu, clip);
        foreach (var element in menu.Items)
        {
            if (element is not FrameworkElement named) continue;
            switch (named.Name)
            {
                case "EditItem" when named is MenuItem edit:
                    bool editSelection = selected.Count > 1 && clip?.IsSelected == true;
                    edit.Header = editSelection ? Loc.Text("Редактировать выделенное в Aura", "Edit selection in Aura") : Loc.Text("Редактировать в Aura", "Edit in Aura");
                    edit.Command = editSelection ? ClipCommands.EditMany : ClipCommands.Edit;
                    edit.CommandParameter = editSelection ? selected : clip;
                    break;
                case "ManySeparator":
                case "DeleteManyItem":
                    named.Visibility = many ? Visibility.Visible : Visibility.Collapsed;
                    if (named is MenuItem menuItem) menuItem.CommandParameter = selected;
                    break;

                // Пункт переключает выделение, поэтому и называется по действию,
                // которое сделает: на отмеченной записи это «Снять выделение».
                case "SelectItem" when named is MenuItem select:
                    select.Visibility = Visibility.Visible;
                    select.Header = clip?.IsSelected == true ? Loc.Text("Снять выделение", "Deselect") : Loc.Text("Выделить", "Select");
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
    private static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Core.Logging.Log.Warn("Library", "Открытие папки: " + ex.Message);
            Dialogs.Say(Loc.Text("Не удалось открыть папку", "Could not open folder"), ex.Message);
        }
    }
}
