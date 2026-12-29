using Aura.Core.Settings;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura.Core.Capture;
using Aura.Core.Interop;
using Aura.Core.Logging;

namespace Aura.Views;

/// <summary>
/// Снимок выделенной области — как в Lightshot: затемнённый экран, выделение мышью,
/// карандаш/стрелка/прямоугольник, копирование в буфер и сохранение в файл.
///
/// Оверлей показывает ЗАСТЫВШИЙ кадр, а не прозрачное окно поверх живого экрана:
/// иначе выделять пришлось бы на движущейся картинке, а в кадр попадал бы сам
/// оверлей. Кадр берётся тем же путём, что и обычный скриншот, — у работающего
/// буфера, если он включён. Пока оверлей открыт, кадр один и тот же, поэтому
/// выделение можно перевыделять и менять сколько угодно раз.
///
/// Окно ставится и растягивается через SetWindowPos в ФИЗИЧЕСКИХ пикселях: WPF
/// считает Left/Top в своих единицах, и на мониторе с масштабом 125% или на втором
/// мониторе оверлей ложился бы мимо экрана.
/// </summary>
public partial class RegionCaptureWindow : Window
{
    private const int SwpNoSize = 0x0001;
    private const int SwpNoZOrder = 0x0004;
    private const int SwpNoActivate = 0x0010;
    private const int SwpShowWindow = 0x0040;

    /// <summary>Порядок ручек совпадает с InkLayer.HandlePoints.</summary>
    private enum Grip { None, NW, N, NE, E, SE, S, SW, W, Inside }

    /// <summary>Красный первым — им пользуются чаще всего, он же цвет по умолчанию.</summary>
    private readonly (string Name, Color Color)[] Palette =
    [
        (Loc.Text("Красный", "Red"), Color.FromRgb(0xE0, 0x3B, 0x3B)),
        (Loc.Text("Оранжевый", "Orange"), Color.FromRgb(0xF5, 0xA5, 0x24)),
        (Loc.Text("Жёлтый", "Yellow"), Color.FromRgb(0xF2, 0xE0, 0x4B)),
        (Loc.Text("Зелёный", "Green"), Color.FromRgb(0x3B, 0xC4, 0x6A)),
        (Loc.Text("Синий", "Blue"), Color.FromRgb(0x3B, 0x82, 0xF6)),
        (Loc.Text("Белый", "White"), Colors.White),
        (Loc.Text("Чёрный", "Black"), Color.FromRgb(0x10, 0x10, 0x14)),
    ];

    private static RegionCaptureWindow? _open;
    internal static bool HasOpenSelection => _open is not null;
    private static int _launching;
    private static readonly ScreenshotScratch Scratch = new();

    /// <summary>Когда закрылся прошлый оверлей (Stopwatch); 0 — ещё не открывался.</summary>
    private static long _closedAt;

    /// <summary>
    /// Сколько выждать после закрытия прошлого оверлея, прежде чем снимать экран.
    ///
    /// ЗАЧЕМ. Закрытое окно уходит из композиции рабочего стола не мгновенно, а
    /// системный курсор остаётся перекрестием, пока не придёт следующее сообщение
    /// мыши. Живой кадр ждёт кадр НОВЕЕ нажатия, и при быстром «закрыть — открыть»
    /// в него попадал хвост прошлого оверлея: в замороженном снимке оставалось
    /// перекрестие выделения, а поверх него ходил настоящий курсор.
    /// </summary>
    private const int ReopenSettleMs = 250;

    private readonly BitmapSource _shot;
    private readonly int _monitorX, _monitorY, _pixelWidth, _pixelHeight;
    private readonly string _screenshotFolder;
    private readonly IntPtr _returnFocus;

    private InkTool _tool = InkTool.None;
    private Color _color;

    /// <summary>Толщина линии: тонко / средне / толсто. От неё же считается кегль подписи.</summary>
    private static readonly double[] Thicknesses = [2.5, 5, 9];
    private int _thickness;

    /// <summary>Поле ввода подписи, пока она набирается.</summary>
    private TextBox? _caption;
    private Point _captionAt;

    /// <summary>Отменённые фигуры: Ctrl+Y возвращает их обратно, пока не нарисовано новое.</summary>
    /// <summary>
    /// История как снимки состояния, а не стек последних фигур.
    ///
    /// ЗАЧЕМ. Раньше отмена просто снимала последнюю фигуру с конца списка. Стирка
    /// убирает ту, по которой щёлкнули, то есть из середины, и вернуть её на место
    /// такая отмена уже не смогла бы. Фигур на снимке единицы, поэтому хранить их
    /// полными списками дешевле, чем описывать каждое действие отдельно.
    /// </summary>
    private readonly Stack<List<InkShape>> _undone = new();
    private readonly Stack<List<InkShape>> _redone = new();

    /// <summary>Насколько мимо можно щёлкнуть стиркой и всё же попасть в пометку.</summary>
    private const double EraseTolerance = 6;
    private Rect _selection;
    private bool _hasSelection, _selecting, _drawing, _resizing, _moving;

    /// <summary>
    /// Идёт завершение снимка (копирование/сохранение). Нужен из-за асинхронного
    /// копирования в буфер: пока оно ждёт освобождения буфера, Enter/Ctrl+C не должны
    /// запустить второе, параллельное завершение поверх первого.
    /// </summary>
    private bool _finishing;

    private Grip _grip;
    private Point _dragStart;
    private Rect _startRect;

    /// <summary>
    /// Снап по окнам: список собирается один раз при открытии оверлея,
    /// см. <see cref="WindowProbe"/>.
    /// </summary>
    private readonly List<PixelRect> _windows;
    private Rect? _candidate;
    private Point _lastProbePoint = new(double.NaN, double.NaN);

    /// <summary>
    /// Что было подсвечено в момент нажатия кнопки.
    ///
    /// ЗАЧЕМ ОТДЕЛЬНОЕ ПОЛЕ. Подсветка гаснет сразу на нажатии — иначе она висит
    /// поверх протяжки. Но решение «клик без протяжки = взять подсвеченное»
    /// принимается только на ОТПУСКАНИИ, и к тому моменту гасить уже нечего.
    /// Раньше здесь читалось <see cref="_candidate"/>, он был уже пуст, и клик
    /// по подсвеченной области просто сбрасывал выделение.
    /// </summary>
    private Rect? _pressedCandidate;

    private RegionCaptureWindow(
        BitmapSource shot, int x, int y, int width, int height, string folder, IntPtr returnFocus)
    {
        _color = Palette[0].Color;
        InitializeComponent();
        _shot = shot;
        _monitorX = x; _monitorY = y; _pixelWidth = width; _pixelHeight = height;
        _screenshotFolder = folder;
        _returnFocus = returnFocus;

        // Список окон собираем один раз. Здесь окна оверлея ещё нет (конструктор
        // отрабатывает до Show), поэтому оно и не попадёт в кандидаты — что и нужно
        _windows = WindowProbe.Collect(x, y, width, height);

        // Бинд области сам может содержать Ctrl — тогда снап включён уже при открытии,
        // и подсказка обязана говорить правду с первой секунды
        UpdateHint();

        Shot.Source = shot;
        BuildSwatches();
        ThicknessDot.Width = ThicknessDot.Height = 5 + Thicknesses[_thickness];
        ThicknessBtn.ToolTip = (Loc.English ? $"Line width: {Thicknesses[_thickness]:0.#} px" : $"Толщина линии: {Thicknesses[_thickness]:0.#} px");

        PencilBtn.Click += (_, _) => SetTool(InkTool.Pencil);
        ArrowBtn.Click += (_, _) => SetTool(InkTool.Arrow);
        RectBtn.Click += (_, _) => SetTool(InkTool.Rect);
        BlurBtn.Click += (_, _) => SetTool(InkTool.Blur);
        TextBtn.Click += (_, _) => SetTool(InkTool.Text);
        EraserBtn.Click += (_, _) => SetTool(InkTool.Eraser);
        EyedropperBtn.Click += (_, _) => SetTool(InkTool.Eyedropper);
        ColorBtn.Click += (_, _) => ShowColorPanel(ColorBtn.IsChecked == true);
        ThicknessBtn.Click += (_, _) => CycleThickness();
        UndoBtn.Click += (_, _) => Undo();
        RedoBtn.Click += (_, _) => Redo();
        CopyBtn.Click += (_, _) => Finish(copy: true, save: false);
        SaveBtn.Click += (_, _) => Finish(copy: false, save: true);
        CloseBtn.Click += (_, _) => Close();

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        KeyDown += OnKeyDown;
        // Ctrl включает снап, и реагировать надо на само нажатие, а не на
        // следующее движение мыши: человек метит в неподвижную карточку
        KeyDown += (_, e) => { if (IsCtrl(e.Key)) OnSnapKeyChanged(); };
        KeyUp += (_, e) => { if (IsCtrl(e.Key)) OnSnapKeyChanged(); };

        SourceInitialized += (_, _) => PlaceOverMonitor();
        // Затемнение рисуется по фактическому размеру окна — до Loaded он ещё нулевой
        Loaded += (_, _) => UpdateDim();
        SizeChanged += (_, _) => UpdateDim();
        Closed += (_, _) =>
        {
            _open = null;
            Interlocked.Exchange(ref _closedAt, System.Diagnostics.Stopwatch.GetTimestamp());
            RestorePreviousWindow();
        };
    }

    /// <summary>
    /// Снимает экран и показывает оверлей. Вызывать из потока интерфейса.
    /// Второй оверлей поверх первого не открывается: повторное нажатие клавиши
    /// просто вернёт фокус уже открытому.
    /// </summary>
    public static async Task ShowForAsync(int monitorIndex, bool cursor, LiveFrameProvider? live, string folder)
    {
        if (_open is not null) { _open.Activate(); return; }
        if (Interlocked.CompareExchange(ref _launching, 1, 0) != 0) return;

        // Запоминаем игру ДО первого await: после показа overlay foreground уже Aura.
        IntPtr returnFocus = NativeMethods.GetForegroundWindow();
        try
        {
            long closedAt = Interlocked.Read(ref _closedAt);
            if (closedAt != 0)
            {
                int sinceClose = (int)System.Diagnostics.Stopwatch.GetElapsedTime(closedAt).TotalMilliseconds;
                if (sinceClose < ReopenSettleMs)
                    await Task.Delay(ReopenSettleMs - sinceClose);
            }

            // Повторное использование только для близких по времени выделений.
            var (bgra, width, height) = await ScreenshotService.CapturePixelsAsync(
                monitorIndex, cursor, live, Scratch.Take(Environment.TickCount64));
            Scratch.Return(bgra, Environment.TickCount64);

            // Bgr32, а не Bgra32: альфа в кадре захвата недостоверна (рабочий стол отдаёт
            // её нулями), и картинка становится прозрачной. Обычный скриншот по той же
            // причине кодируется с BitmapAlphaMode.Ignore.
            var bitmap = BitmapSource.Create(
                width, height, 96, 96, PixelFormats.Bgr32, null, bgra, width * 4);
            bitmap.Freeze();

            var bounds = MonitorLayout.For(monitorIndex);
            int x = bounds?.X ?? 0, y = bounds?.Y ?? 0;
            int w = bounds?.Width ?? width, h = bounds?.Height ?? height;

            _open = new RegionCaptureWindow(bitmap, x, y, w, h, folder, returnFocus);
            _open.Show();
            _open.Activate();
            // Activate не всегда выводит окно вперёд, пока фокус у игры: клавиши
            // (Ctrl+A, Esc) уходили бы ей. Просим систему явно; право есть,
            // оверлей открыт нажатием, которое только что поймал наш хук.
            ForceForeground(new System.Windows.Interop.WindowInteropHelper(_open).Handle);
            _open.Focus();
            Keyboard.Focus(_open);
        }
        finally
        {
            Interlocked.Exchange(ref _launching, 0);
        }
    }

    /// <summary>
    /// Вывести оверлей вперёд с клавиатурным фокусом. Право на SetForegroundWindow
    /// даёт последнее нажатие, но пока снимался кадр, игра успевала его «переждать»:
    /// система отказывала, и первые Esc уходили игре. Тогда на миг цепляемся к
    /// очереди ввода окна игры — так фокус отдают без права на передний план.
    /// </summary>
    private static void ForceForeground(IntPtr hwnd)
    {
        if (NativeMethods.SetForegroundWindow(hwnd) && NativeMethods.GetForegroundWindow() == hwnd) return;

        uint foregroundThread = NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out _);
        uint ownThread = NativeMethods.GetCurrentThreadId();
        bool attached = foregroundThread != 0 && foregroundThread != ownThread &&
                        NativeMethods.AttachThreadInput(ownThread, foregroundThread, true);
        try
        {
            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) NativeMethods.AttachThreadInput(ownThread, foregroundThread, false);
        }
        if (NativeMethods.GetForegroundWindow() != hwnd)
            Log.Warn("Screenshot", "Windows не отдала фокус оверлею области — Esc может уйти игре");
    }

    /// <summary>
    /// Вернуть фокус окну, из которого вызвали выделение. Эксклюзивная fullscreen-
    /// игра при появлении внешнего WPF-окна неизбежно теряет фокус, но после закрытия
    /// overlay она должна сама вернуться из свёрнутого/оконного состояния.
    /// </summary>
    private void RestorePreviousWindow()
    {
        if (_returnFocus == IntPtr.Zero || !NativeMethods.IsWindow(_returnFocus)) return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
        {
            try
            {
                if (!NativeMethods.IsWindow(_returnFocus)) return;
                if (NativeMethods.IsIconic(_returnFocus))
                    NativeMethods.ShowWindow(_returnFocus, NativeMethods.SW_RESTORE);
                if (!NativeMethods.SetForegroundWindow(_returnFocus))
                    Log.Warn("Screenshot", "Windows не разрешила вернуть фокус предыдущему окну");
            }
            catch (Exception ex) { Log.Warn("Screenshot", $"Возврат фокуса: {ex.Message}"); }
        });
    }

    private void PlaceOverMonitor()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        // Сначала переносим окно на нужный монитор без смены размера, чтобы система
        // обработала WM_DPICHANGED для его масштаба, и только затем задаём размер в пикселях.
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _monitorX, _monitorY, 0, 0,
            SwpNoSize | SwpNoZOrder | SwpNoActivate);
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, _monitorX, _monitorY, _pixelWidth, _pixelHeight,
            SwpNoZOrder | SwpShowWindow);
    }

    // ---------------- Палитра ----------------

    private void BuildSwatches()
    {
        foreach (var (name, color) in Palette)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            var swatch = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                Background = brush,
                Margin = new Thickness(3, 0, 3, 0),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Cursor = Cursors.Arrow,
                ToolTip = name,
                Tag = color
            };
            swatch.MouseLeftButtonDown += (s, e) =>
            {
                SetColor((Color)((Border)s).Tag);
                ShowColorPanel(false);   // цвет выбран — плашка своё отработала
                e.Handled = true;
            };
            Swatches.Children.Add(swatch);
        }
        HighlightSwatch();
    }

    private void SetColor(Color color)
    {
        _color = color;
        HighlightSwatch();
        // Выбор цвета — намерение рисовать: если инструмент ещё не взят, берём карандаш
        if (_tool == InkTool.None) SetTool(InkTool.Pencil);
    }

    private void HighlightSwatch()
    {
        foreach (var child in Swatches.Children)
            if (child is Border border)
                border.BorderBrush = (Color)border.Tag == _color ? Brushes.White : Brushes.Transparent;

        // Кнопка палитры и значок пипетки показывают ТЕКУЩИЙ цвет. Без этого цвет,
        // взятый с кадра, вообще негде увидеть: среди кружков палитры его нет, а сама
        // палитра теперь свёрнута.
        var current = new SolidColorBrush(_color);
        current.Freeze();
        ColorDot.Fill = current;
        EyedropperIcon.Foreground = current;
    }

    /// <summary>Раскрыть или убрать плашку с цветами. Ставится под кнопкой цвета.</summary>
    private void ShowColorPanel(bool show)
    {
        ColorBtn.IsChecked = show;
        if (!show) { ColorPanel.Visibility = Visibility.Collapsed; return; }

        ColorPanel.Visibility = Visibility.Visible;
        ColorPanel.UpdateLayout();

        // Кнопка лежит внутри панели, а та — где угодно на холсте, поэтому её место
        // спрашиваем у самого дерева, а не считаем от координат выделения.
        var origin = ColorBtn.TransformToAncestor(Root).Transform(new Point(0, 0));
        double width = ColorPanel.ActualWidth > 0 ? ColorPanel.ActualWidth : 260;
        double height = ColorPanel.ActualHeight > 0 ? ColorPanel.ActualHeight : 36;

        double left = Math.Clamp(origin.X + ColorBtn.ActualWidth / 2 - width / 2,
                                 6, Math.Max(6, Root.ActualWidth - width - 6));
        // Под панелью, а если там край экрана — над ней
        double top = origin.Y + ColorBtn.ActualHeight + 8;
        if (top + height > Root.ActualHeight - 6) top = Math.Max(6, origin.Y - height - 8);

        Canvas.SetLeft(ColorPanel, left);
        Canvas.SetTop(ColorPanel, top);
    }

    // ---------------- Мышь ----------------

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Промах по пустому месту панели не должен начинать новое выделение:
        // сами кнопки событие гасят, а вот отступы вокруг них — нет.
        if (e.OriginalSource is DependencyObject source &&
            (Toolbar.IsAncestorOf(source) || ColorPanel.IsAncestorOf(source))) return;

        // Клик мимо раскрытой палитры её закрывает — как любое всплывающее меню
        if (ColorPanel.Visibility == Visibility.Visible) ShowColorPanel(false);

        // Клик мимо набираемой подписи её завершает — как в любом редакторе
        if (_caption is not null && !ReferenceEquals(e.OriginalSource, _caption)) CommitCaption();

        var point = e.GetPosition(Root);

        // Пипетка работает по ВСЕМУ кадру, а не только внутри выделения: подобрать
        // оттенок с соседнего окна — обычное дело, и выделять ради этого пол-экрана
        // никто не станет.
        if (_tool == InkTool.Eyedropper) { PickColor(point); return; }

        if (_hasSelection)
        {
            var grip = HitGrip(point);

            // Край выделения — меняем размер, пометки остаются на своих местах
            if (grip is not Grip.None and not Grip.Inside)
            {
                _resizing = true;
                _grip = grip;
                _startRect = _selection;
                Toolbar.Visibility = Visibility.Collapsed;
                CaptureMouse();
                return;
            }

            if (grip == Grip.Inside && _tool == InkTool.Text)
            {
                StartCaption(point);
                return;
            }

            if (grip == Grip.Inside && _tool == InkTool.Eraser)
            {
                EraseAt(point);
                return;
            }

            if (grip == Grip.Inside && _tool != InkTool.None)
            {
                CommitCaption();
                _drawing = true;
                var shape = new InkShape
                {
                    Tool = _tool,
                    Color = _color,
                    Thickness = Thicknesses[_thickness],
                    Start = point,
                    End = point
                };
                if (_tool == InkTool.Pencil) shape.Points.Add(point);
                Ink.Current = shape;
                CaptureMouse();
                return;
            }

            if (grip == Grip.Inside)
            {
                _moving = true;
                _dragStart = point;
                _startRect = _selection;
                Toolbar.Visibility = Visibility.Collapsed;
                CaptureMouse();
                return;
            }

            // Протяжка мимо выделения — начинаем новое на том же кадре
            ResetSelection();
        }

        // Подсветку гасим сразу, чтобы не висела поверх протяжки, но саму область
        // запоминаем: понадобится на отпускании, если протяжки так и не случилось
        _pressedCandidate = _candidate;
        SetCandidate(null);

        _selecting = true;
        _dragStart = point;
        _selection = new Rect(point, point);
        Ink.Selection = _selection;
        Toolbar.Visibility = Visibility.Collapsed;
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(Root);

        // Пипетка ведёт за курсором кружок с тем цветом, который возьмётся по клику:
        // без него приходится жать наугад и проверять по кнопке уже постфактум.
        if (_tool == InkTool.Eyedropper) { UpdateColorPeek(point); return; }

        if (_drawing && Ink.Current is { } shape)
        {
            if (shape.Tool == InkTool.Pencil) shape.Points.Add(Clamp(point));
            else shape.End = Clamp(point);
            Ink.Refresh();
            return;
        }

        if (_resizing) { Resize(point); return; }
        if (_moving) { Move(point); return; }

        if (_selecting)
        {
            _selection = new Rect(_dragStart, point);
            Ink.Selection = _selection;
            Ink.Refresh();
            UpdateDim();
            UpdateSizeChip();
            return;
        }

        UpdateCursor(point);
        UpdateCandidate(point);
    }

    /// <summary>
    /// Обновить подсветку области под курсором.
    ///
    /// Работает только до начала протяжки: как только человек зажал и потянул,
    /// он выделяет вручную, и подсказка обязана уйти с дороги. Ctrl глушит её
    /// совсем — на случай, когда область угадывается не так, как хочется.
    /// </summary>
    private void UpdateCandidate(Point point)
    {
        // Снап включает Ctrl. По умолчанию оверлей ведёт себя как раньше: протянул
        // рамку — получил область. Подсказка появляется только когда её позвали,
        // и обычному выделению не мешает вовсе.
        bool armed = SnapArmed
                     && !_hasSelection && !_selecting && !_drawing && !_resizing && !_moving
                     && _tool == InkTool.None;

        if (!armed)
        {
            SetCandidate(null);
            return;
        }

        // WPF шлёт MouseMove на каждый пиксель, а перерисовка подсветки не бесплатна —
        // пересчитываем, только когда курсор реально уехал
        if (!double.IsNaN(_lastProbePoint.X)
            && Math.Abs(point.X - _lastProbePoint.X) < 3
            && Math.Abs(point.Y - _lastProbePoint.Y) < 3)
            return;

        _lastProbePoint = point;
        RefreshCandidate(point);
    }

    private static bool IsCtrl(Key key) => key is Key.LeftCtrl or Key.RightCtrl;

    /// <summary>Зажат ли Ctrl — им включается поиск областей.</summary>
    private static bool SnapArmed => CtrlDown;

    /// <summary>
    /// Зажат ли Ctrl на самом деле. Keyboard.Modifiers у WPF знает только о
    /// нажатиях, пришедших в его окно: Ctrl, зажатый, пока фокус был у игры,
    /// оверлей не видел, и Ctrl+A срабатывал как просто A (инструмент «Стрелка»).
    /// GetAsyncKeyState спрашивает саму клавиатуру.
    /// </summary>
    private static bool CtrlDown =>
        (NativeMethods.GetAsyncKeyState(0x11) & 0x8000) != 0 ||
        (Keyboard.Modifiers & ModifierKeys.Control) != 0;

    private void SetCandidate(Rect? value)
    {
        if (Nullable.Equals(_candidate, value)) return;
        _candidate = value;
        Ink.Candidate = value;

        // Размер показываем сразу: по нему видно, что именно заберёт клик.
        // Трогаем чип только когда своего выделения нет — иначе затрём его размер.
        if (!_hasSelection)
        {
            if (value is { } area) ShowSizeChip(area);
            else SizeChip.Visibility = Visibility.Collapsed;
        }

        Ink.Refresh();
    }

    /// <summary>
    /// Окно под курсором — самое верхнее по Z-порядку.
    ///
    /// Раньше здесь ещё искались блоки внутри окна по контрасту пикселей
    /// (карточки, панели). На реальных экранах это угадывало границы слишком
    /// ненадёжно, и от него отказались: Ctrl подсвечивает окно целиком, а
    /// произвольную область по-прежнему даёт обычная протяжка мышью.
    /// </summary>
    private void RefreshCandidate(Point point) => SetCandidate(TopWindowAt(point));

    /// <summary>
    /// Ctrl нажали или отпустили — подсветка обязана появиться и исчезнуть сразу,
    /// не дожидаясь, пока человек шевельнёт мышью.
    /// </summary>
    private void OnSnapKeyChanged()
    {
        _lastProbePoint = new Point(double.NaN, double.NaN);   // пересчитать на месте
        UpdateHint();
        UpdateCandidate(Mouse.GetPosition(Root));
    }

    /// <summary>Подсказка вверху экрана говорит то, что верно прямо сейчас.</summary>
    private void UpdateHint()
    {
        if (_hasSelection) return;

        Hint.Text = SnapArmed
            ? Loc.Text("Наведи на окно и щёлкни. Ctrl+A выделяет весь экран, Esc отменяет", "Point to a window and click. Ctrl+A selects the entire screen, Esc cancels.")
            : Loc.Text("Протяни область мышью. Ctrl выделяет окно целиком, Esc отменяет", "Drag to select a region. Ctrl selects a whole window, Esc cancels.");
    }

    /// <summary>Самое верхнее окно под точкой; null — там ничего нет.</summary>
    private Rect? TopWindowAt(Point point)
    {
        var (px, py) = ToPixels(point);
        foreach (var w in _windows)
            if (px >= w.X && px < w.X + w.Width && py >= w.Y && py < w.Y + w.Height)
                return ToDips(w);

        return null;
    }

    /// <summary>
    /// Из координат окна в пиксели снимка. Множитель считается от фактической
    /// ширины, а не от системного масштаба: окно оверлея растянуто ровно на монитор.
    /// </summary>
    private (int X, int Y) ToPixels(Point point)
    {
        double factorX = Root.ActualWidth > 0 ? _pixelWidth / Root.ActualWidth : 1;
        double factorY = Root.ActualHeight > 0 ? _pixelHeight / Root.ActualHeight : factorX;
        return ((int)Math.Round(point.X * factorX), (int)Math.Round(point.Y * factorY));
    }

    private Rect ToDips(PixelRect r)
    {
        double factorX = _pixelWidth > 0 ? Root.ActualWidth / _pixelWidth : 1;
        double factorY = _pixelHeight > 0 ? Root.ActualHeight / _pixelHeight : factorX;
        return new Rect(r.X * factorX, r.Y * factorY, r.Width * factorX, r.Height * factorY);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();

        if (_drawing)
        {
            _drawing = false;
            if (Ink.Current is { } shape)
            {
                PushHistory();
                Ink.Shapes.Add(shape);
                Ink.Current = null;
                Ink.Refresh();
            }
            return;
        }

        if (_resizing || _moving)
        {
            _resizing = _moving = false;
            ShowToolbar();
            return;
        }

        if (!_selecting) return;
        _selecting = false;

        // Клик без протяжки: если под курсором нашлась область — берём её целиком.
        // Это и есть весь снап со стороны человека: навёл, увидел рамку, щёлкнул.
        if (_selection.Width < 4 || _selection.Height < 4)
        {
            if (_pressedCandidate is { Width: >= 4, Height: >= 4 } area)
            {
                _selection = area;
                Ink.Selection = _selection;
                SetCandidate(null);
                // В протяжке это делает MouseMove; клик через него не проходит,
                // и без этих двух вызовов область выглядела бы незатемнённой и безразмерной
                UpdateDim();
                UpdateSizeChip();
            }
            else
            {
                ResetSelection();
                return;
            }
        }
        else SetCandidate(null);

        _pressedCandidate = null;
        _hasSelection = true;
        Ink.ShowHandles = true;
        Ink.Refresh();
        Hint.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Arrow;
        ShowToolbar();
    }

    /// <summary>
    /// Ctrl+A — весь экран целиком.
    ///
    /// Дальше это обычное выделение: его можно двигать, тянуть за края и рисовать
    /// поверх. Пометки прошлого выделения снимаются, иначе они окажутся не там,
    /// где их ставили.
    /// </summary>
    private void SelectWholeScreen()
    {
        CommitCaption();
        ResetSelection();

        _selection = new Rect(0, 0, Root.ActualWidth, Root.ActualHeight);
        Ink.Selection = _selection;
        SetCandidate(null);

        _hasSelection = true;
        Ink.ShowHandles = true;
        Ink.Refresh();
        UpdateDim();
        UpdateSizeChip();
        Hint.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Arrow;
        ShowToolbar();
    }

    /// <summary>Сброс к состоянию «ничего не выделено»: кадр тот же, пометки старой области уходят вместе с ней.</summary>
    private void ResetSelection()
    {
        _hasSelection = false;
        _selection = Rect.Empty;
        Ink.Selection = null;
        Ink.ShowHandles = false;
        Ink.Shapes.Clear();
        Ink.Current = null;
        _undone.Clear();
        _redone.Clear();
        _lastProbePoint = new Point(double.NaN, double.NaN);   // искать заново с любого места
        Ink.Refresh();
        UpdateHint();
        UpdateDim();
        Toolbar.Visibility = Visibility.Collapsed;
        SizeChip.Visibility = Visibility.Collapsed;
        Hint.Visibility = Visibility.Visible;
        Cursor = Cursors.Cross;
    }

    private void Resize(Point point)
    {
        double left = _startRect.Left, top = _startRect.Top, right = _startRect.Right, bottom = _startRect.Bottom;
        switch (_grip)
        {
            case Grip.NW: left = point.X; top = point.Y; break;
            case Grip.N: top = point.Y; break;
            case Grip.NE: right = point.X; top = point.Y; break;
            case Grip.E: right = point.X; break;
            case Grip.SE: right = point.X; bottom = point.Y; break;
            case Grip.S: bottom = point.Y; break;
            case Grip.SW: left = point.X; bottom = point.Y; break;
            case Grip.W: left = point.X; break;
        }

        _selection = new Rect(
            new Point(Math.Min(left, right), Math.Min(top, bottom)),
            new Point(Math.Max(left, right), Math.Max(top, bottom)));
        ApplySelection();
    }

    private void Move(Point point)
    {
        double dx = point.X - _dragStart.X, dy = point.Y - _dragStart.Y;
        double x = Math.Clamp(_startRect.X + dx, 0, Math.Max(0, Root.ActualWidth - _startRect.Width));
        double y = Math.Clamp(_startRect.Y + dy, 0, Math.Max(0, Root.ActualHeight - _startRect.Height));
        _selection = new Rect(x, y, _startRect.Width, _startRect.Height);
        ApplySelection();
    }

    private void ApplySelection()
    {
        Ink.Selection = _selection;
        Ink.Refresh();
        UpdateDim();
        UpdateSizeChip();
    }

    private Grip HitGrip(Point point)
    {
        if (!_hasSelection) return Grip.None;

        var points = InkLayer.HandlePoints(_selection);
        for (int i = 0; i < points.Length; i++)
            if (Math.Abs(point.X - points[i].X) <= InkLayer.HandleSize &&
                Math.Abs(point.Y - points[i].Y) <= InkLayer.HandleSize)
                return (Grip)(i + 1);

        return _selection.Contains(point) ? Grip.Inside : Grip.None;
    }

    /// <summary>Курсор подсказывает, что произойдёт по нажатию: изменить край, двигать, рисовать или выделить заново.</summary>
    private void UpdateCursor(Point point)
    {
        Cursor = HitGrip(point) switch
        {
            Grip.NW or Grip.SE => Cursors.SizeNWSE,
            Grip.NE or Grip.SW => Cursors.SizeNESW,
            Grip.N or Grip.S => Cursors.SizeNS,
            Grip.E or Grip.W => Cursors.SizeWE,
            Grip.Inside => _tool == InkTool.None ? Cursors.SizeAll : Cursors.Pen,
            _ => Cursors.Cross
        };
    }

    /// <summary>Рисование не должно выходить за пределы выделения — в файл попадёт только оно.</summary>
    private Point Clamp(Point point) => new(
        Math.Clamp(point.X, _selection.Left, _selection.Right),
        Math.Clamp(point.Y, _selection.Top, _selection.Bottom));

    // ---------------- Клавиши ----------------

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = CtrlDown;

        // Пока набирается подпись, клавиши принадлежат ей: Esc отменяет ввод,
        // Enter заканчивает, всё остальное — обычный набор текста.
        if (_caption is not null)
        {
            if (e.Key == Key.Escape) { CancelCaption(); e.Handled = true; }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                CommitCaption();
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            // Esc закрывает сразу. Двухступенчатый выход (сначала снять выделение,
            // потом закрыть) выглядел так, будто клавиша не сработала: чтобы выделить
            // заново, достаточно протянуть мышью мимо текущей области.
            case Key.Escape: Close(); break;
            case Key.Enter: if (_hasSelection) Finish(copy: false, save: true); break;
            case Key.A when ctrl: SelectWholeScreen(); e.Handled = true; break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.C when ctrl: if (_hasSelection) Finish(copy: true, save: false); break;
            case Key.S when ctrl: if (_hasSelection) Finish(copy: false, save: true); break;

            // Инструменты — одной клавишей, как в графических редакторах. Буквы взяты
            // оттуда же: B кисть, T текст, E стирка, I пипетка, U фигура. Набор
            // подписи сюда не доходит: выше стоит ранний выход, пока она открыта.
            case Key.B when !ctrl: SetTool(InkTool.Pencil); e.Handled = true; break;
            case Key.A when !ctrl: SetTool(InkTool.Arrow); e.Handled = true; break;
            case Key.U when !ctrl: SetTool(InkTool.Rect); e.Handled = true; break;
            case Key.R when !ctrl: SetTool(InkTool.Blur); e.Handled = true; break;
            case Key.T when !ctrl: SetTool(InkTool.Text); e.Handled = true; break;
            case Key.I when !ctrl: SetTool(InkTool.Eyedropper); e.Handled = true; break;
            case Key.E when !ctrl: SetTool(InkTool.Eraser); e.Handled = true; break;
        }
    }

    // ---------------- Интерфейс ----------------

    private void SetTool(InkTool tool)
    {
        // Инструменты имеют смысл только после выделения области: до него
        // пипетка/фигуры хватали случайный пиксель и мешали протянуть рамку.
        if (tool != InkTool.None && !_hasSelection) return;
        CommitCaption();
        _tool = _tool == tool ? InkTool.None : tool;
        if (_tool == InkTool.Blur && !EnsureBlurred())
        {
            _tool = InkTool.None;
            BlurBtn.IsEnabled = false;
            Failed?.Invoke(new InvalidOperationException(Loc.Text(
                "Пикселизация недоступна. Закройте личные данные перед сохранением.",
                "Pixelation is unavailable. Cover private information before exporting.")));
        }

        PencilBtn.IsChecked = _tool == InkTool.Pencil;
        ArrowBtn.IsChecked = _tool == InkTool.Arrow;
        RectBtn.IsChecked = _tool == InkTool.Rect;
        BlurBtn.IsChecked = _tool == InkTool.Blur;
        TextBtn.IsChecked = _tool == InkTool.Text;
        EyedropperBtn.IsChecked = _tool == InkTool.Eyedropper;
        EraserBtn.IsChecked = _tool == InkTool.Eraser;

        // Пипетке затемнение мешает: она про НАСТОЯЩИЙ цвет кадра, а поверх него
        // лежит полупрозрачная чёрная заливка. Снимаем её на время выбора и
        // возвращаем, как только инструмент сменился.
        UpdateDim();
        if (_tool != InkTool.Eyedropper) HideColorPeek();
        if (_tool == InkTool.Eyedropper) ShowColorPanel(false);

        Cursor = _tool switch
        {
            InkTool.None => Cursors.Arrow,
            InkTool.Text => Cursors.IBeam,
            InkTool.Eyedropper => Cursors.Cross,
            _ => Cursors.Pen
        };
    }

    /// <summary>
    /// Взять цвет из кадра под курсором.
    ///
    /// Читаем из <see cref="_shot"/>, а не с экрана: на экране поверх кадра лежат
    /// затемнение, пометки и сама панель, и пипетка брала бы их, а не картинку.
    /// Координаты окна переводим в пиксели снимка тем же множителем, что и экспорт, —
    /// иначе на мониторе с масштабом попадёшь мимо.
    ///
    /// После выбора сразу берём карандаш: цвет выбирают, чтобы им рисовать, и лишний
    /// клик по инструменту здесь только мешает.
    /// </summary>
    /// <summary>Кружок с цветом под курсором и его код — рядом с самим курсором.</summary>
    private void UpdateColorPeek(Point at)
    {
        try
        {
            var color = ColorSampling.At(_shot, at, Root.ActualWidth, Root.ActualHeight);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            PeekDot.Fill = brush;
            PeekText.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";

            ColorPeek.Visibility = Visibility.Visible;
            ColorPeek.UpdateLayout();

            // Ниже-правее курсора, но у краёв экрана переворачиваем: подсказка,
            // уехавшая за границу, бесполезна ровно там, где нужнее всего.
            double width = ColorPeek.ActualWidth, height = ColorPeek.ActualHeight;
            double left = at.X + 18, top = at.Y + 18;
            if (left + width > Root.ActualWidth - 4) left = at.X - width - 12;
            if (top + height > Root.ActualHeight - 4) top = at.Y - height - 12;

            Canvas.SetLeft(ColorPeek, Math.Max(4, left));
            Canvas.SetTop(ColorPeek, Math.Max(4, top));
        }
        catch { HideColorPeek(); }
    }

    private void HideColorPeek() => ColorPeek.Visibility = Visibility.Collapsed;

    private void PickColor(Point at)
    {
        try
        {
            var picked = ColorSampling.At(_shot, at, Root.ActualWidth, Root.ActualHeight);
            _color = picked;
            HighlightSwatch();
            EyedropperBtn.ToolTip = (Loc.English ? $"Picked color #{picked.R:X2}{picked.G:X2}{picked.B:X2}" : $"Пипетка: взят цвет #{picked.R:X2}{picked.G:X2}{picked.B:X2}");
            SetTool(InkTool.Pencil);
        }
        catch (Exception ex) { Log.Warn("Screenshot", $"Пипетка: {ex.Message}"); }
    }

    private void CycleThickness()
    {
        _thickness = (_thickness + 1) % Thicknesses.Length;
        double value = Thicknesses[_thickness];
        ThicknessDot.Width = ThicknessDot.Height = 5 + value;
        ThicknessBtn.ToolTip = (Loc.English ? $"Line width: {value:0.#} px" : $"Толщина линии: {value:0.#} px");
    }

    /// <summary>
    /// Насколько крупными становятся пиксели. Ширина кадра делится на это число, то
    /// есть по ширине укладывается примерно столько клеток независимо от разрешения
    /// монитора: на 1080p клетка около 16 пикселей, на 1440p около 21.
    /// </summary>
    private const double PixelateCells = 120;

    /// <summary>
    /// Копия всего снимка с крупными пикселями. Инструмент рисует её кусок, и в файл
    /// попадает ровно то же, что видно на экране. Разрешение сохраняем исходное —
    /// копия готовится в пикселях кадра, а не окна.
    ///
    /// ЗАЧЕМ ПИКСЕЛИ, А НЕ РАЗМЫТИЕ. Здесь стояло гауссово размытие радиусом 16.
    /// Для пряток ника или ключа этого мало: размытие обратимо в принципе, а на
    /// крупном тексте буквы остаются читаемыми. Усреднение по клетке уничтожает
    /// мелкие детали безвозвратно — восстанавливать там уже нечего.
    ///
    /// Делается в два шага: уменьшение с обычным сглаживанием (оно и усредняет
    /// клетку) и увеличение обратно ближайшим соседом, чтобы клетки остались
    /// квадратами, а не расплылись.
    /// </summary>
    private bool EnsureBlurred()
    {
        if (Ink.Blurred is not null) return true;

        try
        {
            double width = Root.ActualWidth, height = Root.ActualHeight;
            if (width <= 0 || height <= 0) return false;

            double factorX = _shot.PixelWidth / width;
            double factorY = _shot.PixelHeight / height;
            int cell = Math.Max(8, (int)Math.Round(_shot.PixelWidth / PixelateCells));
            int smallWidth = Math.Max(1, _shot.PixelWidth / cell);
            int smallHeight = Math.Max(1, _shot.PixelHeight / cell);

            var small = new TransformedBitmap(_shot, new ScaleTransform(
                (double)smallWidth / _shot.PixelWidth,
                (double)smallHeight / _shot.PixelHeight));
            small.Freeze();

            var image = new Image { Source = small, Width = width, Height = height };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
            image.Measure(new Size(width, height));
            image.Arrange(new Rect(0, 0, width, height));

            var bitmap = new RenderTargetBitmap(
                _shot.PixelWidth, _shot.PixelHeight, 96 * factorX, 96 * factorY, PixelFormats.Pbgra32);
            bitmap.Render(image);
            bitmap.Freeze();
            Ink.Blurred = bitmap;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Screenshot", $"Пикселизация недоступна: {ex.Message}");
            return false;
        }
    }

    // ---------------- Подпись ----------------

    /// <summary>Поле ввода прямо на снимке: человек печатает там же, где появится текст.</summary>
    private void StartCaption(Point at)
    {
        CommitCaption();
        _captionAt = at;

        var brush = new SolidColorBrush(_color);
        brush.Freeze();
        _caption = new TextBox
        {
            MinWidth = 60,
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = brush,
            CaretBrush = brush,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Segoe UI"),
            FontWeight = FontWeights.SemiBold,
            FontSize = InkLayer.CaptionSize(Thicknesses[_thickness]),
            Padding = new Thickness(2, 0, 2, 0),
            Cursor = Cursors.IBeam
        };
        // Поле стоит так, чтобы буквы оказались там же, где их нарисует экспорт
        Canvas.SetLeft(_caption, at.X - 3);
        Canvas.SetTop(_caption, at.Y - 2);
        Layer.Children.Add(_caption);

        _caption.Focus();
        Keyboard.Focus(_caption);
    }

    /// <summary>Закончить ввод: пустую подпись выбрасываем, непустую превращаем в фигуру.</summary>
    private void CommitCaption()
    {
        if (_caption is null) return;

        string text = _caption.Text.Trim();
        Layer.Children.Remove(_caption);
        _caption = null;

        if (text.Length == 0) return;

        PushHistory();
        Ink.Shapes.Add(new InkShape
        {
            Tool = InkTool.Text,
            Color = _color,
            Thickness = Thicknesses[_thickness],
            Start = _captionAt,
            Text = text
        });
        Ink.Refresh();
    }

    private void CancelCaption()
    {
        if (_caption is null) return;
        Layer.Children.Remove(_caption);
        _caption = null;
    }

    /// <summary>Запомнить состояние ДО изменения. Звать перед каждой правкой пометок.</summary>
    private void PushHistory()
    {
        _undone.Push([.. Ink.Shapes]);
        _redone.Clear();
    }

    private void RestoreShapes(List<InkShape> state)
    {
        Ink.Shapes.Clear();
        Ink.Shapes.AddRange(state);
        Ink.Refresh();
    }

    /// <summary>Убрать пометку под курсором. Ничего не нашли — щелчок просто пропадает.</summary>
    private void EraseAt(Point point)
    {
        for (int i = Ink.Shapes.Count - 1; i >= 0; i--)
        {
            if (!InkLayer.HitTest(Ink.Shapes[i], point, EraseTolerance)) continue;

            PushHistory();
            Ink.Shapes.RemoveAt(i);
            Ink.Refresh();
            return;
        }
    }

    private void Undo()
    {
        if (_undone.Count == 0) return;
        _redone.Push([.. Ink.Shapes]);
        RestoreShapes(_undone.Pop());
    }

    /// <summary>Вернуть отменённое. Ветка истории одна: нарисовал новое — возвращать больше нечего.</summary>
    private void Redo()
    {
        if (_redone.Count == 0) return;
        _undone.Push([.. Ink.Shapes]);
        RestoreShapes(_redone.Pop());
    }

    /// <summary>Затемнение всего экрана с вырезанным выделением (правило EvenOdd).</summary>
    private void UpdateDim()
    {
        // Пока выбирают цвет — кадр показываем как есть: сквозь затемнение оттенок
        // не подобрать, а пипетка всё равно берёт цвет из исходного кадра.
        if (_tool == InkTool.Eyedropper) { Dim.Data = null; return; }

        var full = new RectangleGeometry(new Rect(0, 0, Root.ActualWidth, Root.ActualHeight));
        if (_selection.IsEmpty || _selection.Width <= 0)
        {
            Dim.Data = full;
            return;
        }
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(full);
        group.Children.Add(new RectangleGeometry(_selection));
        Dim.Data = group;
    }

    private void UpdateSizeChip() => ShowSizeChip(_selection);

    /// <summary>Плашка с размером — и для своего выделения, и для подсвеченной области.</summary>
    private void ShowSizeChip(Rect area)
    {
        double factorX = _shot.PixelWidth / Math.Max(1, Root.ActualWidth);
        double factorY = _shot.PixelHeight / Math.Max(1, Root.ActualHeight);
        SizeText.Text = $"{Math.Round(area.Width * factorX)} × {Math.Round(area.Height * factorY)}";
        Canvas.SetLeft(SizeChip, Math.Max(4, area.Left));
        Canvas.SetTop(SizeChip, Math.Max(4, area.Top - 26));
        SizeChip.Visibility = Visibility.Visible;
    }

    /// <summary>Панель под выделением, а если снизу места нет — над ним.</summary>
    private void ShowToolbar()
    {
        Toolbar.Visibility = Visibility.Visible;
        Toolbar.UpdateLayout();

        double width = Toolbar.ActualWidth > 0 ? Toolbar.ActualWidth : 380;
        double height = Toolbar.ActualHeight > 0 ? Toolbar.ActualHeight : 40;

        double left = Math.Clamp(_selection.Right - width, 6, Math.Max(6, Root.ActualWidth - width - 6));
        double top = _selection.Bottom + 10;
        if (top + height > Root.ActualHeight - 6) top = Math.Max(6, _selection.Top - height - 10);

        Canvas.SetLeft(Toolbar, left);
        Canvas.SetTop(Toolbar, top);
    }

    // ---------------- Результат ----------------

    private async void Finish(bool copy, bool save)
    {
        // Пока идёт запись в буфер, окно остаётся живым (см. CopyAsync): повторное
        // нажатие кнопки или Enter/Ctrl+C не должно запустить второй Finish.
        if (_finishing) return;

        // Недонабранная подпись должна попасть в снимок, а не пропасть по кнопке
        CommitCaption();
        if (!_hasSelection) return;
        _finishing = true;

        using var saving = App.Installation.TryBeginWrite();
        if (saving is null) { Close(); return; }
        try
        {
            // Кадр собираем здесь — он требует потока интерфейса, — а вот кодирование
            // PNG и запись файла уводим в фон: на выделении в пол-4K это заметная
            // пауза перед закрытием окна, и человек видит подвисший оверлей.
            var image = RenderSelection();
            image.Freeze();

            // await без ConfigureAwait(false): продолжение обязано вернуться на поток
            // интерфейса — в буфер обмена, Close() и события окна.
            if (copy && !await ImageClipboard.CopyAsync(image))
            {
                Failed?.Invoke(new InvalidOperationException(Loc.Text("буфер обмена занят другой программой", "Another app is using the clipboard")));
                Close();
                return;
            }

            if (!save)
            {
                Log.Info("Screenshot", $"Область скопирована в буфер ({image.PixelWidth}x{image.PixelHeight})");
                Saved?.Invoke(null, copy);
                Close();
                return;
            }

            string folder = _screenshotFolder;
            Close();
            string file = await Task.Run(() => ScreenshotFiles.SaveAsync(folder, stream =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                encoder.Save(stream);
                return Task.CompletedTask;
            }));
            Log.Info("Screenshot", $"Область сохранена: {file} ({image.PixelWidth}x{image.PixelHeight})");
            Saved?.Invoke(file, copy);
        }
        catch (Exception ex)
        {
            Log.Error("Screenshot", ex);
            Failed?.Invoke(ex);
        }
        if (IsVisible) Close();
    }

    /// <summary>Файл (null — только буфер) и признак копирования. Уведомления показывает App.</summary>
    public static event Action<string?, bool>? Saved;
    public static event Action<Exception>? Failed;

    /// <summary>
    /// Выделение вместе с пометками в исходном разрешении: масштабируем координаты
    /// окна обратно в пиксели снимка, иначе на мониторе с масштабом картинка вышла бы
    /// мельче оригинала.
    /// </summary>
    private BitmapSource RenderSelection()
    {
        if (Ink.NeedsBlurred && Ink.Blurred is null)
            throw new InvalidOperationException(Loc.Text(
                "Пикселизация не применена. Снимок не сохранён и не скопирован.",
                "Pixelation failed. The image was neither saved nor copied."));
        double factorX = _shot.PixelWidth / Math.Max(1, Root.ActualWidth);
        double factorY = _shot.PixelHeight / Math.Max(1, Root.ActualHeight);
        int width = Math.Max(1, (int)Math.Round(_selection.Width * factorX));
        int height = Math.Max(1, (int)Math.Round(_selection.Height * factorY));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(factorX, factorY));
            dc.PushTransform(new TranslateTransform(-_selection.X, -_selection.Y));
            dc.DrawImage(_shot, new Rect(0, 0, Root.ActualWidth, Root.ActualHeight));
            Ink.DrawShapes(dc);
            dc.Pop();
            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
