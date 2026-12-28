using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Aura.Core.Capture;
using Aura.Core.Interop;
using Aura.Core.Plugins;
using Aura.Core.Settings;

namespace Aura.Views;

internal partial class OverlayEditorWindow : Window
{
    private readonly PluginSession _session;
    private OverlayImage _image;
    private OverlayPlacement? _placement;
    private Rect _rect, _start;
    private Point _mouse;
    private string? _handle;
    private bool _sync;

    internal OverlayEditorWindow(PluginSession session)
    {
        _session = session;
        _image = session.Layer ?? throw new InvalidOperationException(Loc.Text("Плагин пока не передал изображение.", "No overlay image yet."));
        _placement = _image.Placement;
        InitializeComponent();
        PluginName.Text = session.Name;
        DataContext = session;
        Surface.SizeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            session.PropertyChanged += PreviewChanged;
            Redraw();
        };
        Closed += (_, _) => session.PropertyChanged -= PreviewChanged;
    }

    internal static void Edit(Window owner, PluginSession session)
    {
        var settings = Services.Settings.Current;
        int index = MonitorLayout.Resolve(settings.MonitorIndex, settings.MonitorDeviceId);
        var monitor = MonitorLayout.For(index) ?? throw new InvalidOperationException(Loc.Text("Экран для записи отключён.", "The capture display is disconnected."));
        var window = new OverlayEditorWindow(session) { Owner = owner };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            const uint noZOrder = 0x0004;
            NativeMethods.SetWindowPos(handle, 0, monitor.X, monitor.Y, 0, 0,
                noZOrder | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            NativeMethods.SetWindowPos(handle, 0, monitor.X, monitor.Y, monitor.Width, monitor.Height, noZOrder);
        };
        using var onStop = session.Stopping.Register(() => window.Dispatcher.InvokeAsync(() =>
        {
            if (window.IsVisible) window.Close();
        }));
        var opacity = owner.Opacity;
        try
        {
            session.SetEditing(true);
            owner.Opacity = 0;
            window.ShowDialog();
        }
        finally
        {
            session.SetEditing(false);
            owner.Opacity = opacity;
        }
    }

    private void PreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PluginSession.Preview) || _session.Layer is not { } layer) return;
        if (_image.Width == layer.Width && _image.Height == layer.Height) return;
        _image = layer;
        Redraw();
    }

    private double W => Surface.ActualWidth;
    private double H => Surface.ActualHeight;
    private double MaxZoom => Math.Min(OverlayPlacement.MaxScale,
        Math.Min(W / _image.Width, H / _image.Height) * 1080 / H);
    private double Scale => _rect.Height * 1080 / H / _image.Height;

    private void Redraw()
    {
        if (W <= 0 || H <= 0) return;
        _rect = OverlayPlacement.Bounds(_image, W, H, _placement);
        Canvas.SetLeft(Box, _rect.Left);
        Canvas.SetTop(Box, _rect.Top);
        Box.Width = _rect.Width;
        Box.Height = _rect.Height;
        _sync = true;
        Zoom.Maximum = MaxZoom;
        Zoom.Value = Scale;
        _sync = false;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        Info.Text = $"{_rect.Width * dpi.DpiScaleX:0} × {_rect.Height * dpi.DpiScaleY:0} px   ·   {Scale:P0}";
        Tools.VerticalAlignment = _rect.Y + _rect.Height / 2 > H / 2 ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        VerticalGuide.Visibility = Math.Abs(_rect.Left * 2 + _rect.Width - W) < 0.1 ? Visibility.Visible : Visibility.Hidden;
        HorizontalGuide.Visibility = Math.Abs(_rect.Top * 2 + _rect.Height - H) < 0.1 ? Visibility.Visible : Visibility.Hidden;
    }

    private void Move(double x, double y, double scale, bool snap = false)
    {
        scale = Math.Clamp(scale, OverlayPlacement.MinScale, Math.Max(OverlayPlacement.MinScale, MaxZoom));
        double w = _image.Width * scale * H / 1080, h = _image.Height * scale * H / 1080;
        if (snap && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            if (Math.Abs(x - (W - w) / 2) < 6) x = (W - w) / 2;
            if (Math.Abs(y - (H - h) / 2) < 6) y = (H - h) / 2;
        }
        _placement = OverlayPlacement.FromRect(new Rect(x, y, w, h), W, H, scale);
        Redraw();
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        _mouse = e.GetPosition(Surface);
        _start = _rect;
        _handle = (e.OriginalSource as Border)?.Tag as string;
        Box.CaptureMouse();
        e.Handled = true;
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (!Box.IsMouseCaptured) return;
        var delta = e.GetPosition(Surface) - _mouse;
        if (_handle == null)
        {
            Move(_start.X + delta.X, _start.Y + delta.Y, Scale, snap: true);
            return;
        }
        bool left = _handle[0] == 'L', top = _handle[1] == 'T';
        var diagonal = new Vector(left ? -_start.Width : _start.Width, top ? -_start.Height : _start.Height);
        double factor = 1 + Vector.Multiply(delta, diagonal) / diagonal.LengthSquared;
        double max = Math.Min((left ? _start.Right : W - _start.Left) / _start.Width,
                              (top ? _start.Bottom : H - _start.Top) / _start.Height);
        double original = _start.Height * 1080 / H / _image.Height;
        factor = Math.Max(OverlayPlacement.MinScale / original, Math.Min(factor, Math.Min(max, MaxZoom / original)));
        Move(left ? _start.Right - _start.Width * factor : _start.Left,
             top ? _start.Bottom - _start.Height * factor : _start.Top, original * factor);
    }

    private void EndDrag(object sender, MouseButtonEventArgs e) => Box.ReleaseMouseCapture();

    private void Resize(double value)
    {
        if (H <= 0 || W <= 0) return;
        value = Math.Clamp(value, OverlayPlacement.MinScale, Math.Max(OverlayPlacement.MinScale, MaxZoom));
        double offset = (Scale - value) * H / 2160;
        Move(_rect.X + _image.Width * offset, _rect.Y + _image.Height * offset, value);
    }

    private void ZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sync && IsLoaded) Resize(e.NewValue);
    }

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        Resize(Scale * Math.Pow(1.08, e.Delta / 120.0));
        e.Handled = true;
    }

    private void Smaller(object sender, RoutedEventArgs e) => Resize(Scale / 1.1);
    private void Larger(object sender, RoutedEventArgs e) => Resize(Scale * 1.1);
    private void Reset(object sender, RoutedEventArgs e) { _placement = null; Redraw(); }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        double n = (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 10 : 1)
            / System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
        switch (e.Key)
        {
            case Key.Left: Move(_rect.X - n, _rect.Y, Scale); break;
            case Key.Right: Move(_rect.X + n, _rect.Y, Scale); break;
            case Key.Up: Move(_rect.X, _rect.Y - n, Scale); break;
            case Key.Down: Move(_rect.X, _rect.Y + n, Scale); break;
            case Key.Escape: DialogResult = false; break;
            case Key.Enter: Save(this, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try { _session.SavePlacement(_placement); DialogResult = true; }
        catch (Exception ex) { Info.Text = ex.Message; }
    }
}
