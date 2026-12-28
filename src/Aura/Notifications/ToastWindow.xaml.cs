using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Aura.Core.Settings;
using static Aura.Core.Interop.NativeMethods;

namespace Aura.Notifications;

/// <summary>Что показать в уведомлении.</summary>
public sealed record ToastContent(
    string Title,
    string Subtitle,
    Geometry? Icon,
    Brush Tint,
    string? BusyTitle = null,
    string? Hint = null,
    bool WantsThumbnail = false,
    string? ActionLabel = null,
    Action? ActionCallback = null);

/// <summary>
/// Окно уведомления поверх всех окон.
///
/// Не отбирает фокус у игры и пропускает клики насквозь: WS_EX_NOACTIVATE |
/// WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW (последний убирает окно из Alt-Tab).
/// Системная рамка гасится через DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE — иначе
/// вокруг прозрачного окна остаётся светлая линия.
///
/// Ограничение платформы: поверх ИСКЛЮЧИТЕЛЬНОГО полноэкранного режима оверлеи
/// не рисуются в принципе; в оконном и безрамочном — работают.
/// </summary>
public partial class ToastWindow : Window
{
    private readonly Storyboard _spin;
    private DispatcherTimer? _expandTimer, _hideTimer;

    // Что показать, когда капсула развернётся: приходит либо по событию
    // «файл дописан», либо по страховочному таймеру, если события не будет.
    private ToastContent? _pending;
    private double _pendingSeconds = 3.5;
    private Func<ImageSource?>? _pendingThumb;

    public Action? CancelAction { get; init; }
    private Action? _actionCallback;

    public bool HasActiveAction => IsVisible && ActionButton.Visibility == Visibility.Visible;

    private void ActionClick(object sender, RoutedEventArgs e)
    {
        var callback = _actionCallback;
        if (callback is null || ActionButton.Visibility != Visibility.Visible) return;
        _actionCallback = null;
        ActionButton.Visibility = Visibility.Collapsed;
        HideToast();
        callback();
    }

    private void CardContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // ClipToBounds у Border режет только по прямоугольнику, поэтому полоска
        // времени вылезала за скругление карточки. Внутренний радиус: 14 - 1.
        CardContent.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 13, 13);
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        if (CancelAction is null || CancelButton.Visibility != Visibility.Visible) return;
        CancelButton.Visibility = Visibility.Collapsed;
        SubText.Text = Loc.Text("Отменяю…", "Canceling…");
        SubText.Visibility = Visibility.Visible;
        CancelAction();
    }

    public ToastWindow()
    {
        InitializeComponent();

        var rotate = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(rotate, Spin);
        Storyboard.SetTargetProperty(rotate, new PropertyPath("RenderTransform.Angle"));
        _spin = new Storyboard();
        _spin.Children.Add(rotate);

        SourceInitialized += (_, _) => ApplyNativeStyles();
    }

    private void ApplyNativeStyles()
    {
        UpdateClickThrough(interactive: CancelAction is not null || _actionCallback is not null);
        var hwnd = new WindowInteropHelper(this).Handle;

        // Рамку гасит композитор: у прозрачного окна иначе остаётся светлая линия
        uint none = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(uint));
    }

    private void UpdateClickThrough(bool interactive)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
        SetWindowLongW(hwnd, GWL_EXSTYLE,
            (interactive ? ex & ~WS_EX_TRANSPARENT : ex | WS_EX_TRANSPARENT) |
            WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Показать уведомление. Повторный вызов заменяет содержимое.</summary>
    public void ShowToast(ToastContent content, NotificationPosition position, double seconds,
                          Func<ImageSource?>? thumbnailSource, double maxWaitSeconds = 10)
    {
        _expandTimer?.Stop();
        _hideTimer?.Stop();

        // Сбрасываем сдвиг от прошлого ухода: иначе следующее уведомление
        // появлялось бы смещённым.
        CardShift.BeginAnimation(TranslateTransform.XProperty, null);
        CardShift.BeginAnimation(TranslateTransform.YProperty, null);
        CardShift.X = 0;
        CardShift.Y = 0;

        Place(position);
        bool busy = content.BusyTitle is not null;
        Fill(content, busy);

        bool wasVisible = IsVisible && Opacity > 0.5;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            // Ещё раз после показа: скрытое окно WPF при Show ставит по своим
            // Left/Top, а поправку масштаба другого монитора получает только
            // видимое. Окно пока прозрачное, перестановку не видно.
            Place(position);
        }
        if (!wasVisible) AppearAnimation();

        _pending = content;
        _pendingSeconds = seconds;
        _pendingThumb = thumbnailSource;

        if (!busy)
            Finish(content, seconds, thumbnailSource);
        else if (CancelAction is null)
            // Обычное сохранение имеет страховочный таймер. Уведомление с кнопкой
            // отмены закрывает владелец операции в finally, сколько бы она ни шла.
            _expandTimer = StartTimer(maxWaitSeconds, () => Finish(_pending!, seconds, thumbnailSource));
    }

    /// <summary>Снимок вёрстки в режиме --dev: содержимое без показа и анимаций.</summary>
    internal void PrepareForSnapshot(ToastContent content)
    {
        Fill(content, busy: false);
        LifeTrack.Opacity = 1;
        LifeScale.ScaleX = 0.7;
        Life.Background = Tint(content);
    }

    /// <summary>Обновить заголовок работающего уведомления (например, прогресс загрузки FFmpeg).</summary>
    public void UpdateBusyTitle(string title)
    {
        if (!IsVisible) return;
        TitleText.Text = title;
    }

    /// <summary>Работа закончена: карточка показывает результат.</summary>
    public void CompleteToast(string title, string subtitle, string? actionLabel = null, Action? actionCallback = null)
    {
        if (_pending is null || !IsVisible) return;
        _expandTimer?.Stop();
        _pending = _pending with
        {
            Title = title,
            Subtitle = subtitle,
            BusyTitle = null,
            ActionLabel = actionLabel,
            ActionCallback = actionCallback
        };
        Fill(_pending, busy: false);
        Finish(_pending, _pendingSeconds, _pendingThumb);
    }

    private static SolidColorBrush Tint(ToastContent content) =>
        new((content.Tint as SolidColorBrush)?.Color ?? Colors.White);

    /// <summary>Текст, значок и цвет. Размер карточки при этом не меняется.</summary>
    private void Fill(ToastContent content, bool busy)
    {
        var tint = Tint(content).Color;
        TitleText.Text = busy ? content.BusyTitle! : content.Title;
        bool showCancel = busy && CancelAction is not null;
        _actionCallback = !busy ? content.ActionCallback : null;
        bool showAction = !showCancel && !busy && !string.IsNullOrWhiteSpace(content.ActionLabel) && _actionCallback is not null;
        CancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        ActionButton.Content = showAction ? content.ActionLabel : null;
        ActionButton.Visibility = showAction ? Visibility.Visible : Visibility.Collapsed;
        UpdateClickThrough(interactive: showCancel || showAction);
        SubText.Text = busy && CancelAction is null ? Loc.Text("секунду…", "one moment…") : content.Subtitle;
        SubText.Visibility = string.IsNullOrWhiteSpace(SubText.Text) ? Visibility.Collapsed : Visibility.Visible;
        TitleText.FontSize = SubText.Visibility == Visibility.Visible ? 13 : 13.5;
        HintText.Visibility = showCancel || showAction ? Visibility.Collapsed : Visibility.Visible;
        HintText.Text = busy ? "" : content.Hint ?? "";

        // Цвет события на значке и полоске, подложка значка того же цвета, но
        // приглушённая: плотная цветная плитка кричала поверх игры.
        ArtIcon.Data = content.Icon;
        ArtIcon.Foreground = new SolidColorBrush(tint);
        Art.Background = new SolidColorBrush(busy ? Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)
                                                  : Color.FromArgb(0x22, tint.R, tint.G, tint.B));
        Art.Width = 36;
        Art.CornerRadius = new CornerRadius(10);
        Shot.Source = null;
        // Сначала снять анимации прошлого уведомления. Кадр сохранения гасит значок
        // анимацией до нуля, и она держит своё значение сколько угодно: простое
        // присваивание Opacity её не перебивает. Раньше после первого же
        // «Повтор сохранён» у всех следующих уведомлений значка не было, только
        // пустая цветная плитка.
        Shot.BeginAnimation(OpacityProperty, null);
        ArtIcon.BeginAnimation(OpacityProperty, null);
        Shot.Opacity = 0;
        ArtIcon.Opacity = busy ? 0 : 1;
        Spin.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) _spin.Begin();
        else _spin.Stop();
        LifeTrack.BeginAnimation(OpacityProperty, null);
        LifeTrack.Opacity = 0;
    }

    /// <summary>Итог: кадр из записи вместо значка, полоска времени и таймер ухода.</summary>
    private void Finish(ToastContent content, double seconds, Func<ImageSource?>? thumbnailSource)
    {
        if (content.BusyTitle is not null) Fill(content with { BusyTitle = null }, busy: false);

        if (content.WantsThumbnail && thumbnailSource?.Invoke() is { } image)
            SetThumbnail(content, image);

        Life.Background = Tint(content);
        LifeTrack.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromSeconds(0.2)));
        LifeScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromSeconds(Math.Max(1, seconds))));

        _hideTimer = StartTimer(Math.Max(1, seconds), HideToast);
    }

    internal void SetThumbnail(ToastContent content, ImageSource image)
    {
        if (!IsVisible || !ReferenceEquals(_pending, content)) return;
        // Кадр шире значка: 16:9, как сама запись
        Art.Width = 64;
        Art.CornerRadius = new CornerRadius(7);
        Shot.Source = image;
        Shot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromSeconds(0.3)));
        ArtIcon.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromSeconds(0.2)));
    }

    private void AppearAnimation()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromSeconds(0.38);
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromSeconds(0.22)));
        CardShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(Card.VerticalAlignment == VerticalAlignment.Top ? -14 : 14, 0, time) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, time) { EasingFunction = ease });
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, time) { EasingFunction = ease });
    }

    public void HideToast()
    {
        _hideTimer?.Stop();
        var fade = new DoubleAnimation(0, TimeSpan.FromSeconds(0.28)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) => { if (Opacity <= 0.01) Hide(); };
        BeginAnimation(OpacityProperty, fade);
        CardShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, Card.VerticalAlignment == VerticalAlignment.Top ? -8 : 8, TimeSpan.FromSeconds(0.28)));
        CardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.97, TimeSpan.FromSeconds(0.28)));
        CardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.97, TimeSpan.FromSeconds(0.28)));
    }

    /// <summary>
    /// Уведомление на том мониторе, где сейчас игра (окно на переднем плане), а не
    /// всегда на основном. С двумя мониторами оно раньше появлялось на втором
    /// экране, куда во время игры никто не смотрит.
    ///
    /// Координаты в физических пикселях монитора. Сначала окно переносится на
    /// нужный монитор без смены размера: если там другой масштаб, WPF сам
    /// пересчитает размер по WM_DPICHANGED. Потом ставится в угол уже с размером
    /// в масштабе этого монитора. Одним вызовом с готовым размером нельзя:
    /// система масштабирует его ещё раз по своей подсказке.
    /// </summary>
    private bool PlaceOnForegroundMonitor(bool top, bool left, bool center)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            IntPtr foreground = GetForegroundWindow();
            IntPtr monitor = MonitorFromWindow(foreground, MonitorDefaultToPrimary);
            var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info)) return false;
            double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0 ? dpi / 96.0 : 1.0;

            var work = info.rcWork;
            SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);

            int width = (int)Math.Round(Width * scale), height = (int)Math.Round(Height * scale);
            int x = center ? work.Left + (work.Right - work.Left - width) / 2
                  : left ? work.Left : work.Right - width;
            int y = top ? work.Top : work.Bottom - height;
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
            return true;
        }
        catch { return false; }
    }

    private const uint MonitorDefaultToPrimary = 1;
    private const uint SwpNoSize = 0x0001, SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    /// <summary>Окно прижимается к нужному углу рабочего стола, карточка к тому же углу внутри.</summary>

    private void Place(NotificationPosition position)
    {
        bool top = position is NotificationPosition.TopLeft or NotificationPosition.TopRight or NotificationPosition.TopCenter;
        bool left = position is NotificationPosition.TopLeft or NotificationPosition.BottomLeft;
        bool center = position is NotificationPosition.TopCenter;

        if (!PlaceOnForegroundMonitor(top, left, center))
        {
            var area = SystemParameters.WorkArea;
            Left = center ? area.Left + (area.Width - Width) / 2 : left ? area.Left : area.Right - Width;
            Top = top ? area.Top : area.Bottom - Height;
        }

        Card.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Card.HorizontalAlignment = center ? HorizontalAlignment.Center
                                 : left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        // Отступ от края экрана: вплотную к рамке уведомление смотрится обрезанным.
        // По центру отступы обязаны быть симметричными — иначе карточка уезжает
        // вбок ровно на половину разницы.
        const double edge = 24;
        double leftMargin = center ? edge : left ? edge : 0;
        double rightMargin = center ? edge : left ? 0 : edge;
        Card.Margin = new Thickness(leftMargin, top ? edge : 0, rightMargin, top ? 0 : edge);
        Card.RenderTransformOrigin = new Point(left || center ? 0 : 1, top ? 0 : 1);
    }

    private static DispatcherTimer StartTimer(double seconds, Action action)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) => { timer.Stop(); action(); };
        timer.Start();
        return timer;
    }
}
