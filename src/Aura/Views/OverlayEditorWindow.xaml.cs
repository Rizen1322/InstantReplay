using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Aura.Core.Capture;
using Aura.Core.Interop;
using Aura.Core.Plugins;
using Aura.Core.Settings;

namespace Aura.Views;

internal partial class OverlayEditorWindow : Window
{
    // One draft per plugin. Identical .cs copies can have the same display name.
    private sealed class Item(PluginSession session, string title)
    {
        public PluginSession Session { get; } = session;
        public string Title { get; } = title;
        internal readonly Image Preview = new() { Stretch = Stretch.Fill };
        internal OverlayImage? Layer = session.Layer;
        internal OverlayPlacement? Placement = session.Layer!.Placement;
        internal Rect Bounds;
        internal CancellationTokenRegistration Stop;
    }

    private readonly List<Item> _items = [];
    private Item Selected => (Item)LayerPicker.SelectedItem;
    private bool CanEdit => LayerPicker.SelectedItem is Item { Layer: not null };
    private OverlayImage Current => Selected.Layer!;
    private Rect Bounds => Selected.Bounds;
    private Rect _start;
    private Point _mouse;
    private string? _handle;
    private bool _sync;

    internal OverlayEditorWindow(PluginSession[] sessions, PluginSession? selected = null)
    {
        InitializeComponent();
        foreach (var session in sessions)
        {
            if (session.Layer == null) continue;
            bool duplicate = sessions.Any(s => s != session && s.Name == session.Name);
            var item = new Item(session, duplicate ? session.Id : session.Name);
            _items.Add(item);
            var preview = item.Preview;
            preview.Source = session.Preview;
            preview.Cursor = Cursors.SizeAll;
            preview.Tag = item;
            preview.MouseLeftButtonDown += BeginDrag;
            RenderOptions.SetBitmapScalingMode(preview, BitmapScalingMode.HighQuality);
            Stage.Children.Add(preview);
            LayerPicker.Items.Add(item);
        }
        if (_items.Count == 0)
            throw new InvalidOperationException(Loc.Text("Нет активных оверлеев.", "No active overlays."));
        LayerPicker.SelectedItem = _items.Find(i => i.Session == selected) ?? _items[^1];
        Surface.SizeChanged += (_, _) => Redraw();
        Tools.SizeChanged += (_, _) => PositionTools();
        bool watching = false;
        Loaded += (_, _) =>
        {
            if (watching) return;
            watching = true;
            foreach (var item in _items)
            {
                item.Session.PropertyChanged += PreviewChanged;
                item.Stop = item.Session.Stopping.Register(() => Dispatcher.InvokeAsync(() => Remove(item)));
                UpdatePreview(item);
            }
            Redraw();
        };
        Closed += (_, _) =>
        {
            foreach (var item in _items) Unsubscribe(item);
            _items.Clear();
        };
    }

    private void Unsubscribe(Item item)
    {
        item.Session.PropertyChanged -= PreviewChanged;
        item.Stop.Dispose();
    }

    private void Remove(Item item)
    {
        if (!_items.Remove(item)) return;
        Unsubscribe(item);
        if (_items.Count == 0) { Close(); return; }
        Stage.Children.Remove(item.Preview);
        LayerPicker.Items.Remove(item);
        SelectAvailableLayer();
        Redraw();
    }

    internal static void Edit(Window owner, PluginSession[] sessions, PluginSession? selected)
    {
        var settings = Services.Settings.Current;
        int index = MonitorLayout.Resolve(settings.MonitorIndex, settings.MonitorDeviceId);
        var monitor = MonitorLayout.For(index) ?? throw new InvalidOperationException(Loc.Text("Экран для записи отключён.", "The capture display is disconnected."));
        var window = new OverlayEditorWindow(sessions, selected) { Owner = owner };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            const uint noZOrder = 0x0004;
            NativeMethods.SetWindowPos(handle, 0, monitor.X, monitor.Y, 0, 0,
                noZOrder | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
            NativeMethods.SetWindowPos(handle, 0, monitor.X, monitor.Y, monitor.Width, monitor.Height, noZOrder);
        };
        var opacity = owner.Opacity;
        try
        {
            foreach (var session in sessions) session.SetEditing(true);
            owner.Opacity = 0;
            window.ShowDialog();
        }
        finally
        {
            owner.Opacity = opacity;
            foreach (var session in sessions) session.SetEditing(false);
        }
    }

    private void PreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PluginSession.Preview) || sender is not PluginSession session) return;
        if (_items.Find(i => i.Session == session) is { } item) UpdatePreview(item);
    }

    // SetOverlay(null) скрывает слой, но сессия осталась активной. Черновик
    // позиции сохраняем в памяти до следующего изображения этой же сессии.
    private void UpdatePreview(Item item)
    {
        var last = item.Layer;
        item.Layer = item.Session.Layer;
        item.Preview.Source = item.Session.Preview;
        if (item.Layer is not { } layer)
        {
            if (last is null) return;
            item.Preview.Visibility = Visibility.Collapsed;
            item.Bounds = Rect.Empty;
            LayerPicker.Items.Remove(item);
            SelectAvailableLayer();
        }
        else if (last is null)
        {
            item.Preview.Visibility = Visibility.Visible;
            int position = _items.TakeWhile(other => other != item).Count(other => other.Layer is not null);
            LayerPicker.Items.Insert(position, item);
            SelectAvailableLayer();
        }
        else if (last.Width == layer.Width && last.Height == layer.Height &&
                 last.Corner == layer.Corner && last.Margin == layer.Margin) return;
        Redraw();
    }

    private void SelectAvailableLayer()
    {
        if (!CanEdit && LayerPicker.Items.Count != 0) LayerPicker.SelectedIndex = 0;
    }

    private void LayerChanged(object sender, SelectionChangedEventArgs e)
    {
        Box.ReleaseMouseCapture();
        _handle = null;
        foreach (var item in _items) Panel.SetZIndex(item.Preview, item == LayerPicker.SelectedItem ? 1 : 0);
        Redraw();
    }

    private double W => Surface.ActualWidth;
    private double H => Surface.ActualHeight;
    private double MaxZoom => Math.Min(OverlayPlacement.MaxScale,
        Math.Min(W / Current.Width, H / Current.Height) * 1080 / H);
    private double Scale => Bounds.Height * 1080 / H / Current.Height;

    private static void Place(FrameworkElement element, Rect rect)
    {
        Canvas.SetLeft(element, rect.Left);
        Canvas.SetTop(element, rect.Top);
        element.Width = rect.Width;
        element.Height = rect.Height;
    }

    private void Redraw()
    {
        bool active = CanEdit;
        Box.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        LayerPicker.IsEnabled = Zoom.IsEnabled = Grow.IsEnabled = Shrink.IsEnabled =
            ResetSelected.IsEnabled = ApplyLayout.IsEnabled = active;
        ClearGuides();
        if (!active)
        {
            Info.Text = Loc.Text("Нет активных оверлеев.", "No active overlays.");
            return;
        }
        if (W <= 0 || H <= 0) return;
        foreach (var item in _items)
        {
            if (item.Layer is not { } layer) continue;
            item.Bounds = OverlayPlacement.Bounds(layer, W, H, item.Placement);
            Place(item.Preview, item.Bounds);
        }
        Place(Box, Bounds);
        UpdateTools();
    }

    private void UpdateTools()
    {
        _sync = true;
        Zoom.Maximum = MaxZoom;
        Zoom.Value = Scale;
        _sync = false;
        var dpi = VisualTreeHelper.GetDpi(this);
        Info.Text = $"{Bounds.Width * dpi.DpiScaleX:0} × {Bounds.Height * dpi.DpiScaleY:0} px   ·   {Scale:P0}";
        PositionTools();
    }

    private void PositionTools()
    {
        if (!CanEdit || Tools.ActualWidth <= 0) return;
        // Try the opposite edge first, then the corners if another plugin is there.
        bool bottom = Bounds.Top + Bounds.Height / 2 <= H / 2;
        foreach (bool below in new[] { bottom, !bottom })
        {
            double top = below ? H - Tools.ActualHeight - Tools.Margin.Bottom : Tools.Margin.Top;
            foreach (var align in new[] { HorizontalAlignment.Center, HorizontalAlignment.Left, HorizontalAlignment.Right })
            {
                double left = align switch
                {
                    HorizontalAlignment.Left => Tools.Margin.Left,
                    HorizontalAlignment.Right => W - Tools.ActualWidth - Tools.Margin.Right,
                    _ => (W - Tools.ActualWidth) / 2
                };
                var rect = new Rect(left, top, Tools.ActualWidth, Tools.ActualHeight);
                rect.Inflate(10, 10);
                if (_items.Any(i => i.Bounds.IntersectsWith(rect))) continue;
                Tools.VerticalAlignment = below ? VerticalAlignment.Bottom : VerticalAlignment.Top;
                Tools.HorizontalAlignment = align;
                return;
            }
        }
        Tools.HorizontalAlignment = HorizontalAlignment.Center;
        Tools.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
    }

    private void ClearGuides() => VerticalGuide.Visibility = HorizontalGuide.Visibility = Visibility.Hidden;

    private double Snap(double start, double size, double extent, bool horizontal, Border guide)
    {
        double best = 6, result = start, line = 0;
        void Consider(double target, double offset)
        {
            double candidate = target - offset;
            double distance = Math.Abs(candidate - start);
            if (distance >= best || candidate < 0 || candidate + size > extent) return;
            best = distance;
            result = candidate;
            line = target;
        }

        Consider(extent / 2, size / 2);
        foreach (var item in _items)
        {
            if (item == Selected || item.Layer is null) continue;
            var r = item.Bounds;
            double first = horizontal ? r.Left : r.Top, last = horizontal ? r.Right : r.Bottom;
            Consider(first, 0);
            Consider(first, size);
            Consider(last, 0);
            Consider(last, size);
            Consider((first + last) / 2, size / 2);
        }
        if (best < 6)
        {
            guide.Margin = horizontal ? new Thickness(line, 0, 0, 0) : new Thickness(0, line, 0, 0);
            guide.Visibility = Visibility.Visible;
        }
        return result;
    }

    internal void Move(double x, double y, double scale, bool snap = false)
    {
        if (!CanEdit || W <= 0 || H <= 0) return;
        scale = Math.Clamp(scale, OverlayPlacement.MinScale, Math.Max(OverlayPlacement.MinScale, MaxZoom));
        double w = Current.Width * scale * H / 1080, h = Current.Height * scale * H / 1080;
        ClearGuides();
        if (snap && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            x = Snap(x, w, W, true, VerticalGuide);
            y = Snap(y, h, H, false, HorizontalGuide);
        }
        Selected.Placement = OverlayPlacement.FromRect(new Rect(x, y, w, h), W, H, scale);
        Selected.Bounds = OverlayPlacement.Bounds(Current, W, H, Selected.Placement);
        Place(Selected.Preview, Bounds);
        Place(Box, Bounds);
        UpdateTools();
    }

    private void BeginDrag(object sender, MouseButtonEventArgs e)
    {
        if (sender is Image { Tag: Item item }) LayerPicker.SelectedItem = item;
        if (!CanEdit) return;
        _mouse = e.GetPosition(Surface);
        _start = Bounds;
        _handle = (e.OriginalSource as Border)?.Tag as string;
        Box.CaptureMouse();
        e.Handled = true;
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (!CanEdit || !Box.IsMouseCaptured) return;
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
        double original = _start.Height * 1080 / H / Current.Height;
        factor = Math.Max(OverlayPlacement.MinScale / original, Math.Min(factor, Math.Min(max, MaxZoom / original)));
        Move(left ? _start.Right - _start.Width * factor : _start.Left,
             top ? _start.Bottom - _start.Height * factor : _start.Top, original * factor);
    }

    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        Box.ReleaseMouseCapture();
        ClearGuides();
    }

    private void Resize(double value)
    {
        if (!CanEdit || H <= 0 || W <= 0) return;
        value = Math.Clamp(value, OverlayPlacement.MinScale, Math.Max(OverlayPlacement.MinScale, MaxZoom));
        double offset = (Scale - value) * H / 2160;
        Move(Bounds.X + Current.Width * offset, Bounds.Y + Current.Height * offset, value);
    }

    private void ZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_sync && IsLoaded) Resize(e.NewValue);
    }

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (!CanEdit || LayerPicker.IsDropDownOpen) return;
        if (e.OriginalSource is Image { Tag: Item item }) LayerPicker.SelectedItem = item;
        Resize(Scale * Math.Pow(1.08, e.Delta / 120.0));
        e.Handled = true;
    }

    private void Smaller(object sender, RoutedEventArgs e) { if (CanEdit) Resize(Scale / 1.1); }
    private void Larger(object sender, RoutedEventArgs e) { if (CanEdit) Resize(Scale * 1.1); }
    private void Reset(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        Selected.Placement = null;
        Redraw();
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (!CanEdit || LayerPicker.IsDropDownOpen) return;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        double n = (shift ? 10 : 1) / VisualTreeHelper.GetDpi(this).DpiScaleX;
        switch (e.Key)
        {
            case Key.Tab:
                int count = LayerPicker.Items.Count;
                LayerPicker.SelectedIndex = (LayerPicker.SelectedIndex + (shift ? -1 : 1) + count) % count;
                break;
            case Key.Left: Move(Bounds.X - n, Bounds.Y, Scale); break;
            case Key.Right: Move(Bounds.X + n, Bounds.Y, Scale); break;
            case Key.Up: Move(Bounds.X, Bounds.Y - n, Scale); break;
            case Key.Down: Move(Bounds.X, Bounds.Y + n, Scale); break;
            case Key.Escape: DialogResult = false; break;
            case Key.Enter: Save(this, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (!CanEdit) return;
        try
        {
            PluginSession.SavePlacements(_items.Where(i => i.Layer is not null).Select(i => (i.Session, i.Placement)));
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Error.Text = ex.Message;
            Error.Visibility = Visibility.Visible;
        }
    }
}
