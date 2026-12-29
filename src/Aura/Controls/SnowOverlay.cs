using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Aura.Controls;

/// <summary>
/// Снег над содержимым главного окна. Таймер работает только при активном
/// окне и разрешённой анимации, без привязки к частоте обновления монитора.
/// </summary>
public sealed class SnowOverlay : FrameworkElement
{
    private const int FlakeCount = 58;
    private const double Pi2 = Math.PI * 2.0;

    private readonly Random _rng = new(20261229);
    private readonly Flake[] _flakes = new Flake[FlakeCount];
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromSeconds(1.0 / 30)
    };
    private long _lastTick;
    private double _windPhase;
    private bool _active;

    // Кисти и геометрия общие для всех частиц слоя.
    private readonly SolidColorBrush[] _darkDotBrushes;
    private readonly SolidColorBrush[] _lightDotBrushes;
    private readonly Pen[] _darkCrystalPens;
    private readonly Pen[] _lightCrystalPens;
    private readonly Geometry _crystalGeometry;

    private struct Flake
    {
        public double X;          // Нормализованная координата 0..1 по ширине
        public double Y;          // Координата в пикселях
        public double Size;       // Радиус точки или полуразмер снежинки
        public double Speed;      // Пикселей в секунду
        public double SwayAmp;    // Амплитуда покачивания (px)
        public double SwayFreq;   // Частота покачивания (рад/с)
        public double Phase;      // Фаза покачивания
        public double Rotation;   // Угол поворота (для кристаллов)
        public double RotSpeed;   // Скорость вращения (град/с)
        public double Twinkle;    // Фаза мерцания
        public int Depth;         // 0 = дальний, 1 = средний, 2 = ближний
        public int AlphaBucket;   // 0..3
        public MatrixTransform? Crystal;
    }

    // Общее значение для слоя и верхних краёв кнопок. Другие окна его не наследуют.
    public static readonly DependencyProperty SnowEnabledProperty = DependencyProperty.RegisterAttached(
        "SnowEnabled", typeof(bool), typeof(SnowOverlay),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits, OnSnowEnabledChanged));

    public static bool GetSnowEnabled(DependencyObject target) => (bool)target.GetValue(SnowEnabledProperty);
    public static void SetSnowEnabled(DependencyObject target, bool value) => target.SetValue(SnowEnabledProperty, value);

    public static readonly DependencyProperty CanvasColorProperty = DependencyProperty.Register(
        nameof(CanvasColor), typeof(Color), typeof(SnowOverlay),
        new FrameworkPropertyMetadata(Colors.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public Color CanvasColor
    {
        get => (Color)GetValue(CanvasColorProperty);
        set => SetValue(CanvasColorProperty, value);
    }

    public SnowOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;

        _darkDotBrushes =
        [
            FrozenBrush(Color.FromArgb(46, 224, 240, 255)),
            FrozenBrush(Color.FromArgb(78, 232, 244, 255)),
            FrozenBrush(Color.FromArgb(118, 242, 249, 255)),
            FrozenBrush(Color.FromArgb(165, 255, 255, 255))
        ];

        _lightDotBrushes =
        [
            FrozenBrush(Color.FromArgb(56, 128, 168, 214)),
            FrozenBrush(Color.FromArgb(88, 108, 152, 204)),
            FrozenBrush(Color.FromArgb(124, 92, 138, 192)),
            FrozenBrush(Color.FromArgb(165, 164, 198, 232))
        ];

        _darkCrystalPens =
        [
            FrozenPen(Color.FromArgb(62, 214, 236, 255), 0.9),
            FrozenPen(Color.FromArgb(95, 228, 244, 255), 1.0),
            FrozenPen(Color.FromArgb(132, 242, 250, 255), 1.1),
            FrozenPen(Color.FromArgb(168, 255, 255, 255), 1.15)
        ];

        _lightCrystalPens =
        [
            FrozenPen(Color.FromArgb(62, 114, 158, 208), 0.95),
            FrozenPen(Color.FromArgb(92, 92, 138, 196), 1.05),
            FrozenPen(Color.FromArgb(125, 76, 126, 184), 1.15),
            FrozenPen(Color.FromArgb(150, 68, 116, 174), 1.2)
        ];

        _crystalGeometry = BuildCrystalGeometry();

        _timer.Tick += OnRenderTick;
        Loaded += (_, _) => UpdateRunning();
        Unloaded += (_, _) => _timer.Stop();
        IsVisibleChanged += (_, _) => UpdateRunning();
        SizeChanged += (_, _) => UpdateRunning();
    }

    // Первый OnRender может предшествовать событию SizeChanged. Слой должен быть
    // виден с первого кадра и при выключенной системной анимации.
    protected override Size ArrangeOverride(Size finalSize)
    {
        double oldHeight = RenderSize.Height;
        if (oldHeight <= 0)
            SeedFlakes(finalSize.Height);
        else if (oldHeight != finalSize.Height)
            foreach (ref var flake in _flakes.AsSpan())
                flake.Y *= finalSize.Height / oldHeight;
        return finalSize;
    }

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen FrozenPen(Color c, double thickness)
    {
        var p = new Pen(FrozenBrush(c), thickness / 6.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        p.Freeze();
        return p;
    }

    private static Geometry BuildCrystalGeometry()
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            // Шестилучевая снежинка с тонкими ветвями в единичном радиусе 1.0
            for (int i = 0; i < 6; i++)
            {
                double a = i * Math.PI / 3.0;
                double ca = Math.Cos(a);
                double sa = Math.Sin(a);

                ctx.BeginFigure(new Point(0, 0), false, false);
                ctx.LineTo(new Point(ca, sa), true, false);

                // Маленькие боковые лучики на 0.58 радиуса
                double bx = ca * 0.58;
                double by = sa * 0.58;
                const double branchLen = 0.28;

                double a1 = a + 0.62;
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a1) * branchLen, by + Math.Sin(a1) * branchLen), true, false);

                double a2 = a - 0.62;
                ctx.BeginFigure(new Point(bx, by), false, false);
                ctx.LineTo(new Point(bx + Math.Cos(a2) * branchLen, by + Math.Sin(a2) * branchLen), true, false);
            }
        }
        g.Freeze();
        return g;
    }

    private static void OnSnowEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is SnowOverlay layer)
        {
            layer.UpdateRunning();
            layer.InvalidateVisual();
        }
        else if (target is SnowButtonBorder border) border.InvalidateVisual();
    }

    public void SetActive(bool active)
    {
        _active = active;
        UpdateRunning();
    }

    private void UpdateRunning()
    {
        bool animate = _active && IsLoaded && IsVisible && GetSnowEnabled(this)
            && ActualWidth > 1 && ActualHeight > 1 && SystemParameters.ClientAreaAnimation;
        if (_timer.IsEnabled == animate) return;
        _lastTick = Stopwatch.GetTimestamp();
        _timer.IsEnabled = animate;
    }

    private void SeedFlakes(double height)
    {
        double h = Math.Max(1, height);
        for (int i = 0; i < _flakes.Length; i++)
            _flakes[i] = CreateFlake(_rng.NextDouble() * h, i);
    }

    private Flake CreateFlake(double y, int index)
    {
        // 55% дальний слой, 32% средний, 13% ближний с кристаллами
        int depth = (100 * index / FlakeCount) switch { < 55 => 0, < 87 => 1, _ => 2 };
        bool crystal = depth == 2 && index % 4 != 0;

        // Кристаллы чаще появляются ближе к краям окна, чтобы не перекрывать текст по центру
        double x = _rng.NextDouble();
        if (crystal && x > 0.24 && x < 0.76 && _rng.NextDouble() < 0.65)
            x = _rng.NextDouble() < 0.5 ? _rng.NextDouble() * 0.22 : 0.78 + _rng.NextDouble() * 0.22;

        return new Flake
        {
            X = x,
            Y = y,
            Depth = depth,
            Crystal = crystal ? _flakes[index].Crystal ?? new MatrixTransform() : null,
            Size = crystal
                ? 4.6 + _rng.NextDouble() * 3.4
                : depth == 0
                    ? 1.0 + _rng.NextDouble() * 0.9
                    : depth == 1
                        ? 1.6 + _rng.NextDouble() * 1.1
                        : 2.3 + _rng.NextDouble() * 1.2,
            Speed = depth == 0
                ? 11 + _rng.NextDouble() * 9
                : depth == 1
                    ? 20 + _rng.NextDouble() * 14
                    : 28 + _rng.NextDouble() * 16,
            SwayAmp = depth == 0
                ? 8 + _rng.NextDouble() * 10
                : depth == 1
                    ? 14 + _rng.NextDouble() * 14
                    : 18 + _rng.NextDouble() * 18,
            SwayFreq = 0.35 + _rng.NextDouble() * 0.45,
            Phase = _rng.NextDouble() * Pi2,
            Rotation = _rng.NextDouble() * 360.0,
            RotSpeed = (_rng.NextDouble() < 0.5 ? -1 : 1) * (10 + _rng.NextDouble() * 18),
            Twinkle = _rng.NextDouble() * Pi2,
            AlphaBucket = depth == 0
                ? _rng.Next(0, 2)
                : depth == 1
                    ? _rng.Next(1, 3)
                    : _rng.Next(2, 4)
        };
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (!_timer.IsEnabled) return;
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0, 0.1);
        _lastTick = now;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        _windPhase += dt * 0.16;
        double wind = Math.Sin(_windPhase) * 0.008 + Math.Sin(_windPhase * 2.3) * 0.003;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref var f = ref _flakes[i];
            f.Y += f.Speed * dt;
            f.Phase += f.SwayFreq * dt;
            f.Twinkle += dt * 1.4;
            f.X += wind * (0.4 + f.Depth * 0.35) * dt;
            if (f.Crystal is not null) f.Rotation = (f.Rotation + f.RotSpeed * dt) % 360.0;

            if (f.X < -0.05) f.X = 1.04;
            else if (f.X > 1.05) f.X = -0.04;

            if (f.Y > h + 16)
                f = CreateFlake(-10 - _rng.NextDouble() * 24, i);
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!GetSnowEnabled(this)) return;
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 1 || h <= 1) return;

        var color = CanvasColor;
        bool dark = color.R * 0.299 + color.G * 0.587 + color.B * 0.114 < 128;
        var dots = dark ? _darkDotBrushes : _lightDotBrushes;
        var pens = dark ? _darkCrystalPens : _lightCrystalPens;
        const double fadeEdge = 64.0;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref readonly var f = ref _flakes[i];
            double px = f.X * w + Math.Sin(f.Phase) * f.SwayAmp;
            double py = f.Y;
            if (px < -18 || px > w + 18 || py < -18 || py > h + 18) continue;

            // Плавное появление сверху и растворение снизу
            double fade = 1.0;
            if (py < fadeEdge) fade = Math.Clamp((py + 8) / (fadeEdge + 8), 0.0, 1.0);
            else if (py > h - fadeEdge) fade = Math.Clamp((h - py) / fadeEdge, 0.0, 1.0);

            double twinkle = 0.78 + 0.22 * Math.Sin(f.Twinkle);
            double opacity = fade * twinkle;
            if (opacity <= 0.04) continue;

            dc.PushOpacity(opacity);
            if (f.Crystal is { } transform)
            {
                var matrix = Matrix.Identity;
                matrix.Scale(f.Size, f.Size);
                matrix.Rotate(f.Rotation);
                matrix.Translate(px, py);
                transform.Matrix = matrix;
                dc.PushTransform(transform);
                dc.DrawGeometry(null, pens[f.AlphaBucket], _crystalGeometry);
                dc.Pop();
            }
            else
            {
                dc.DrawEllipse(dots[f.AlphaBucket], null, new Point(px, py), f.Size, f.Size);
            }
            dc.Pop();
        }
    }
}
