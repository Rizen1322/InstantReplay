using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aura.Core.Capture;
using Aura.Core.Logging;
using Aura.Core.Plugins;
using Aura.Core.Settings;
using static Aura.Core.Interop.NativeMethods;

namespace Aura.Views;

// Only the desktop copy lives here. The recorder always composites the original pixels.
internal sealed class PluginScreenWindow : Window
{
    private const int ClickThrough = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT;
    private readonly string _id;
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private nint _handle;
    private OverlayImage? _layer;
    private bool _refreshPending;

    internal bool UsesDwmFrame => !AllowsTransparency;

    private PluginScreenWindow(string id, bool dwmFrame)
    {
        _id = id;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = !dwmFrame;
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

    // Windows 10 can reject WPF's UpdateLayeredWindow surface with ERROR_NOT_ENOUGH_MEMORY.
    // Use a fresh, system-redirected HWND in that case. Never change the layering model
    // on a live WPF surface or show plugin pixels without capture exclusion.
    internal static PluginScreenWindow Create(string id, bool dwmFrame, Action<nint>? exclude = null)
    {
        while (true)
        {
            var window = new PluginScreenWindow(id, dwmFrame);
            try
            {
                window.Prepare();
                try { (exclude ?? ExcludeFromCapture)(window._handle); }
                catch (Win32Exception ex) when (!dwmFrame && ex.NativeErrorCode == 8)
                {
                    window.Close();
                    Log.Info("Plugins", $"[{id}] SetWindowDisplayAffinity Win32=8, Windows {Environment.OSVersion.Version}. Retrying with a DWM frame.");
                    dwmFrame = true;
                    continue;
                }
                window.VerifyWindow();
                if (dwmFrame) Log.Info("Plugins", $"[{id}] DWM frame, capture exclusion verified.");
                return window;
            }
            catch
            {
                window.Close();
                throw;
            }
        }
    }

    private static Win32Exception NativeError(string operation)
    {
        int error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{operation} Win32={error}. {new Win32Exception(error).Message}");
    }

    internal static void ExcludeFromCapture(nint hwnd)
    {
        if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
            throw NativeError(nameof(SetWindowDisplayAffinity));
    }

    private void VerifyWindow()
    {
        if ((GetWindowLongW(_handle, GWL_EXSTYLE) & ClickThrough) != ClickThrough)
            throw new InvalidOperationException("Window lost click-through styles.");
        if (!GetWindowDisplayAffinity(_handle, out uint affinity))
            throw NativeError(nameof(GetWindowDisplayAffinity));
        if (affinity != WDA_EXCLUDEFROMCAPTURE)
            throw new InvalidOperationException($"Unexpected display affinity 0x{affinity:x}.");
    }

    private void Prepare()
    {
        _handle = new WindowInteropHelper(this).EnsureHandle();
        var source = HwndSource.FromHwnd(_handle)!;
        source.AddHook(OnMessage);
        int flags = GetWindowLongW(_handle, GWL_EXSTYLE);
        if (flags == 0 && Marshal.GetLastPInvokeError() != 0) throw NativeError(nameof(GetWindowLongW));
        if (SetWindowLongW(_handle, GWL_EXSTYLE, flags | ClickThrough) == 0 && Marshal.GetLastPInvokeError() != 0)
            throw NativeError(nameof(SetWindowLongW));
        if (UsesDwmFrame)
        {
            if (!SetLayeredWindowAttributes(_handle, 0, byte.MaxValue, LWA_ALPHA))
                throw NativeError(nameof(SetLayeredWindowAttributes));
            source.CompositionTarget.BackgroundColor = Color.FromArgb(0, 0, 0, 0);
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            int hr = DwmExtendFrameIntoClientArea(_handle, in margins);
            if (hr < 0) throw new COMException($"DwmExtendFrameIntoClientArea HRESULT=0x{hr:x8}", hr);
        }
        uint none = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(_handle, DWMWA_BORDER_COLOR, ref none, sizeof(uint));
    }

    private unsafe nint OnMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        // HwndTarget recalculates WS_EX_LAYERED on resize from AllowsTransparency.
        // Preserve the system-managed layer so input keeps reaching other processes.
        if (message == WM_STYLECHANGING && wParam == GWL_EXSTYLE && lParam != 0 && UsesDwmFrame)
        {
            ((STYLESTRUCT*)lParam)->New |= ClickThrough;
            handled = true;
            return 0;
        }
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
        var last = _layer;
        _layer = layer;
        if (!IsVisible || last == null || last.Placement != layer.Placement || last.Width != layer.Width ||
            last.Height != layer.Height || last.Corner != layer.Corner || last.Margin != layer.Margin)
            Position();
        _image.Source = image;
    }

    internal void Reposition()
    {
        try { Position(); }
        catch (Exception ex)
        {
            Hide();
            Log.Warn("Plugins", $"[{_id}] Reposition. {ex.Message}");
        }
    }

    private void Position()
    {
        if (_handle == 0 || _layer == null) return;
        var s = Services.Settings.Current;
        int index = MonitorLayout.Resolve(s.MonitorIndex, s.MonitorDeviceId);
        if (MonitorLayout.For(index) is not { } m) { Hide(); return; }
        var r = OverlayPlacement.Bounds(_layer, m.Width, m.Height, _layer.Placement);
        if (!IsVisible)
        {
            VerifyWindow();
            Show();
        }
        if (!SetWindowPos(_handle, HWND_TOPMOST, m.X + (int)Math.Round(r.X), m.Y + (int)Math.Round(r.Y),
            Math.Max(1, (int)Math.Round(r.Width)), Math.Max(1, (int)Math.Round(r.Height)), SWP_NOACTIVATE))
            throw NativeError(nameof(SetWindowPos));
        VerifyWindow();
    }
}
