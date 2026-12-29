using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Aura.Controls;
using Aura.Core.Encoding;
using Aura.Core.Engine;
using Aura.Core.Hardware;
using Aura.Core.Logging;
using Aura.Core.Settings;   // VideoCodec
using Aura.Core.SystemIntegration;   // TrustedUrl

namespace Aura.Views;

/// <summary>Видеокарта, живая нагрузка конвейера записи и характеристики компьютера.</summary>
public partial class SystemPage : PageBase
{
    private HardwareInfo? _info;
    private NvidiaDriverStatus? _driver;
    private GpuInfo? _displayedGpu;
    private CancellationTokenSource? _driverRequest;
    private int _loadVersion;

    public override string Title => Loc.Text("Система", "System");

    public SystemPage()
    {
        InitializeComponent();
        BuildLoadRows();
        _load.Tick += (_, _) => ShowLoad();

        // Пять плиток в ряд помещаются только на широком окне; дальше они
        // переносятся, а не сжимаются в нечитаемые столбики.
        SizeChanged += (_, _) => Load.Columns = ActualWidth < 560 ? 2 : ActualWidth < 760 ? 3 : 5;
    }

    /// <summary>
    /// Кнопки «Обновить» в шапке больше нет: железо между открытиями раздела не
    /// меняется, а нажимать её было незачем. Данные перечитываются сами при каждом
    /// заходе — этого достаточно и для замены видеокарты, и для смены драйвера.
    /// </summary>
    public override void OnShown()
    {
        _ = LoadAsync();
        ResetLoadBaseline();
        ShowLoad();
        _load.Start();
    }

    public override void OnLanguageChanged()
    {
        BuildLoadRows();
        ResetDriverState();
        if (IsPageActive) ShowSpecs();
    }

    public override void OnHidden()
    {
        _load.Stop();
        ++_loadVersion;
        ResetDriverState();
    }

    /// <summary>
    /// Записью занимается дискретная видеокарта, а WMI обычно первой отдаёт
    /// встроенную — показываем ту, на которой реально работает энкодер.
    /// </summary>
    private static GpuInfo? MainGpu(HardwareInfo info)
    {
        string[] discrete = ["geforce", "rtx", "gtx", "radeon rx", "arc"];
        return info.Gpus.FirstOrDefault(g => discrete.Any(d => g.Name.Contains(d, StringComparison.OrdinalIgnoreCase)))
               ?? info.Gpus.FirstOrDefault();
    }

    private async Task LoadAsync()
    {
        int version = ++_loadVersion;
        try
        {
            var info = await HardwareInfoService.CollectAsync();
            if (version != _loadVersion) return;
            _info = info;
            ShowSpecs();
        }
        catch (Exception ex) { Log.Warn("HW", $"Сведения о системе: {ex.Message}"); }
    }

    private void ShowSpecs()
    {
        if (_info is null) return;
        Specs.Children.Clear();
        AddSpec(Loc.Text("Процессор", "CPU"), (Loc.English ? $"{CleanCpu(_info.Cpu)}, {_info.CpuCores} cores and {_info.CpuThreads} threads" : $"{CleanCpu(_info.Cpu)}, {_info.CpuCores} ядер и {_info.CpuThreads} потоков"));
        AddSpec(Loc.Text("Оперативная память", "Memory"), _info.RamTotal.Replace(" · ", ", "));
        _gpuSpec = AddSpec(Loc.Text("Видеокарта", "GPU"), "");
        ShowGpu(Services.Engine.CurrentVideo);

        AddSpec(Loc.Text("Материнская плата", "Motherboard"), CleanBoard(_info.Motherboard));
        AddSpec(Loc.Text("Система", "System"), _info.Os.Replace("Майкрософт ", "").Replace("Microsoft ", ""));
        // Папки записей здесь нет намеренно: это не характеристика компьютера,
        // а настройка, и живёт она в разделе «Файлы».
        AddSpec(Loc.Text("Экран", "Display"), _info.Display.Replace(" @ ", ", ").Replace(" · ", ", "));
    }

    private TextBlock? _gpuSpec;

    /// <summary>
    /// Версия драйвера так, как её пишет NVIDIA: из «32.0.16.1714» — «617.14».
    /// Windows хранит номер в своём формате, а на сайте и в уведомлениях он другой.
    /// </summary>
    internal static string NvidiaDriver(string windowsVersion) =>
        NvidiaDriverService.WmiToGeforceVersion(windowsVersion);

    private GpuInfo? DisplayedGpu(ActiveVideoStream? video)
    {
        if (_info is null) return null;
        return video is { } active
            ? _info.Gpus.FirstOrDefault(g => string.Equals(g.Name, active.Adapter, StringComparison.OrdinalIgnoreCase))
            : MainGpu(_info);
    }

    private void ShowGpu(ActiveVideoStream? video)
    {
        GpuInfo? gpu = DisplayedGpu(video);
        string? name = video is { } active ? active.Adapter : gpu?.Name;
        bool nvidia = name?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true;
        string driver = gpu is null ? "" : nvidia ? NvidiaDriver(gpu.DriverVersion) : gpu.DriverVersion;
        string title = name ?? Loc.Text("Видеокарта не определена", "GPU not detected");
        if (GpuName.Text != title || _displayedGpu != gpu)
        {
            GpuName.Text = title;
            GpuIcon.Data = (Geometry)FindResource(nvidia ? "Ico.Nvidia" : "Ico.Chip");
            GpuIcon.Filled = nvidia;
            GpuIcon.Foreground = nvidia
                ? new SolidColorBrush(Color.FromRgb(0x76, 0xB9, 0x00))
                : (Brush)FindResource("Tx2Brush");
            _displayedGpu = gpu;
            ResetDriverState();
        }
        string source = video is { } stream ? SystemMetricsText.Video(stream)
            : Loc.Text("Поток не активен", "No active stream");
        GpuSub.Text = string.IsNullOrEmpty(driver) ? source
            : $"{Loc.Text("Драйвер", "Driver")} {driver} · {source}";
        GpuSub.ToolTip = video is { AdapterLuid: long luid } ? $"{source} · LUID 0x{luid:X16}" : source;
        if (_gpuSpec is null) return;
        string spec = name is null ? "—" : ShortGpu(name);
        if (!string.IsNullOrWhiteSpace(gpu?.Vram)) spec += $" {gpu.Vram}";
        if (video is { } current && Services.Engine.VideoMemory is { } vram)
        {
            if (current.CaptureAdapter is string capture && capture != current.Adapter)
                spec += Loc.English ? $" · Capture on {capture}" : $" · Захват на {capture}";
            spec += Loc.English ? $" · Aura process, DXGI {vram.UsedMb} MiB" : $" · Процесс Aura, DXGI {vram.UsedMb} МиБ";
        }
        _gpuSpec.Text = spec;
        _gpuSpec.ToolTip = spec;
    }


    /// <summary>«AMD Ryzen 5 9600X 6-Core Processor» — число ядер и так стоит рядом.</summary>
    internal static string CleanCpu(string cpu)
    {
        string clean = System.Text.RegularExpressions.Regex.Replace(cpu, @"\s+\d+-Core Processor|\(R\)|\(TM\)|\s+CPU\b|\s+Processor\b", "");
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s+@.*$", "");
        return System.Text.RegularExpressions.Regex.Replace(clean, @"\s{2,}", " ").Trim();
    }

    /// <summary>«Gigabyte Technology Co., Ltd. B650 GAMING X AX V2» — «Gigabyte B650 GAMING X AX V2».</summary>
    internal static string CleanBoard(string board)
    {
        string clean = System.Text.RegularExpressions.Regex.Replace(board,
            @"\b(Technology|Co\.,?\s*Ltd\.?|Ltd\.?|Inc\.?|Corporation|Corp\.?|COMPUTER|International)(?=\s|,|$),?",
            "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"\s{2,}", " ").Trim(' ', ',', '.');
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"^ASUSTeK\b", "ASUS", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        clean = System.Text.RegularExpressions.Regex.Replace(clean, @"^Micro-Star\b", "MSI", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return clean.Length > 0 ? clean : board;
    }

    private static string ShortGpu(string name) =>
        name.Replace("NVIDIA GeForce ", "").Replace("NVIDIA ", "").Replace("AMD Radeon ", "Radeon ");

    private TextBlock AddSpec(string name, string value)
    {
        var row = new AdaptiveRow { Margin = new Thickness(16, 12, 16, 12) };
        row.Children.Add(new TextBlock { Text = name, Style = (Style)FindResource("RowLabel"),
                                         FontWeight = FontWeights.Normal, Foreground = (Brush)FindResource("Tx2Brush") });
        var text = new TextBlock
        {
            Text = value,
            Style = (Style)FindResource("RowLabel"),
            TextAlignment = TextAlignment.Right,
            MaxWidth = 460,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = value
        };
        row.Children.Add(text);
        Specs.Children.Add(row);
        return text;
    }

    // ---------------- Нагрузка сейчас ----------------

    /// <summary>
    /// Живые счётчики конвейера. Обновляются раз в секунду и только пока раздел
    /// открыт: крутить таймер на невидимой странице незачем.
    ///
    /// Скорости считаются разницей нарастающих счётчиков движка за реальный
    /// промежуток между тиками, а не делением на «1 секунду» — таймер WPF может
    /// опоздать под нагрузкой, и деление на константу давало бы завышенные fps.
    /// </summary>
    private readonly System.Windows.Threading.DispatcherTimer _load =
        new() { Interval = TimeSpan.FromSeconds(1) };

    private (long Received, long Accepted, long Encoded, long Dropped, long Duplicated) _prevFrames;
    private TimeSpan _prevCpu;
    private long _prevStamp;

    /// <summary>
    /// Одна плитка нагрузки: подпись, крупное число, пояснение и линия за последние
    /// сорок секунд. Ссылки держим на элементы, а не перестраиваем плитку каждую
    /// секунду: пересборка мигала бы текстом.
    /// </summary>
    private sealed record LoadTile(TextBlock Value, TextBlock Unit, TextBlock Sub,
                                   System.Windows.Shapes.Polyline Line, List<double> History);

    private readonly Dictionary<string, LoadTile> _tiles = [];

    private const int HistoryLength = 40;

    /// <summary>Зелёная линия у кадров: это главное, ради чего раздел открывают.</summary>
    private static (string Name, bool Accent)[] LoadTiles =>
    [
        (Loc.Text("Захват", "Capture"), true),
        (Loc.Text("Кодирование", "Encoding"), true),
        (Loc.Text("Процессор", "CPU"), false),
        (Loc.Text("Оперативка", "Memory"), false),
        (Loc.Text("Буфер видео", "Video buffer"), false)
    ];

    private void BuildLoadRows()
    {
        Load.Children.Clear();
        _tiles.Clear();

        for (int n = 0; n < LoadTiles.Length; n++)
        {
            var (name, accent) = LoadTiles[n];
            var caption = new TextBlock { Text = name, Style = (Style)FindResource("Caption") };

            // Число и единица рядом: единица мельче и приглушена, иначе «60 кадр/с»
            // читается как одно длинное число и плитка теряет главное.
            var value = new TextBlock { Text = "…", Style = (Style)FindResource("Numeral"), FontSize = 22 };
            var unit = new TextBlock
            {
                Style = (Style)FindResource("Caption3"),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(5, 0, 0, 4)
            };
            var valueRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            valueRow.Children.Add(value);
            valueRow.Children.Add(unit);

            var sub = new TextBlock
            {
                Style = (Style)FindResource("Caption3"),
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };

            var line = new System.Windows.Shapes.Polyline
            {
                Stroke = (Brush)FindResource(accent ? "AccentBrush" : "Tx3Brush"),
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                Opacity = accent ? 0.9 : 0.6,
                Stretch = Stretch.None
            };
            var chart = new Grid { Height = 18, Margin = new Thickness(0, 10, 0, 0), ClipToBounds = true };
            chart.Children.Add(line);
            var history = new List<double>();
            chart.SizeChanged += (_, _) => Draw(line, history, chart.ActualWidth, chart.ActualHeight);

            var panel = new StackPanel();
            panel.Children.Add(caption);
            panel.Children.Add(valueRow);
            panel.Children.Add(sub);
            panel.Children.Add(chart);

            _tiles[name] = new LoadTile(value, unit, sub, line, history);

            Load.Children.Add(new Border
            {
                Padding = new Thickness(16, 14, 16, 14),
                BorderBrush = (Brush)FindResource("SepBrush"),
                BorderThickness = new Thickness(n == 0 ? 0 : 1, 0, 0, 0),
                Child = panel
            });
        }
    }

    /// <summary>
    /// Линия за последние секунды. Масштаб по своим же значениям, но не уже 10%
    /// от среднего: иначе ровные 60 кадров с дрожью в сотые рисовались бы пилой.
    /// </summary>
    private static void Draw(System.Windows.Shapes.Polyline line, List<double> history, double width, double height)
    {
        var points = new PointCollection();
        if (history.Count >= 2 && width > 0 && height > 0)
        {
            double min = history.Min(), max = history.Max();
            double mean = history.Average();
            double span = Math.Max(max - min, Math.Max(Math.Abs(mean) * 0.1, 1e-6));
            double mid = (max + min) / 2;
            double step = width / (HistoryLength - 1);
            double x = width - step * (history.Count - 1);
            foreach (double v in history)
            {
                double y = height / 2 - (v - mid) / span * (height - 3);
                points.Add(new Point(x, Math.Clamp(y, 1.5, height - 1.5)));
                x += step;
            }
        }
        line.Points = points;
    }

    /// <summary>spark меньше нуля: точку в линию не добавляем.</summary>
    private void Show(string name, string value, string unit, string sub, double spark, bool alarm = false)
    {
        if (!_tiles.TryGetValue(name, out var tile)) return;
        tile.Value.Text = value;
        tile.Unit.Text = unit;
        tile.Sub.Text = sub;
        tile.Value.Foreground = (Brush)FindResource(alarm ? "RecBrush" : "TxBrush");

        if (spark >= 0)
        {
            tile.History.Add(spark);
            if (tile.History.Count > HistoryLength) tile.History.RemoveAt(0);
        }
        if (tile.Line.Parent is FrameworkElement chart)
            Draw(tile.Line, tile.History, chart.ActualWidth, chart.ActualHeight);
    }

    private void ResetLoadBaseline()
    {
        _prevFrames = Services.Engine.FrameCounters;
        using var process = Process.GetCurrentProcess();
        _prevCpu = process.TotalProcessorTime;
        _prevStamp = Stopwatch.GetTimestamp();
        _prevGeneration = Services.Engine.CurrentVideo?.Generation;
        _hostCpu.Clear();
    }

    private long? _prevGeneration;
    private readonly Dictionary<int, (TimeSpan Cpu, long Stamp)> _hostCpu = [];

    private string ReadHost(string title, int pid, long stamp)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var cpu = process.TotalProcessorTime;
            string cpuValue = "…";
            if (_hostCpu.TryGetValue(pid, out var previous) && cpu >= previous.Cpu && stamp > previous.Stamp)
            {
                double elapsed = Stopwatch.GetElapsedTime(previous.Stamp, stamp).TotalSeconds;
                double percent = (cpu - previous.Cpu).TotalSeconds / elapsed / Environment.ProcessorCount * 100;
                cpuValue = $"{percent:F1}%";
            }
            _hostCpu[pid] = (cpu, stamp);
            return $"{title} (PID {pid}) · CPU {cpuValue} · {Loc.Text("рабочий набор", "working set")} {Core.Storage.ByteSize.Format(process.WorkingSet64)}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _hostCpu.Remove(pid);
            return $"{title} (PID {pid}) · {Loc.Text("нет данных", "unavailable")}";
        }
    }

    private void ShowLoad()
    {
        var video = Services.Engine.CurrentVideo;
        ShowGpu(video);
        LoadHint.Text = Services.Engine.State switch
        {
            EngineState.CaptureBlocked => Loc.Text("захват не восстановился", "capture blocked"),
            EngineState.Recovering => Loc.Text("восстановление", "recovering"),
            EngineState.Stopped => Loc.Text("повтор выключен", "replay off"),
            _ => ""
        };
        if (video is not { } stream || _prevGeneration != stream.Generation)
        {
            foreach (var tile in _tiles.Values) tile.History.Clear();
            foreach (var name in _tiles.Keys) Show(name, "…", "", "", -1);
            LoadDetails.Visibility = Visibility.Collapsed;
            ResetLoadBaseline();
            return;
        }

        long stamp = Stopwatch.GetTimestamp();
        double seconds = (stamp - _prevStamp) / (double)Stopwatch.Frequency;
        if (seconds < 0.2) return;

        var frames = Services.Engine.FrameCounters;
        if (frames.Accepted < _prevFrames.Accepted || frames.Encoded < _prevFrames.Encoded ||
            frames.Dropped < _prevFrames.Dropped || frames.Duplicated < _prevFrames.Duplicated)
        {
            ResetLoadBaseline();
            return;
        }

        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        double capture = (frames.Accepted - _prevFrames.Accepted) / seconds;
        double encoded = (frames.Encoded - _prevFrames.Encoded) / seconds;
        long dropped = frames.Dropped - _prevFrames.Dropped;
        long duplicated = frames.Duplicated - _prevFrames.Duplicated;
        double cpuPercent = Math.Max(0, (cpu - _prevCpu).TotalSeconds / seconds / Environment.ProcessorCount * 100);
        _prevFrames = frames;
        _prevCpu = cpu;
        _prevStamp = stamp;

        Show(Loc.Text("Захват", "Capture"), $"{capture:0}", Loc.Text("кадр/с", "fps"),
             Loc.English ? $"target {stream.Fps}, repeats {duplicated}" : $"цель {stream.Fps}, повторов {duplicated}", capture);
        Show(Loc.Text("Кодирование", "Encoding"), $"{encoded:0}", Loc.Text("кадр/с", "fps"),
             Loc.English ? $"queue drops {dropped}" : $"отказы очереди {dropped}", encoded,
             alarm: dropped > 0 || FreezeStats.OutputSlow(encoded, stream.Fps));

        long ram = process.WorkingSet64;
        Show(Loc.Text("Оперативка", "Memory"), Core.Storage.ByteSize.Format(ram), "",
             Loc.Text("рабочий набор Aura", "Aura working set"), ram);
        Show(Loc.Text("Процессор", "CPU"), cpuPercent.ToString("0.#", Loc.Culture), "%",
             Loc.Text("процесс Aura", "Aura process"), cpuPercent);
        var buffer = Services.Engine.CurrentStorage;
        Show(Loc.Text("Буфер видео", "Video buffer"),
             buffer.Enabled ? Core.Storage.ByteSize.Format(buffer.VideoBytes) : "—", "",
             SystemMetricsText.Storage(buffer), buffer.Enabled ? buffer.VideoBytes : -1);

        PipelineDetails.Text = SystemMetricsText.PipelineDetails(stream, frames.Dropped);
        BufferDetails.Text = SystemMetricsText.BufferDetails(buffer);
        BufferDetails.Visibility = buffer.Enabled ? Visibility.Visible : Visibility.Collapsed;
        var hosts = new List<string>(2);
        if (stream.CaptureHostPid is int capturePid) hosts.Add(ReadHost("DDA", capturePid, stamp));
        if (stream.EncoderHostPid is int encoderPid) hosts.Add(ReadHost("NVENC", encoderPid, stamp));
        HostDetails.Text = string.Join(Environment.NewLine, hosts);
        HostDetails.Visibility = hosts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadDetails.Visibility = Visibility.Visible;
    }


    // ---------------- Драйвер ----------------

    private async void CheckDriver_Click(object sender, RoutedEventArgs e) =>
        await CheckDriverAsync(Services.Nvidia, () => DisplayedGpu(Services.Engine.CurrentVideo));

    private void ResetDriverState()
    {
        _driverRequest?.Cancel();
        _driverRequest = null;
        _driver = null;
        DriverButton.IsEnabled = true;
        DriverStatus.Text = DriverPillText.Text = "";
        DriverPill.Visibility = DownloadDriverButton.Visibility = Visibility.Collapsed;
    }

    internal async Task CheckDriverAsync(NvidiaDriverService service, Func<GpuInfo?> activeGpu)
    {
        ResetDriverState();
        var gpu = activeGpu();
        if (gpu is null)
        {
            DriverStatus.Text = Loc.Text("Не удалось определить видеокарту. Повторите проверку позже.",
                "Could not identify the GPU. Try again later.");
            return;
        }

        using var request = _driverRequest = new CancellationTokenSource();
        DriverButton.IsEnabled = false;
        DriverStatus.Text = Loc.Text("Смотрю на сайте NVIDIA…", "Checking NVIDIA…");
        try
        {
            var result = await service.CheckAsync(gpu, request.Token);
            if (request.IsCancellationRequested) return;
            if (gpu != activeGpu()) { ResetDriverState(); return; }
            _driver = result.Driver;
            if (_driver is null)
            {
                DriverStatus.Text = result.Issue switch
                {
                    DriverCheckIssue.UnsupportedAdapter => Loc.Text("Проверка доступна только для видеокарт NVIDIA", "Driver checks require an NVIDIA GPU"),
                    DriverCheckIssue.ModelNotFound => Loc.Text("Модели нет в списке NVIDIA.", "GPU model not found in the NVIDIA list."),
                    DriverCheckIssue.InstalledVersionUnknown => Loc.Text("Не удалось определить версию установленного драйвера.", "Could not read the installed driver version."),
                    DriverCheckIssue.NoCompatibleDriver => Loc.Text("Для этой карты и версии Windows драйверов не найдено.", "No compatible driver found for this GPU and Windows version."),
                    DriverCheckIssue.Network => Loc.Text("Сервис проверки драйверов недоступен. Проверьте подключение к сети.", "Cannot reach the driver service. Check the network connection."),
                    DriverCheckIssue.Timeout => Loc.Text("Сервис не ответил вовремя. Повторите проверку позже.", "The driver check timed out. Try again later."),
                    _ => Loc.Text("Сервис проверки драйверов вернул некорректный ответ.", "The driver service returned an invalid response.")
                };
            }
            else if (_driver.UpdateAvailable)
            {
                DriverStatus.Text = Loc.English ? $"New version available · {_driver.LatestVersion}" : $"Есть новее: {_driver.LatestVersion}";
                DownloadDriverButton.Visibility = Visibility.Visible;
                ShowDriverPill(Loc.Text("Есть обновление", "Update available"), "OrangeBrush");
            }
            else
            {
                DriverStatus.Text = "";
                ShowDriverPill(Loc.Text("Установлен свежий драйвер", "Driver is up to date"), "AccentTxBrush");
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Log.Warn("Driver", $"Проверка: {ex.Message}");
            if (!request.IsCancellationRequested) DriverStatus.Text = Loc.Text("Не удалось проверить: ", "Check failed · ") + ex.Message;
        }
        finally
        {
            if (_driverRequest == request)
            {
                _driverRequest = null;
                DriverButton.IsEnabled = true;
            }
        }
    }

    private void ShowDriverPill(string text, string brush)
    {
        DriverPillText.Text = text;
        DriverPillText.Foreground = (Brush)FindResource(brush);
        DriverPill.Visibility = Visibility.Visible;
    }

    private void DownloadDriver_Click(object sender, RoutedEventArgs e)
    {
        if (_driver is null) return;

        // Ссылка пришла из ответа сервиса NVIDIA, то есть это просто строка из JSON.
        // UseShellExecute отработал бы и UNC-путь, и локальный exe, и протокол-хендлер —
        // причём с правами администратора и без запроса UAC. Проверяем схему и хост.
        if (!TrustedUrl.IsNvidiaDriver(_driver.DownloadUrl))
        {
            Log.Warn("Driver", $"Ссылка на драйвер ведёт не на nvidia.com — открытие отменено: {_driver.DownloadUrl}");
            DriverStatus.Text = Loc.Text("Ссылка на драйвер выглядит подозрительно. Откройте страницу NVIDIA вручную", "Suspicious driver URL. Please open the NVIDIA website manually.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_driver.DownloadUrl}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // Молчаливый catch здесь означал «кнопка ничего не делает» без следов в логе
            Log.Warn("Driver", $"Не удалось открыть ссылку на драйвер: {ex.Message}");
            DriverStatus.Text = Loc.Text("Не удалось открыть браузер: ", "Could not open browser · ") + ex.Message;
        }
    }
}
