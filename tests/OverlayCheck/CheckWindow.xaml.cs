using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura;
using Aura.Core.Capture;
using Aura.Core.Plugins;
using Aura.PluginSdk;
using Aura.Views;

namespace OverlayCheck;

// Standalone visual check. The app, its plugins and its capture services never start.
public partial class CheckWindow : Window
{
    private readonly string _system = $"Windows {Environment.OSVersion.Version}";
    private readonly BitmapSource _ring = DrawRing();
    private readonly OverlayImage _layer;
    private PluginScreenWindow? _overlay;
    private string? _mode;
    private readonly string? _preview;

    [STAThread]
    private static int Main(string[] args)
    {
        string? preview = args is ["--check", var path] ? path : null;
        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        return application.Run(new CheckWindow(preview));
    }

    private CheckWindow(string? preview)
    {
        InitializeComponent();
        _preview = preview;
        var pixels = new byte[_ring.PixelWidth * _ring.PixelHeight * 4];
        _ring.CopyPixels(pixels, _ring.PixelWidth * 4, 0);
        _layer = new OverlayImage(_ring.PixelWidth, _ring.PixelHeight, pixels, Corner.TopLeft, 0);
        if (preview is not null)
        {
            Opacity = 0;
            ShowInTaskbar = ShowActivated = false;
        }
        ContentRendered += (_, _) =>
        {
            if (_preview is not null) CheckPreview(_preview);
            else Refresh();
        };
        LocationChanged += (_, _) => Refresh();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(Refresh);
        Activated += (_, _) => Refresh();
        Deactivated += (_, _) => _overlay?.Hide();
        StateChanged += (_, _) => Refresh();
        Closed += (_, _) => _overlay?.Close();
    }

    private static BitmapSource DrawRing()
    {
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            var center = new Point(112, 112);
            draw.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(80, 68, 233, 124)), 28), center, 96, 96);
            draw.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromRgb(68, 233, 124)), 7), center, 96, 96);
        }
        var bitmap = new RenderTargetBitmap(224, 224, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void Refresh()
    {
        if (_preview is null && IsLoaded && IsActive && WindowState != WindowState.Minimized)
            PositionRing();
    }

    private void PositionRing()
    {
        try
        {
            var rect = new Rect(Target.PointToScreen(new Point()), Target.PointToScreen(new Point(Target.ActualWidth, Target.ActualHeight)));
            int index = 0;
            while (MonitorLayout.For(index) is { } monitor)
            {
                if (new Rect(monitor.X, monitor.Y, monitor.Width, monitor.Height).Contains(rect))
                {
                    Services.Settings.Current.MonitorIndex = index;
                    rect.Offset(-monitor.X, -monitor.Y);
                    var placement = OverlayPlacement.FromRect(rect, monitor.Width, monitor.Height,
                        rect.Height * 1080 / (monitor.Height * _layer.Height));
                    Present(_layer with { Placement = placement });
                    return;
                }
                index++;
            }
            _overlay?.Hide();
            Target.IsEnabled = false;
            State.Text = "Между мониторами";
            Hint.Text = "Переместите окно целиком на один монитор.";
            Details.Text = _system;
        }
        catch (Exception ex)
        {
            _overlay?.Close();
            _overlay = null;
            Target.IsEnabled = false;
            State.Text = "Сбой показа";
            Hint.Text = "Скопируйте текст ниже вместе с кодом ошибки.";
            Details.Text = $"{_system}\n{_mode}\n{ex.Message} (0x{ex.HResult:X8})";
        }
    }

    private void Present(OverlayImage layer)
    {
        if (_overlay is null)
        {
            _mode = "WPF";
            _overlay = PluginScreenWindow.Create("OverlayCheck", false, hwnd =>
            {
                try { PluginScreenWindow.ExcludeFromCapture(hwnd); }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 8)
                {
                    _mode = "WPF Win32=8 → DWM";
                    throw;
                }
            });
        }
        // The automated check exercises a real HWND without drawing over the user's screen.
        _overlay.Present(layer, _preview is null ? _ring :
            BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, new byte[4], 4));
        if (!_overlay.IsVisible) throw new InvalidOperationException("Окно скрыто.");
        Target.IsEnabled = true;
        State.Text = "Окно создано";
        Hint.Text = "Видно зелёное кольцо без чёрного фона? Нажмите кнопку в центре кольца мышью.";
        Details.Text = $"{_system}\n{_mode}  |  SetWindowDisplayAffinity OK\nGetWindowDisplayAffinity = 0x11";
    }

    private void Clicked(object sender, RoutedEventArgs e)
    {
        if (_overlay?.IsVisible != true) return;
        State.Text = "Нажатие прошло";
        Hint.Text = "Если видно одно кольцо без чёрного фона, вывод работает. Можно закрыть окно.";
        if (!Details.Text.EndsWith("Click OK", StringComparison.Ordinal)) Details.Text += "  |  Click OK";
    }

    private void CheckPreview(string path)
    {
        PositionRing();
        if (_overlay is null || !_overlay.IsVisible) throw new InvalidOperationException(Details.Text);
        UpdateLayout();
        var panel = (FrameworkElement)Content;
        var screen = new DrawingVisual();
        using (var draw = screen.RenderOpen())
        {
            var area = new Rect(RenderSize);
            draw.DrawRectangle(Background, null, area);
            draw.DrawRectangle(new VisualBrush(panel), null, new Rect(panel.TranslatePoint(new Point(), this), panel.RenderSize));
            draw.DrawImage(_ring, new Rect(Target.TranslatePoint(new Point(), this), Target.RenderSize));
        }
        var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(screen);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) png.Save(file);
        _overlay.Hide();
        PositionRing();
        if (_overlay?.IsVisible != true) throw new InvalidOperationException("No overlay after reactivation");
        Close();
    }
}
