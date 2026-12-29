using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura;
using Aura.Core.Capture;
using Aura.Core.Notifications;
using Aura.Core.Plugins;
using Aura.Views;
using static Aura.Core.Interop.NativeMethods;

internal static partial class Program
{
    [DllImport("user32.dll")]
    private static extern bool GetLayeredWindowAttributes(nint hwnd, out uint key, out byte alpha, out uint flags);

    // Interactive Windows session, no screen capture, plugin code, global hotkeys or input polling.
    private static void TestDisplayAffinity()
    {
        LoadTheme();
        Console.WriteLine($"Windows {Environment.OSVersion.Version}");
        Services.Settings.Current.MonitorIndex = 0;
        Services.Settings.Current.MonitorDeviceId = "";
        var m = MonitorLayout.For(0) ?? throw new Exception("No monitor");
        var pixels = new byte[12 * 6 * 4];
        for (int row = 0; row < 6; row++)
            for (int x = 6; x < 12; x++)
            {
                int offset = (row * 12 + x) * 4;
                pixels[offset + 1] = pixels[offset + 3] = 32;
            }
        var image = BitmapSource.Create(12, 6, 96, 96, PixelFormats.Pbgra32, null, pixels, 48);
        image.Freeze();
        using var session = new PluginSession("ScreenCheck.cs", () => { });
        Directory.CreateDirectory(session.DataDirectory);
        session.SetOverlay(image);
        var original = session.Layer!;
        static PluginScreenWindow? Screen() =>
            Application.Current.Windows.OfType<PluginScreenWindow>().SingleOrDefault();

        foreach (var (error, attempts) in new[] { (5, 1), (8, 2) })
        {
            int calls = 0;
            try
            {
                PluginScreenWindow.Create(session.Id, false, _ => { calls++; throw new Win32Exception(error); });
                throw new Exception("An unprotected window survived");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == error) { }
            Check(calls == attempts && Screen() == null, $"Bad cleanup for Win32={error}");
        }
        try
        {
            PluginScreenWindow.Create(session.Id, true, _ => { });
            throw new Exception("Missing affinity was accepted");
        }
        catch (InvalidOperationException) { }
        Check(Screen() == null, "Window without affinity left alive");
        Console.WriteLine("OK: refused exclusion, wrong affinity, no leaked window");

        int retries = 0;
        var window = PluginScreenWindow.Create(session.Id, false, hwnd =>
        {
            Check(Screen()?.IsVisible == false, "Window shown before exclusion");
            if (retries++ == 0) throw new Win32Exception(8);
            PluginScreenWindow.ExcludeFromCapture(hwnd);
        });
        try
        {
            Check(window.UsesDwmFrame && retries == 2, "Missing DWM retry");
            foreach (var scale in new[] { 1, 2.5, 0.75, 1.5 })
            {
                var layer = original with { Placement = new OverlayPlacement(0.7, 0.4, scale) };
                window.Present(layer, image);
                PumpUntil(() => window.IsLoaded);
                window.Reposition();
                var hwnd = new WindowInteropHelper(window).Handle;
                var r = OverlayPlacement.Bounds(layer, m.Width, m.Height, layer.Placement);
                Check(GetWindowRectRaw(hwnd, out var b) &&
                    Math.Abs(b.Left - m.X - r.X) < 1 && Math.Abs(b.Top - m.Y - r.Y) < 1 &&
                    Math.Abs(b.Right - b.Left - r.Width) < 1 && Math.Abs(b.Bottom - b.Top - r.Height) < 1,
                    "Wrong physical bounds after scale change");
                const int required = WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
                Check((GetWindowLongW(hwnd, GWL_EXSTYLE) & required) == required, "Screen window became interactive");
                Check(GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags) &&
                    alpha == 255 && flags == LWA_ALPHA, "System-managed layer lost its attributes");
                Check(GetWindowDisplayAffinity(hwnd, out uint mask) && mask == WDA_EXCLUDEFROMCAPTURE, "Exclusion lost");
                Check(GetForegroundWindow() != hwnd, "Overlay took focus");
                Check(HwndSource.FromHwnd(hwnd)!.CompositionTarget.BackgroundColor.A == 0, "Opaque DWM background");
                Check(((System.Windows.Controls.Image)window.Content).Source == image, "Wrong bitmap");
                window.Hide();
                window.Present(layer, image);
                Check(window.IsVisible && GetWindowDisplayAffinity(hwnd, out mask) && mask == WDA_EXCLUDEFROMCAPTURE,
                    "Showing the same pixels again failed to restore a protected window");
            }
            using var lease = original.Buffer.ReadLatest();
            Check(lease.Pixels.AsSpan().SequenceEqual(pixels), "Screen mode changed original alpha or colors");
        }
        finally { window.Close(); }
        Console.WriteLine("OK: Win32=8, DWM, four sizes, click-through flags, no activation, exclusion 0x11");

        var choice = ScreenModeChoice(session);
        var file = Path.Combine(session.DataDirectory, "aura-screen.enabled");
        Check(choice.SelectedIndex == 0 && !File.Exists(file) && Screen() == null, "Video only must be the default");
        choice.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
        Check(session.ScreenMode == 1 && File.Exists(file), "The picker did not enable screen mode");
        Check(Screen()?.IsVisible == true && session.IsPreviewVisible && session.Layer == original, "Session lost a layer");
        Console.WriteLine($"Selected by Windows: {(Screen()!.UsesDwmFrame ? "DWM" : "WPF")}");
        for (int i = 0; i < 10; i++)
        {
            session.SetEditing(true);
            Check(Screen() == null, "Desktop copy left while editing");
            session.SetEditing(false);
            Check(Screen()?.IsVisible == true, "No display after editing");
        }
        session.SetOverlay(null);
        Check(Screen() == null, "Layer removal left a window");
        session.SetOverlay(image);
        Check(Screen()?.IsVisible == true, "Layer restoration lost a window");
        CheckDisconnectedMonitor(session, choice, file);
        choice.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
        Check(Screen() == null && session.Layer != null && !File.Exists(file), "Mode switch lost video or left a flag");
        Console.WriteLine("OK: video retains original pixels, 10 edit cycles, remove/restore, video only");
    }

    private static ComboBox ScreenModeChoice(PluginSession session)
    {
        var entry = new PluginEntry(session.Id, source: true) { Session = session };
        Services.Plugins.Entries.Add(entry);
        try
        {
            var page = new PluginsPage();
            page.OnLanguageChanged();
            page.Measure(new Size(820, 900));
            page.Arrange(new Rect(0, 0, 820, 900));
            page.UpdateLayout();
            return Descendants<ComboBox>(page).Single(b => b.Name == "ScreenModeChoice");
        }
        finally { Services.Plugins.Entries.Remove(entry); }
    }

    private static void CheckDisconnectedMonitor(PluginSession session, ComboBox choice, string file)
    {
        var ui = new UiDispatcher(Application.Current.Dispatcher);
        var notifications = new NotificationService(Services.Settings, ui) { Muted = true };
        typeof(Services).GetProperty(nameof(Services.Notifications))!.SetValue(null, notifications);
        session.SetEditing(true);
        Services.Settings.Current.MonitorDeviceId = "synthetic-unplugged-display";
        session.SetEditing(false);
        Check(!Application.Current.Windows.OfType<PluginScreenWindow>().Any(), "Invalid monitor left a desktop copy");
        Check(choice.SelectedIndex == 0 && session.ScreenMode == 0 && session.Layer != null && File.Exists(file),
            "Transient display failure lost the video, the saved preference or the current UI state");
        Services.Settings.Current.MonitorDeviceId = "";
        choice.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
        Check(session.ScreenMode == 1 && Application.Current.Windows.OfType<PluginScreenWindow>().Single().IsVisible,
            "Failed to recover the display from the actual picker");
        Console.WriteLine("OK: screen mode picker, disconnected monitor, saved preference and successful retry");
    }
}
