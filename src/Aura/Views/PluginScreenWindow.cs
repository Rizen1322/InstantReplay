using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.Core.Capture;
using Aura.Core.Plugins;
using Aura.Core.Settings;
using static Aura.Core.Interop.NativeMethods;

namespace Aura.Views;

// Only the desktop copy lives here. The recorder always composites the original pixels.
internal sealed class PluginScreenWindow : Window
{
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private nint _handle;
    private OverlayImage? _layer;
    private bool _refreshPending;

    internal PluginScreenWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        ShowInTaskbar = false;
        Topmost = true;
        Width = Height = 1;
        WindowStartupLocation = WindowStartupLocation.Manual;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        Content = _image;
        Closed += (_, _) => { _handle = 0; _image.Source = null; _layer = null; };
    }

    private void Prepare()
    {
        _handle = new WindowInteropHelper(this).EnsureHandle();
        int flags = GetWindowLongW(_handle, GWL_EXSTYLE);
        SetWindowLongW(_handle, GWL_EXSTYLE,
            flags | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT);
        // Never show a second copy in captured frames, including during placement changes.
        if (!SetWindowDisplayAffinity(_handle, WDA_EXCLUDEFROMCAPTURE))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        uint none = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(_handle, DWMWA_BORDER_COLOR, ref none, sizeof(uint));
        HwndSource.FromHwnd(_handle)?.AddHook(OnMessage);
    }

    private nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int DisplayChanged = 0x7e, DpiChanged = 0x2e0;
        if (message is DisplayChanged or DpiChanged && !_refreshPending)
        {
            _refreshPending = true;
            Dispatcher.InvokeAsync(() => { _refreshPending = false; Reposition(); }, DispatcherPriority.Loaded);
        }
        return 0;
    }

    internal void Present(OverlayImage layer, BitmapSource image)
    {
        if (_handle == 0) Prepare();
        var last = _layer;
        _layer = layer;
        _image.Source = image;
        if (last == null || last.Placement != layer.Placement || last.Width != layer.Width ||
            last.Height != layer.Height || last.Corner != layer.Corner || last.Margin != layer.Margin)
            Reposition();
    }

    internal void Reposition()
    {
        if (_handle == 0 || _layer == null) return;
        try
        {
            var s = Services.Settings.Current;
            int index = MonitorLayout.Resolve(s.MonitorIndex, s.MonitorDeviceId);
            if (MonitorLayout.For(index) is not { } m) { Hide(); return; }
            var r = OverlayPlacement.Bounds(_layer, m.Width, m.Height, _layer.Placement);
            if (!IsVisible) Show();
            if (!SetWindowPos(_handle, HWND_TOPMOST, m.X + (int)Math.Round(r.X), m.Y + (int)Math.Round(r.Y),
                Math.Max(1, (int)Math.Round(r.Width)), Math.Max(1, (int)Math.Round(r.Height)), SWP_NOACTIVATE))
                Hide();
        }
        catch (Exception ex)
        {
            Hide();
            Core.Logging.Log.Warn("Plugins", ex.Message);
        }
    }
}
