using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Aura.Controls;
using Aura.Core.Buffering;
using Aura.Core.Capture;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Settings;

namespace Aura.Views;

/// <summary>
/// Настройки видео. Параметры кодировщика копятся до «Применить»: менять их
/// на ходу нельзя, конвейер пересобирается, и запись прервалась бы посреди игры.
/// Звук вынесен на свою страницу (AudioPage).
/// </summary>
public partial class CapturePage : PageBase
{
    private bool _loading;
    private bool _dirty;
    private List<VideoCodec> _supported = [VideoCodec.H264, VideoCodec.HEVC];
    private VideoCodec _selectedCodec;
    private RecordingQualityTier? _quality;
    private bool _syncBitrate;
    private bool _manualBitrate;
    private int _loadedLength;
    private VideoBitDepth _loadedDepth;
    private ListBoxItem? _profileResolution;

    public override string Title => Loc.Text("Видео", "Video");

    public override bool FillsWindow => true;

    private string _vendor = "";

    /// <summary>
    /// Готовый набор: одним нажатием ставит разрешение, кадры и битрейт.
    ///
    /// Кодек набор НЕ трогает. Это отдельный осознанный выбор — от него зависит,
    /// откроется ли файл на чужом компьютере, — и молча переключать его из-за
    /// нажатия на «Высокий» неправильно. Битрейт при этом считается для уже
    /// выбранного кодека, чтобы H.264 не получал HEVC-значение и не терял детали.
    /// </summary>
    private sealed record Preset(string Name, string Detail, int Height, int Fps);

    private static Preset[] AllPresets =>
    [
        new(Loc.Text("Экономный", "Economy"), Loc.Text("720p, 30 кадров", "720p, 30 fps"), 720, 30),
        new(Loc.Text("Обычный", "Standard"), Loc.Text("1080p, 60 кадров", "1080p, 60 fps"), 1080, 60),
        new(Loc.Text("Высокий", "High"), Loc.Text("1440p, 60 кадров", "1440p, 60 fps"), 1440, 60),
        new(Loc.Text("Максимум", "Maximum"), Loc.Text("4K, 60 кадров", "4K, 60 fps"), 2160, 60)
    ];

    public CapturePage()
    {
        InitializeComponent();
        AddTips(Aside, "video");

        // Подписка ПОСЛЕ разбора разметки: присвоение Minimum само поднимает
        // ValueChanged, а обработчик читает поля, которых в тот момент ещё нет.
        Bitrate.Minimum = AppSettings.MinBitrateMbps;
        Bitrate.Maximum = AppSettings.MaxBitrateMbps;
        Bitrate.ValueChanged += Bitrate_Changed;

        BuildPresets();
        BuildLengths();
        HideAsideWhenNarrow(AsideCol, Aside);
    }

    /// <summary>Неприменённые правки переживают уход в другой раздел.</summary>
    public override void OnShown() { if (!_dirty) LoadFromSettings(); }

    public override void OnLanguageChanged()
    {
        Presets.Children.Clear();
        Lengths.Children.Clear();
        BuildPresets();
        BuildLengths();
        BuildCodecs();
        HighlightPreset();
        HighlightLength(ParseLength());
        ShowBitrate();
        ShowRam();
        UpdateTenBitRow();
        foreach (ComboBoxItem item in Monitor.Items)
            item.Content = item.Tag is MonitorDescription m
                ? MonitorDescription.DisplayName(m.Index, m.Width, m.Height, m.IsPrimary)
                : Loc.Text("Выбранный монитор отключён", "Selected monitor disconnected");
        UpdateMonitorFps();
    }

    public override void ApplyPending()
    {
        if (Services.Settings.Update(CollectPending(), "video").Succeeded) AcceptPending();
    }

    public override void RevertPending() => Revert_Click(this, new RoutedEventArgs());

    // ---------------- Сборка ----------------

    private void BuildPresets()
    {
        foreach (var preset in AllPresets)
        {
            var button = new Button
            {
                Style = (Style)FindResource("TileBtn"),
                DataContext = preset,
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = preset.Name, FontSize = 13.5, FontWeight = FontWeights.SemiBold },
                        new TextBlock
                        {
                            Text = preset.Detail,
                            Style = (Style)FindResource("RowSub"),
                            TextWrapping = TextWrapping.NoWrap,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            Margin = new Thickness(0, 3, 0, 0)
                        },
                        new TextBlock
                        {
                            Text = PresetDetail(preset),
                            Style = (Style)FindResource("RowSub"),
                            TextWrapping = TextWrapping.NoWrap,
                            Margin = new Thickness(0, 1, 0, 0)
                        }
                    }
                }
            };
            button.Click += Preset_Click;
            Presets.Children.Add(button);
        }
    }

    private string PresetDetail(Preset preset) =>
        (Loc.English ? $"{BitrateFor(RecordingQualityTier.Normal, preset.Height, preset.Fps, CurrentCodec())} Mbps" : $"{BitrateFor(RecordingQualityTier.Normal, preset.Height, preset.Fps, CurrentCodec())} Мбит/с");

    private void UpdatePresetDetails()
    {
        foreach (Button button in Presets.Children)
            if (button.DataContext is Preset preset &&
                button.Content is StackPanel panel &&
                panel.Children[2] is TextBlock detail)
                detail.Text = PresetDetail(preset);
    }

    private void BuildLengths()
    {
        foreach (int seconds in new[] { 30, 60, 180, 300, 600, 900 })
        {
            var button = new Button
            {
                Style = (Style)FindResource("ChipBtn"),
                Content = LengthText(seconds),
                DataContext = seconds
            };
            button.Click += Length_Click;
            Lengths.Children.Add(button);
        }
    }

    private static string LengthText(int seconds) =>
        seconds < 60 ? (Loc.English ? $"{seconds} sec" : $"{seconds} с") : (Loc.English ? $"{seconds / 60} min" : $"{seconds / 60} мин");

    /// <summary>
    /// Подпись под переключателем десяти бит. Он полезен только с HEVC: у H.264
    /// десятибитный профиль почти не поддерживается плеерами, а NVENC его не умеет
    /// вовсе, и обещать пользователю то, чего не будет, нельзя.
    /// </summary>
    private void UpdateTenBitRow()
    {
        bool supported = Core.Encoding.VideoEncoder.SupportsTenBit(CurrentCodec());
        TenBitSwitch.IsEnabled = supported;
        TenBitSub.Text = supported
            ? Loc.Text("Меньше полос на небе и в тёмных сценах. Размер файла не меняется", "Reduce banding in skies and dark scenes without increasing file size")
            : Loc.Text("Доступно с кодеками HEVC и AV1", "Available with HEVC and AV1");
    }

    private void BuildCodecs()
    {
        Codecs.Children.Clear();
        (VideoCodec Codec, string Name, string Detail, string Tile, string Color)[] all =
        [
            (VideoCodec.H264, "H.264", Loc.Text("Открывается везде и всегда", "Widely supported"), "Ico.Film", "BlueBrush"),
            (VideoCodec.HEVC, "HEVC", Loc.Text("Файлы вдвое меньше при том же качестве", "Half the file size at similar quality"), "Ico.Film", "PurpleBrush"),
            (VideoCodec.AV1, "AV1", Loc.Text("Самые лёгкие файлы, нужна новая видеокарта", "Smallest files, requires a recent GPU"), "Ico.Cpu", "GrayBrush")
        ];

        foreach (var (codec, name, detail, _, _) in all)
        {
            // Мало уметь кодировать — файл ещё должен собраться: AV1 на Windows 10
            // кодируется, но в MP4 не пакуется, и сохранение падает уже после записи.
            bool hasEncoder = _supported.Contains(codec);
            bool canSave = HardwareEncoders.CanSaveToMp4(codec);
            bool available = hasEncoder && canSave;
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = name, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock
            {
                Text = available ? detail
                     : !hasEncoder ? Loc.Text("Видеокарта не поддерживает", "GPU not supported")
                     : Loc.Text("Эта Windows не сохраняет AV1", "This version of Windows cannot save AV1"),
                Style = (Style)FindResource("RowSub"),
                Margin = new Thickness(0, 3, 0, 0)
            });

            var button = new Button
            {
                Style = (Style)FindResource("TileBtn"),
                Content = text,
                DataContext = codec,
                Tag = _selectedCodec == codec ? "on" : null,
                IsEnabled = available
            };
            button.Click += Codec_Click;
            Codecs.Children.Add(button);
        }
        UpdatePresetDetails();
    }

    // ---------------- Загрузка и сохранение ----------------

    private void LoadFromSettings()
    {
        var s = Services.Settings.Current;
        try { (_vendor, _supported) = HardwareEncoders.ProbeSupport(); }
        catch (Exception ex) { Core.Logging.Log.Warn("Video", $"Не удалось получить список кодеков: {ex.Message}"); }
        if (_supported.Count == 0) _supported = [VideoCodec.H264, VideoCodec.HEVC];
        LoadVideoValues(s);
        _loading = true;
        try
        {
            BuildCodecs();
            FillMonitors(s);
            UpdateMonitorFps();
        }
        finally { _loading = false; }
        SetDirty(false);
    }

    internal void LoadVideoValues(AppSettings s)
    {
        _loading = true;
        try
        {
            _selectedCodec = s.Codec;
            _quality = RecordingQualityPolicy.SelectedTier(s);
            _manualBitrate = s.ManualBitrate;
            _loadedLength = s.ReplayLengthSeconds;
            _loadedDepth = s.BitDepth;
            SelectResolution(s.VerticalResolution);
            SetFps(s.Fps);
            Bitrate.Value = s.BitrateMbps;
            SelectBitrateMode(s.BitrateMode);
            CustomLength.Text = s.ReplayLengthSeconds.ToString();
            DiskBufferSwitch.IsChecked = s.ReplayBufferOnDisk;
            CursorSwitch.IsChecked = s.RecordCursor;
            TenBitSwitch.IsChecked = s.BitDepth != VideoBitDepth.Eight;
            UpdateTenBitRow();
            HighlightLength(s.ReplayLengthSeconds);
            HighlightPreset();
            ShowRam();
            ShowBitrate();
        }
        finally { _loading = false; }
    }

    private void SelectResolution(int height)
    {
        if (_profileResolution is not null) ResolutionSeg.Items.Remove(_profileResolution);
        _profileResolution = null;
        string tag = height.ToString();
        var standard = ResolutionSeg.Items.Cast<ListBoxItem>().FirstOrDefault(item => (string)item.Tag == tag);
        if (standard is not null) ResolutionSeg.SelectedItem = standard;
        else
        {
            _profileResolution = new ListBoxItem { Tag = tag, Content = $"{height}p" };
            ResolutionSeg.Items.Add(_profileResolution);
            ResolutionSeg.SelectedItem = _profileResolution;
        }
    }

    private void FillMonitors(AppSettings s)
    {
        Monitor.Items.Clear();
        try
        {
            foreach (var monitor in MonitorEnumerator.Enumerate())
                Monitor.Items.Add(new ComboBoxItem
                {
                    Content = monitor.Label,
                    Tag = monitor
                });
        }
        catch (Exception ex) { Core.Logging.Log.Warn("Video", $"Не удалось получить список мониторов: {ex.Message}"); }
        if (Monitor.Items.Count == 0) Monitor.Items.Add(new ComboBoxItem { Content = Loc.Text("Мониторы недоступны", "No displays available") });
        Monitor.SelectedIndex = -1;
        foreach (ComboBoxItem item in Monitor.Items)
            if (item.Tag is MonitorDescription m &&
                (!string.IsNullOrEmpty(s.MonitorDeviceId)
                    ? string.Equals(m.DeviceId, s.MonitorDeviceId, StringComparison.OrdinalIgnoreCase)
                    : m.Index == s.MonitorIndex)) Monitor.SelectedItem = item;
        if (Monitor.SelectedIndex < 0)
        {
            Monitor.Items.Insert(0, new ComboBoxItem { Content = Loc.Text("Выбранный монитор отключён", "Selected monitor disconnected"), Tag = null });
            Monitor.SelectedIndex = 0;
        }
    }

    internal Action<AppSettings> CollectPending()
    {
        CustomFps_Commit(this, new RoutedEventArgs());
        int replayLength = RequestedLength();
        int height = SelectedHeight(), fps = _fps, bitrate = (int)Bitrate.Value;
        bool manual = _manualBitrate;
        var mode = SelectedBitrateMode();
        var codec = _selectedCodec;
        bool disk = DiskBufferSwitch.IsChecked == true;
        bool cursor = CursorSwitch.IsChecked == true;
        var bitDepth = TenBitSwitch.IsChecked != true ? VideoBitDepth.Eight :
            _loadedDepth == VideoBitDepth.Ten ? VideoBitDepth.Ten : VideoBitDepth.Auto;
        var monitor = (Monitor.SelectedItem as ComboBoxItem)?.Tag as MonitorDescription;
        return s =>
        {
            s.VerticalResolution = height;
            s.Fps = fps;
            s.BitrateMbps = bitrate;
            s.ManualBitrate = manual;
            s.BitrateMode = mode;
            s.Codec = codec;
            s.ReplayLengthSeconds = replayLength;
            s.ReplayBufferOnDisk = disk;
            s.RecordCursor = cursor;
            s.BitDepth = bitDepth;
            if (monitor is not null && !string.IsNullOrEmpty(monitor.DeviceId))
            {
                s.MonitorIndex = monitor.Index;
                s.MonitorDeviceId = monitor.DeviceId;
            }
        };
    }

    internal void AcceptPending()
    {
        _loadedDepth = Services.Settings.Current.BitDepth;
        _loadedLength = Services.Settings.Current.ReplayLengthSeconds;
        CustomLength.Text = _loadedLength.ToString();
        HighlightLength(_loadedLength);
        SetDirty(false);
    }

    private void Revert_Click(object sender, RoutedEventArgs e) => LoadFromSettings();

    // ---------------- Обработчики ----------------

    private void VideoSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncFps) return;
        if (sender == Monitor) UpdateMonitorFps();
        if (sender == FpsSeg)
        {
            if (FpsSeg.SelectedItem is ListBoxItem { Tag: string tag }) ChangeFps(int.Parse(tag));
            else SetFps(_fps);
            return;
        }
        Video_Changed(sender, e);
    }

    private void Video_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        // Разрешение или частота изменились — держимся того же УРОВНЯ качества,
        // а не числа: 30 Мбит/с это «высокое» для 1080p и «лёгкое» для 4K.
        if (sender == ResolutionSeg) ApplyQualityTier();
        HighlightPreset();
        ShowRam();
        SetDirty(true);
    }

    private void BitrateMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        ShowBitrate();
        if (_loading) return;
        ShowRam();
        SetDirty(true);
    }

    private BitrateMode SelectedBitrateMode() =>
        BitrateModeSeg.SelectedItem is ListBoxItem { Tag: "Economy" } ? BitrateMode.Economy : BitrateMode.Quality;

    private void SelectBitrateMode(BitrateMode mode)
    {
        Select(BitrateModeSeg, mode == BitrateMode.Economy ? "Economy" : "Quality");
        ShowBitrateMode();
    }

    private void ShowBitrateMode()
    {
        if (BitrateModeSub is null) return;
        BitrateModeSub.Text = SelectedBitrateMode() == BitrateMode.Economy
            ? Loc.Text("Ровно заданный битрейт: размер клипа предсказуем", "Constant bitrate for predictable file sizes")
            : !QualityModeActive()
                ? Loc.Text("Для этого кодека или видеокарты пока только ровный битрейт, как в экономии", "Only constant bitrate is available with this codec or GPU")
                : Loc.Text("Заданный битрейт ориентир, а не среднее: спокойные сцены легче, в динамике до двух заданных", "Quiet scenes use less data. Fast action can reach twice the target bitrate.");
    }

    private void Bitrate_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ShowBitrate();
        if (_loading) return;
        if (!_syncBitrate)
        {
            _quality = null;
            _manualBitrate = true;
        }
        HighlightPreset();
        ShowRam();
        SetDirty(true);
    }

    private void DiskBuffer_Changed(object sender, RoutedEventArgs e)
    {
        ShowRam();
        if (_loading) return;
        SetDirty(true);
    }

    private bool DiskBuffer => DiskBufferSwitch.IsChecked == true;

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not Preset preset) return;
        _loading = true;
        Select(ResolutionSeg, preset.Height.ToString());
        SetFps(preset.Fps);
        _quality = RecordingQualityTier.Normal;
        _manualBitrate = false;
        Bitrate.Value = BitrateFor(
            RecordingQualityTier.Normal,
            preset.Height,
            preset.Fps,
            CurrentCodec());
        // Кодек остаётся тем, который выбрали: от него зависит совместимость файла,
        // и менять его за человека из-за нажатия на набор — недопустимо.
        ShowBitrate();
        ShowRam();
        _loading = false;
        HighlightPreset();
        SetDirty(true);
    }

    private void Codec_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not VideoCodec codec) return;
        _selectedCodec = codec;
        BuildCodecs();
        UpdateTenBitRow();
        // Битрейт не трогаем: человек выбрал число сам или взял его из набора,
        // и подмена под другой кодек ломала бы подсветку набора без спроса.
        HighlightPreset();
        SetDirty(true);
    }

    private void Length_Click(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is not int seconds) return;
        CustomLength.Text = seconds.ToString();
        HighlightLength(seconds);
        ShowRam();
        ShowBitrate();   // вес повтора считается от длины буфера
        SetDirty(true);
    }

    private void CustomLength_Commit(object sender, RoutedEventArgs e)
    {
        int seconds = RequestedLength();
        CustomLength.Text = seconds.ToString();
        HighlightLength(seconds);
        ShowRam();
        ShowBitrate();   // вес повтора считается от длины буфера
        SetDirty(true);
    }

    private void CustomLength_Key(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CustomLength_Commit(sender, e);
    }

    private void Digits_Only(object sender, TextCompositionEventArgs e) =>
        e.Handled = !Regex.IsMatch(e.Text, "^[0-9]+$");

    // ---------------- Вспомогательное ----------------

    // У движка есть отдельный фактический предел длительности при текущем
    // битрейте. Не затираем выбранную ранее длину при изменении другого поля.
    private int RequestedLength() =>
        int.TryParse(CustomLength.Text, out int seconds) && seconds == _loadedLength ? seconds : ParseLength();

    private int ParseLength()
    {
        if (!int.TryParse(CustomLength.Text, out int seconds)) seconds = 180;
        int bitrate = Math.Max(1, (int)Bitrate.Value) * 1_000_000;
        int supported = ReplayMemoryPlan.From(Services.Settings.Current).MaximumSeconds(bitrate, DiskBuffer);
        return Math.Clamp(seconds, 5, supported);
    }

    private static void Select(Segmented segmented, string tag)
    {
        foreach (ListBoxItem item in segmented.Items)
            if ((string)item.Tag == tag) { segmented.SelectedItem = item; return; }
        segmented.SelectedIndex = 1;
    }

    /// <summary>Чем кодируется видео: прямой NVENC или энкодер Windows от производителя.</summary>
    private string EncoderName()
    {
        string codec = _selectedCodec switch { VideoCodec.HEVC => "HEVC", VideoCodec.AV1 => "AV1", _ => "H.264" };
        string vendor = _vendor switch
        {
            "" => Loc.Text("видеокарта", "GPU"),
            _ when _vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) => "NVENC",
            _ => _vendor
        };
        return (Loc.English ? $"{codec} on {vendor}, {(QualityModeActive() ? "quality" : "constant bitrate")}" : $"{codec} на {vendor}, {(QualityModeActive() ? "качество" : "ровный битрейт")}");
    }

    /// <summary>
    /// Работает ли «Качество» на самом деле: CQ есть только у прямого NVENC и не для
    /// AV1. Кодировщики Windows (AMD, Intel, запасной путь) и AV1 пишут CBR.
    /// </summary>
    private bool QualityModeActive() =>
        SelectedBitrateMode() == BitrateMode.Quality && _selectedCodec != VideoCodec.AV1
        && _vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);

    private void HighlightLength(int seconds)
    {
        foreach (Button button in Lengths.Children)
            button.Tag = (int)button.DataContext == seconds ? "on" : null;
    }

    /// <summary>Подсветка набора, если текущие значения точно совпали с ним.</summary>
    private void HighlightPreset()
    {
        int height = int.TryParse((string?)(ResolutionSeg.SelectedItem as ListBoxItem)?.Tag, out int h) ? h : 1080;
        int fps = _fps;
        int bitrate = (int)Bitrate.Value;

        foreach (Button button in Presets.Children)
        {
            var preset = (Preset)button.DataContext;
            int presetBitrate = BitrateFor(
                RecordingQualityTier.Normal,
                preset.Height,
                preset.Fps,
                CurrentCodec());
            bool active = preset.Height == height && preset.Fps == fps && presetBitrate == bitrate;
            button.Tag = active ? "on" : null;
        }
    }

    /// <summary>
    /// Битрейт под разрешение и частоту для каждого уровня качества, Мбит/с.
    ///
    /// Ползунок 10–80 сам по себе не подсказывал ничего: человек ставил 45 на 1080p,
    /// потому что «больше — лучше», и получал гигабайт памяти под буфер и вдвое
    /// более тяжёлые файлы без видимой разницы. Числа здесь — те, на которых
    /// картинка перестаёт улучшаться на глаз для соответствующего разрешения.
    /// </summary>
    private static int BitrateFor(RecordingQualityTier quality, int height, int fps, VideoCodec codec) =>
        RecordingQualityPolicy.BitrateMbps(quality, height, fps, codec);

    private VideoCodec CurrentCodec() => _selectedCodec;

    private void ApplyQualityTier()
    {
        if (_quality is not { } tier) return;
        _syncBitrate = true;
        try { Bitrate.Value = BitrateFor(tier, SelectedHeight(), _fps, CurrentCodec()); }
        finally { _syncBitrate = false; }
    }

    private int SelectedHeight() =>
        int.TryParse((ResolutionSeg.SelectedItem as ListBoxItem)?.Tag?.ToString(), out int h) ? h : 1080;

    private int _fps = 60;
    private bool _syncFps;

    private void SetFps(int value, bool typing = false)
    {
        _syncFps = true;
        try
        {
            _fps = Math.Clamp(value, AppSettings.MinFps, AppSettings.MaxFps);
            if (!typing) CustomFps.Text = _fps.ToString();
            FpsSeg.SelectedItem = FpsSeg.Items.Cast<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == _fps.ToString());
        }
        finally { _syncFps = false; }
    }

    private void ChangeFps(int value, bool typing = false)
    {
        SetFps(value, typing);
        ApplyQualityTier();
        HighlightPreset();
        ShowRam();
        SetDirty(true);
    }

    private void CustomFps_Changed(object sender, TextChangedEventArgs e)
    {
        if (_syncFps || _loading) return;
        if (int.TryParse(CustomFps.Text, out int fps) && fps is >= AppSettings.MinFps and <= AppSettings.MaxFps)
            ChangeFps(fps, typing: true);
    }

    private void CustomFps_Commit(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(CustomFps.Text, out int fps) && fps != _fps) ChangeFps(fps);
        else SetFps(_fps);
    }

    private void CustomFps_Key(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CustomFps_Commit(sender, e);
    }

    private int SelectedHz => (Monitor.SelectedItem as ComboBoxItem)?.Tag is MonitorDescription m ? m.RefreshHz : 0;

    private void UpdateMonitorFps()
    {
        int hz = SelectedHz;
        MonitorFps.IsEnabled = hz >= AppSettings.MinFps;
        MonitorFps.Content = hz == 0 ? Loc.Text("Частота неизвестна", "Unknown refresh rate")
            : hz > AppSettings.MaxFps ? (Loc.English ? $"{hz} Hz → {AppSettings.MaxFps} FPS" : $"{hz} Гц → {AppSettings.MaxFps} FPS") : (Loc.English ? $"Match display · {hz} Hz" : $"Как монитор · {hz} Гц");
        MonitorFps.ToolTip = Loc.Text("Подставить частоту выбранного экрана", "Use the refresh rate of the selected display");
    }

    private void MonitorFps_Click(object sender, RoutedEventArgs e) => ChangeFps(SelectedHz);

    private void ShowBitrate()
    {
        int value = (int)Bitrate.Value;
        BitrateValue.Text = (Loc.English ? $"{value} Mbps" : $"{value} Мбит/с");

        // Вес именно ВАШЕГО повтора, а не абстрактной минуты: длина буфера задана
        // рядом, и человек хочет знать, во что обойдётся файл, который он сохранит.
        int seconds = ParseLength();
        // В режиме качества размер зависит от игры: честно показываем только потолок
        bool quality = QualityModeActive();
        double factor = quality ? 2 : 1;
        string prefix = quality ? Loc.Text("до", "up to") : "≈";
        double clipMb = value * 0.125 * seconds * factor;
        KvMinute.Text = (Loc.English ? $"{prefix} {value * 0.125 * 60 * factor:0} MB" : $"{prefix} {value * 0.125 * 60 * factor:0} МБ");
        KvClip.Text = clipMb >= 1024 ? (Loc.English ? $"{prefix} {clipMb / 1024:0.#} GB" : $"{prefix} {clipMb / 1024:0.#} ГБ") : (Loc.English ? $"{prefix} {clipMb:0} MB" : $"{prefix} {clipMb:0} МБ");
        KvEncoder.Text = Loc.Text("Оценка · ", "Estimate · ") + EncoderName();
        ShowBitrateMode();   // фактический режим зависит и от кодека

    }

    /// <summary>«30 секунд», «2 минуты», «3 мин 30 сек» — как человек это произносит.</summary>
    private static string LengthWords(int seconds)
    {
        if (Loc.English) return Loc.Duration(seconds);
        if (seconds < 60) return $"{seconds} сек";
        int minutes = seconds / 60, rest = seconds % 60;
        string m = (minutes % 10, minutes % 100) switch
        {
            (1, not 11) => $"{minutes} минуту",
            (2 or 3 or 4, not (12 or 13 or 14)) => $"{minutes} минуты",
            _ => $"{minutes} минут"
        };
        return rest == 0 ? m : $"{m} {rest} сек";
    }

    private void ShowRam()
    {
        // Столько же считает ReplayVideoBuffer.Allocate: длительность плюс запас на
        // GOP и всплески битрейта, плюс блок под сохранение, округлённые вверх до
        // блоков по 16 МБ. Это предел: адреса резервируются сразу, а память выдаётся
        // блоками по мере заполнения (NativeArenaStorage), так что в диспетчере задач
        // она растёт до этой цифры, но не выше.
        int seconds = ParseLength();
        long bitrate = Math.Max(1, (int)Bitrate.Value) * 1_000_000L;
        bool disk = DiskBuffer;
        long bytes = ReplayVideoBuffer.AllocatedCapacityBytes(bitrate, seconds, disk);
        var memory = ReplayMemoryPlan.From(Services.Settings.Current);
        int supported = memory.MaximumSeconds(bitrate, disk);
        if (!disk) bytes += memory.AudioBytes(seconds, includeSnapshot: false);
        string size = bytes >= 1L << 30 ? (Loc.English ? $"{bytes / (double)(1L << 30):0.#} GB" : $"{bytes / (double)(1L << 30):0.#} ГБ") : (Loc.English ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / (1024 * 1024)} МБ");
        EstBig.Text = size;
        EstWhere.Text = disk ? Loc.Text("на диске", "on disk") : Loc.Text("в памяти", "in memory");
        string held = disk
            ? (Loc.English ? $"Disk space needed for a {LengthWords(seconds)} buffer. RAM use is minimal." : $"Столько займёт файл буфера на {LengthWords(seconds)}. Память почти не тратится.")
            : (Loc.English ? $"Memory limit for a {LengthWords(seconds)} buffer." : $"Предел памяти для буфера на {LengthWords(seconds)}.");
        RamEstimate.Text = seconds >= supported
            ? (Loc.English ? $"{held} Maximum duration at this bitrate is {LengthWords(supported)}." : $"{held} Это предел для такого битрейта: {LengthWords(supported)}.")
            : (Loc.English ? $"{held} Memory is allocated as the replay buffer fills." : $"{held} Размер ограничен заранее, память занимается по мере заполнения повтора.");
    }

    /// <summary>
    /// Плашка «есть несохранённое» живёт в окне, а не на странице: так она видна
    /// всегда, а не только если долистать до низа.
    /// </summary>
    private void SetDirty(bool dirty)
    {
        if (_dirty == dirty) return;
        _dirty = dirty;

        ReportPending(dirty);
    }
}
