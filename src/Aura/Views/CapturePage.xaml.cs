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

    public override string Title => "Видео";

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

    private static readonly Preset[] AllPresets =
    [
        new("Экономный", "720p, 30 кадров", 720, 30),
        new("Обычный", "1080p, 60 кадров", 1080, 60),
        new("Высокий", "1440p, 60 кадров", 1440, 60),
        new("Максимум", "4K, 60 кадров", 2160, 60)
    ];

    public CapturePage()
    {
        InitializeComponent();
        AddTips(Aside, "video");

        // Подписка ПОСЛЕ разбора разметки: присвоение Minimum само поднимает
        // ValueChanged, а обработчик читает поля, которых в тот момент ещё нет.
        Bitrate.ValueChanged += Bitrate_Changed;

        BuildPresets();
        BuildLengths();
        // Курсор пишется на любой версии Windows: на «десятке» кадры берутся через
        // Desktop Duplication, и раньше переключатель там был неактивен с подписью
        // «не работает» — теперь приложение дорисовывает курсор само.
        // При каждом возврате на страницу Loaded срабатывает заново: неприменённые
        // правки при этом не трогаем.
        Loaded += (_, _) => { if (!_dirty) LoadFromSettings(); };
        // Узкое окно: панель справа уходит, список занимает всю ширину
        SizeChanged += (_, _) =>
        {
            bool wide = ActualWidth >= 820;
            AsideCol.Width = new GridLength(wide ? 300 : 0);
            Aside.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    /// <summary>Неприменённые правки переживают уход в другой раздел.</summary>
    public override void OnShown() { if (!_dirty) LoadFromSettings(); }

    public override void ApplyPending() => Apply_Click(this, new RoutedEventArgs());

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
        $"{BitrateFor(RecordingQualityTier.Normal, preset.Height, preset.Fps, CurrentCodec())} Мбит/с";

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
        seconds < 60 ? $"{seconds} с" : $"{seconds / 60} мин";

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
            ? "Меньше полос на градиентах. Если кодировщик поддерживает 10 бит, потребуется больше видеопамяти"
            : "Доступно с кодеками HEVC и AV1";
    }

    private void BuildCodecs()
    {
        Codecs.Children.Clear();
        (VideoCodec Codec, string Name, string Detail, string Tile, string Color)[] all =
        [
            (VideoCodec.H264, "H.264", "Открывается везде и всегда", "Ico.Film", "BlueBrush"),
            (VideoCodec.HEVC, "HEVC", "Для той же чёткости часто хватает меньшего битрейта", "Ico.Film", "PurpleBrush"),
            (VideoCodec.AV1, "AV1", "Самые лёгкие файлы, нужна новая видеокарта", "Ico.Cpu", "GrayBrush")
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
                     : !hasEncoder ? "Видеокарта не поддерживает"
                     : "Эта Windows не сохраняет AV1",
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
        _loading = true;
        var s = Services.Settings.Current;
        _selectedCodec = s.Codec;

        Select(ResolutionSeg, s.VerticalResolution.ToString());
        Select(FpsSeg, s.Fps.ToString());
        Bitrate.Value = s.BitrateMbps;
        ShowBitrate();
        SelectBitrateMode(s.BitrateMode);

        try { (_vendor, _supported) = HardwareEncoders.ProbeSupport(); } catch { }
        if (_supported.Count == 0) _supported = [VideoCodec.H264, VideoCodec.HEVC];
        BuildCodecs();

        CustomLength.Text = s.ReplayLengthSeconds.ToString();
        HighlightLength(s.ReplayLengthSeconds);
        ShowRam();
        ShowBitrate();   // вес повтора считается от длины буфера — она задана только сейчас

        DiskBufferSwitch.IsChecked = s.ReplayBufferOnDisk;
        ShowRam();
        FillMonitors(s);
        CursorSwitch.IsChecked = s.RecordCursor;
        TenBitSwitch.IsChecked = s.BitDepth != VideoBitDepth.Eight;
        UpdateTenBitRow();

        HighlightPreset();
        _loading = false;
        SetDirty(false);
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
        catch { }
        if (Monitor.Items.Count == 0) Monitor.Items.Add(new ComboBoxItem { Content = "Мониторы недоступны" });
        Monitor.SelectedIndex = -1;
        foreach (ComboBoxItem item in Monitor.Items)
            if (item.Tag is MonitorDescription m &&
                (!string.IsNullOrEmpty(s.MonitorDeviceId)
                    ? string.Equals(m.DeviceId, s.MonitorDeviceId, StringComparison.OrdinalIgnoreCase)
                    : m.Index == s.MonitorIndex)) Monitor.SelectedItem = item;
        if (Monitor.SelectedIndex < 0)
        {
            Monitor.Items.Insert(0, new ComboBoxItem { Content = "Выбранный монитор отключён", Tag = null });
            Monitor.SelectedIndex = 0;
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        int replayLength = ParseLength();
        Services.Settings.Update(s =>
        {
            s.VerticalResolution = int.Parse((string)((ListBoxItem)ResolutionSeg.SelectedItem).Tag);
            s.Fps = int.Parse((string)((ListBoxItem)FpsSeg.SelectedItem).Tag);
            s.BitrateMbps = (int)Bitrate.Value;
            s.BitrateMode = SelectedBitrateMode();
            s.Codec = _selectedCodec;
            s.ReplayLengthSeconds = replayLength;
            s.ReplayBufferOnDisk = DiskBufferSwitch.IsChecked == true;
            s.RecordCursor = CursorSwitch.IsChecked == true;
            // Auto, а не Ten: там, где десять бит не поддержаны, запись обязана
            // молча остаться восьмибитной, а не падать в ошибку.
            s.BitDepth = TenBitSwitch.IsChecked == true ? VideoBitDepth.Auto : VideoBitDepth.Eight;
            if (Monitor.SelectedItem is ComboBoxItem { Tag: MonitorDescription monitor } && !string.IsNullOrEmpty(monitor.DeviceId))
            {
                s.MonitorIndex = monitor.Index;
                s.MonitorDeviceId = monitor.DeviceId;
            }
        }, "video");
        CustomLength.Text = Services.Settings.Current.ReplayLengthSeconds.ToString();
        HighlightLength(Services.Settings.Current.ReplayLengthSeconds);
        SetDirty(false);
    }

    private void Revert_Click(object sender, RoutedEventArgs e) => LoadFromSettings();

    // ---------------- Обработчики ----------------

    // У Click и SelectionChanged разные делегаты, поэтому две обёртки на одну логику
    private void VideoSelection_Changed(object sender, SelectionChangedEventArgs e) => Video_Changed(sender, e);

    private void Video_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        // Разрешение или частота изменились — держимся того же УРОВНЯ качества,
        // а не числа: 30 Мбит/с это «высокое» для 1080p и «лёгкое» для 4K.
        if (QualityForCurrent() is RecordingQualityTier quality)
            Bitrate.Value = BitrateFor(quality, SelectedHeight(), SelectedFps(), CurrentCodec());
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
            ? "Целевой битрейт задан ползунком. На спокойных сценах файл может быть меньше"
            : !QualityModeActive()
                ? "Для этого кодека или видеокарты пока только ровный битрейт, как в экономии"
                : "Заданный битрейт ориентир, а не среднее: спокойные сцены легче, в динамике до двух заданных";
    }

    private void Bitrate_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ShowBitrate();
        if (_loading) return;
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
        Select(FpsSeg, preset.Fps.ToString());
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
        ShowBitrate();   // кодек меняет оценку режима и размера и без движения ползунка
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
        int seconds = ParseLength();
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

    private int ParseLength()
    {
        if (!int.TryParse(CustomLength.Text, out int seconds)) seconds = 180;
        int bitrate = Math.Max(1, (int)Bitrate.Value) * 1_000_000;
        int supported = Math.Min(1800, ReplayVideoBuffer.MaximumDurationSeconds(bitrate, DiskBuffer));
        return Math.Clamp(seconds, 5, supported);
    }

    private static void Select(Segmented segmented, string tag)
    {
        foreach (ListBoxItem item in segmented.Items)
            if ((string)item.Tag == tag) { segmented.SelectedItem = item; return; }
        segmented.SelectedIndex = 1;
    }

    /// <summary>Чем кодируется видео: прямой NVENC или энкодер Windows от производителя.</summary>
    private bool DirectAvailable => !VideoEncoder.DirectNvencDisabled && NvencSession.Available(_vendor);

    private string EncoderName()
    {
        string codec = _selectedCodec switch { VideoCodec.HEVC => "HEVC", VideoCodec.AV1 => "AV1", _ => "H.264" };
        string vendor = _vendor switch
        {
            "" => "видеокарта",
            _ when DirectAvailable => "NVENC",
            "NVIDIA" => "MFT",
            _ => _vendor
        };
        return $"{codec} на {vendor}, {(QualityModeActive() ? "качество" : "ровный битрейт")}";
    }

    /// <summary>
    /// Оценка до запуска. CQ есть только у прямого NVENC и не для
    /// AV1. Кодировщики Windows (AMD, Intel, запасной путь) и AV1 пишут CBR.
    /// </summary>
    private bool QualityModeActive() =>
        SelectedBitrateMode() == BitrateMode.Quality && _selectedCodec != VideoCodec.AV1
        && DirectAvailable;

    private void HighlightLength(int seconds)
    {
        foreach (Button button in Lengths.Children)
            button.Tag = (int)button.DataContext == seconds ? "on" : null;
    }

    /// <summary>Подсветка набора, если текущие значения точно совпали с ним.</summary>
    private void HighlightPreset()
    {
        int height = int.TryParse((string?)(ResolutionSeg.SelectedItem as ListBoxItem)?.Tag, out int h) ? h : 1080;
        int fps = int.TryParse((string?)(FpsSeg.SelectedItem as ListBoxItem)?.Tag, out int f) ? f : 60;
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

    /// <summary>Границы ползунка. Совпадают с Minimum/Maximum в разметке.</summary>
    private VideoCodec CurrentCodec() => _selectedCodec;

    /// <summary>Какому уровню соответствует текущий битрейт; null — ни одному.</summary>
    private RecordingQualityTier? QualityForCurrent()
    {
        int height = SelectedHeight(), fps = SelectedFps(), value = (int)Bitrate.Value;
        foreach (RecordingQualityTier quality in Enum.GetValues<RecordingQualityTier>())
            if (BitrateFor(quality, height, fps, CurrentCodec()) == value) return quality;
        return null;
    }

    private int SelectedHeight() =>
        int.TryParse((ResolutionSeg.SelectedItem as ListBoxItem)?.Tag?.ToString(), out int h) ? h : 1080;

    private int SelectedFps() =>
        int.TryParse((FpsSeg.SelectedItem as ListBoxItem)?.Tag?.ToString(), out int f) ? f : 60;

    private void ShowBitrate()
    {
        int value = (int)Bitrate.Value;
        BitrateValue.Text = $"{value} Мбит/с";

        // Вес именно ВАШЕГО повтора, а не абстрактной минуты: длина буфера задана
        // рядом, и человек хочет знать, во что обойдётся файл, который он сохранит.
        int seconds = ParseLength();
        // В режиме качества размер зависит от игры: честно показываем только потолок
        bool quality = QualityModeActive();
        double factor = quality ? 2 : 1;
        string prefix = quality ? "до" : "≈";
        double clipMb = value * 0.125 * seconds * factor;
        KvMinute.Text = $"{prefix} {value * 0.125 * 60 * factor:0} МБ";
        KvClip.Text = clipMb >= 1024 ? $"{prefix} {clipMb / 1024:0.#} ГБ" : $"{prefix} {clipMb:0} МБ";
        KvEncoder.Text = EncoderName();
        ShowBitrateMode();   // фактический режим зависит и от кодека

    }

    /// <summary>«30 секунд», «2 минуты», «3 мин 30 сек» — как человек это произносит.</summary>
    private static string LengthWords(int seconds)
    {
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
        int supported = Math.Min(1800, ReplayVideoBuffer.MaximumDurationSeconds(bitrate, disk));
        string size = bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} ГБ" : $"{bytes / (1024 * 1024)} МБ";
        EstBig.Text = size;
        EstWhere.Text = disk ? "на диске" : "в памяти";
        string held = disk
            ? $"Столько займёт файл буфера на {LengthWords(seconds)}. Память почти не тратится."
            : $"Предел памяти для буфера на {LengthWords(seconds)}.";
        RamEstimate.Text = seconds >= supported
            ? $"{held} Это предел для такого битрейта: {LengthWords(supported)}."
            : $"{held} Размер ограничен заранее, память занимается по мере заполнения повтора.";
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
