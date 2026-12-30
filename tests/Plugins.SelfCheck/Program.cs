using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using Aura;
using Aura.Core.Capture;
using Aura.Core.Interop;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using Aura.Core.Plugins;
using Aura.Core.Settings;
using Aura.Core.Library;
using Aura.Core.Notifications;
using Aura.Core.Tools;
using Windows.Media.Editing;
using Windows.Storage;
using Aura.PluginSdk;
using Aura.Views;
using Vortice.Direct3D11;
using Vortice.DXGI;

internal static partial class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var temp = Directory.CreateTempSubdirectory("AuraPluginTest-");
        Environment.SetEnvironmentVariable("AURA_DATA_DIR", temp.FullName);
        if (SettingsManager.Dir != temp.FullName) throw new Exception("Test directory override failed");
        try
        {
            if (args is ["--keyframe-motion"])
            {
                LoadTheme();
                TestKeyframeInput(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PluginTemplate", "Keyframe.cs")), true);
                return;
            }
            if (args is ["--screen"])
            {
                TestDisplayAffinity();
                return;
            }
            if (args is ["--ci"])
            {
                TestHeadless();
                return;
            }
            TestSourceWatcher();
            TestPlugin();
            TestCompositor();
            TestVideoSettings();
            TestLanguageChoice();
            TestOverlayEditor();
            TestSharedEditor();
            TestScreenOverlay();
            TestExport();
        }
        finally { temp.Delete(true); }
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new Exception(reason);
    }

    // Never open a window, poll input, inspect installed plugins or capture a display on CI.
    private static void TestHeadless()
    {
        TestKeyframeUpgrade();
        LoadTheme();
        TestWinterTheme();
        TestPageActivity();
        TestSettingsRouting();
        TestDriverPage();
        TestHardwareCoalescing();
        TestProfileVideoValues();
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PluginTemplate", "Keyframe.cs"));
        _ = PluginCompiler.Compile("Keyframe.cs", source, default);
        TestKeyframeInput(source);
        var package = PluginCompiler.Compile("Overlay.cs", System.Text.Encoding.UTF8.GetBytes(Source), default);
        using var session = new PluginSession("Overlay.cs", () => { });
        session.Start(package);
        Check(session.Layer is not null, "Synthetic overlay was not created");
        var ink = new InkLayer();
        ink.Shapes.Add(new InkShape { Tool = InkTool.Blur, Start = new Point(1, 1), End = new Point(7, 7) });
        var frame = new RenderTargetBitmap(8, 8, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        int[] pixels = new int[64];
        for (int i = 0; i < 10; i++)
        {
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(i % 2 == 0 ? Brushes.White : Brushes.Blue, null, new Rect(0, 0, 8, 8));
                ink.DrawShapes(dc);
            }
            frame.Clear();
            frame.Render(visual);
            frame.CopyPixels(pixels, 32, 0);
            Check(pixels[0] == (i % 2 == 0 ? -1 : unchecked((int)0xff0000ff)), "Stale overlay pixels");
            Check(pixels[36] == unchecked((int)0xff000000), "Missing blur image exposed the original pixel");
            session.SetOverlay(frame);
        }
        TestDisappearingOverlay(session, package);
        TestFinalJournal();
        Console.WriteLine("PASS: Keyframe compilation, synthetic plugin, redraw, missing blur mask and final ClipLog entries");
    }

    private static void TestProfileVideoValues()
    {
        var page = new CapturePage();
        var resolutions = (ListBox)page.FindName("ResolutionSeg");
        var slider = (Slider)page.FindName("Bitrate");
        var cursor = (Aura.Controls.Switch)page.FindName("CursorSwitch");
        foreach (var (height, rate) in new[] { (900, 160), (4320, 200), (360, 1), (1080, 20) })
        {
            var profile = new AppSettings
            {
                VerticalResolution = height, BitrateMbps = rate, Fps = 97, ReplayLengthSeconds = 1800,
                BitDepth = VideoBitDepth.Ten, RecordCursor = true
            };
            page.LoadVideoValues(profile);
            Check(slider.Value == rate && ((ListBoxItem)resolutions.SelectedItem).Tag.ToString() == height.ToString(),
                "Controls did not display profile video values");
            Check(resolutions.Items.Count == (height == 1080 ? 4 : 5), "Stale custom resolution");
            cursor.IsChecked = false;
            page.CollectPending()(profile);
            Check(!profile.RecordCursor && profile.VerticalResolution == height && profile.BitrateMbps == rate &&
                  profile.Fps == 97 && profile.ReplayLengthSeconds == 1800 && !profile.ManualBitrate &&
                  profile.BitDepth == VideoBitDepth.Ten, "An unrelated cursor change modified the external profile");
        }
        Console.WriteLine("PASS: profile video settings, custom 900p and 160 Mbps, min/max and no stale entries");
    }

    private static void TestDisappearingOverlay(PluginSession first, PluginPackage package)
    {
        using var second = new PluginSession("Overlay2.cs", () => { });
        second.Start(package);
        var window = new OverlayEditorWindow([first, second], first);
        var root = (Grid)window.Content;
        var size = new Size(1280, 720);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var picker = (ComboBox)window.FindName("LayerPicker");
        var firstPreview = ((Canvas)window.FindName("Stage")).Children.OfType<Image>().First();
        var box = (Grid)window.FindName("Box");
        var zoom = (Slider)window.FindName("Zoom");
        var apply = (Button)window.FindName("ApplyLayout");
        first.SetOverlay(null);
        Check(firstPreview.Source is null && firstPreview.Visibility == Visibility.Collapsed &&
              picker.Items.Count == 1 && picker.SelectedIndex == 0 && zoom.IsEnabled, "Removed overlay still selectable");
        second.SetOverlay(null);
        Check(!zoom.IsEnabled && !apply.IsEnabled && box.Visibility == Visibility.Collapsed && picker.Items.Count == 0,
            "Can edit or commit an invisible overlay");
        window.Move(10, 10, 4);
        var replacement = new RenderTargetBitmap(180, 90, 96, 96, PixelFormats.Pbgra32);
        first.SetOverlay(replacement);
        Check(zoom.IsEnabled && apply.IsEnabled && ReferenceEquals(firstPreview.Source, replacement) &&
              picker.Items.Count == 1 && box.Visibility == Visibility.Visible && Math.Abs(box.Width - 2 * box.Height) < .001,
              "Replacement image did not restore the selection and bounds");
        first.SetOverlay(replacement);
        Check(picker.Items.Count == 1, "Duplicate picker item after refresh");
        window.Close();
        Console.WriteLine("PASS: overlay removal, empty editor and restoration with changed aspect ratio");
    }

    private static void TestFinalJournal()
    {
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PluginTemplate", "Plugin.cs"));
        var package = PluginCompiler.Compile("ClipLog.cs", source, default);
        var session = new PluginSession("ClipLog.cs", () => { });
        session.Start(package);
        string file = Path.Combine(session.DataDirectory, "clips.txt");
        using (var host = new PluginHost())
        {
            host.Entries.Add(new PluginEntry(session.Id, source: true) { Session = session });
            host.BeginShutdown();
            host.Publish(new(EventKind.RecordingSaved, "final.mp4"));
            host.Publish(new(EventKind.VideoExported, "export.mp4"));
            Check(!File.Exists(file), "Called a third-party plugin before all writers drained");
        }
        var journal = File.ReadAllLines(file);
        Check(journal.Length == 2 && journal[0].EndsWith("\tRecordingSaved\tfinal.mp4") &&
            journal[1].EndsWith("\tVideoExported\texport.mp4"), "Shutdown did not deliver the final writes exactly once");
    }

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var clock = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) => { if (done() || clock.Elapsed.TotalSeconds > 20) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Check(done(), "Source watcher timeout");
    }

    private const string Source = """
        using System.Windows;
        public sealed class SingleFile : IAuraPlugin
        {
            public string Name => "One file";
            public void Start(IAuraContext app)
            {
                app.SetOverlay(PluginUi.Badge("FPS", "165"));
                app.AddCommand("Test", () => {});
            }
            public FrameworkElement CreatePanel() => PluginUi.Card(PluginUi.Text("Ready"));
            public void Dispose() { }
        }
        """;

    private static void TestSourceWatcher()
    {
        using var host = new PluginHost();
        host.Initialize(false);
        Check(host.Entries.Single() is { Compiled: null, SourceBytes: null, Building: false },
            "An inactive plugin loaded source or started compilation at startup");
        _ = host.ScanSourcesAsync();
        PumpUntil(() => host.Entries.Any(e => e.Compiled != null || e.Error != null));
        var keyframe = host.Entries.Single();
        Check(keyframe.Id == PluginHost.DefaultFile && keyframe.Compiled != null && keyframe.Session == null,
            "Expected only Keyframe, installed without executing it");
        string template = File.ReadAllText(keyframe.Folder);
        string data = Path.Combine(SettingsManager.Dir, "PluginData", keyframe.Id, "preferences.txt");
        File.WriteAllText(data, "keep");
        Remove(host, keyframe);
        PluginHost.InstallKeyframe();
        Check(!File.Exists(keyframe.Folder) && File.ReadAllText(data) == "keep", "Default reinstalled itself or lost data");
        PluginHost.InstallKeyframe(restore: true);
        Check(File.ReadAllText(keyframe.Folder) == template, "Restore did not use bundled Keyframe");
        File.WriteAllText(keyframe.Folder, "// local edit");
        PluginHost.InstallKeyframe(restore: true);
        Check(File.ReadAllText(keyframe.Folder) == "// local edit", "Restore overwrote edited file");
        File.Delete(keyframe.Folder);
        var path = Path.Combine(PluginHost.Root, "Плагин 1.cs");
        File.WriteAllText(path, Source);
        PluginEntry? Find() => host.Entries.SingleOrDefault(p => p.Source);
        PumpUntil(() => Find() is { Compiled: not null } or { Error: not null });
        var entry = Find()!;
        Check(entry.Session == null, "Source executed before enable");
        var package = entry.Compiled ?? throw new Exception(entry.Error);
        var repeated = PluginCompiler.Compile(entry.Id, File.ReadAllBytes(path), default);
        Check(package.Hash == repeated.Hash, "Rebuilding the same source lost trust");
        host.Enable(entry, package);
        var session = entry.Session ?? throw new Exception(entry.Error);
        Check(session.CanPlace && session.Commands.Count == 1 && session.Panel != null, "Source did not start");
        var stopped = session.Stopping;
        File.WriteAllText(path, "public wrong");
        PumpUntil(() => entry.Error != null);
        Check(entry.Compiled == null && stopped.IsCancellationRequested && entry.Error!.Contains("CS"), "Bad edit still running");
        File.WriteAllText(path, Source.Replace("165", "120"));
        PumpUntil(() => entry.Compiled != null);
        Check(entry.Compiled!.Hash != package.Hash && entry.Session == null && entry.Error == null, "Edit did not reset approval");
        host.Enable(entry, entry.Compiled!);
        var live = entry.Session!;
        var stopping = live.Stopping;
        var before = host.Overlays;
        long still = before.ChangedAt - 1000;
        live.SavePlacement(new(0.25, 0.5, 1));
        var moved = host.Overlays;
        Check(moved.TimestampFor(still) > before.TimestampFor(still) && moved.Layers.Single().Placement?.X == 0.25,
            "No new frame when overlay moves over a still desktop");
        Remove(host, entry);
        Check(stopping.IsCancellationRequested && host.Overlays.Layers.Length == 0 &&
            host.Overlays.TimestampFor(still) > moved.TimestampFor(still), "Stale overlay on removal");
        File.WriteAllText(path, "public wrong");
        PumpUntil(() => Find()?.Error != null);
        File.Delete(path);
        PumpUntil(() => Find() == null);
        Console.WriteLine("OK: watched .cs create, build, consent, diagnostics, edit, delete, template");
    }

    private static void Remove(PluginHost host, PluginEntry entry)
    {
        Task deletion = host.RemoveAsync(entry);
        PumpUntil(() => deletion.IsCompleted);
        deletion.GetAwaiter().GetResult();
        Check(!Path.Exists(entry.Folder) && !host.Entries.Contains(entry), "Removal left a package or card");
    }

    private static void TestOverlayEditor()
    {
        var package = PluginCompiler.Compile("Overlay.cs", System.Text.Encoding.UTF8.GetBytes(Source), default);
        var layout = new OverlayPlacement(0.65, 0.32, 1.5);
        using (var first = new PluginSession("Overlay.cs", () => { }))
        {
            first.Start(package);
            first.SavePlacement(layout);
            first.SetOverlay(PluginUi.Badge("ПОВТОР", "00:02:14"));
            Check(first.Layer?.Placement == layout, "Rendering reset placement");
        }
        using var session = new PluginSession("Overlay.cs", () => { });
        session.Start(package);
        Check(session.Layer?.Placement == layout, "Lost placement between sessions");
        var small = OverlayPlacement.Bounds(session.Layer!, 1280, 720, layout);
        var big = OverlayPlacement.Bounds(session.Layer!, 2560, 1440, layout);
        Check(small.X * 2 == big.X && small.Height * 2 == big.Height, "Placement drift across resolutions");
        var window = new OverlayEditorWindow([session]);
        var root = (Grid)window.Content;
        var size = new Size(1280, 720);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var box = (Grid)window.FindName("Box");
        Check(Math.Abs(box.Width - small.Width) < 0.1, "Preview differs from recorded size");
        ((Button)window.FindName("Grow")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(box.Width > small.Width && session.Layer!.Placement == layout, "Edits committed before save");
        root.UpdateLayout();
        if (Environment.GetEnvironmentVariable("AURA_EDITOR_TEST_PNG") is { } file)
        {
            var bitmap = new RenderTargetBitmap(1280, 720, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(file);
            encoder.Save(stream);
        }
        window.Close();
        session.SavePlacement(null);
        Check(session.Layer!.Placement == null, "Reset failed");
        Check(PluginsPage.Prompt().Contains("PluginUi.Render"), "Missing design API in AI prompt");
        Console.WriteLine("OK: overlay placement, persistence, zoom, reset and prompt");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return item;
    }

    private static void TestSharedEditor()
    {
        byte[] source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PluginTemplate", "Keyframe.cs"));
        int updates = 0;
        Action refresh = () => updates++;
        PluginSession Start(string id, string options)
        {
            var session = new PluginSession(id, refresh);
            Directory.CreateDirectory(session.DataDirectory);
            File.WriteAllText(Path.Combine(session.DataDirectory, "keyframe.json"), options);
            session.Start(PluginCompiler.Compile(id, source, default));
            return session;
        }

        using var keyboard = Start("Keyboard.cs", """{"ShowMouse":false}""");
        using var mouse = Start("Mouse.cs", """{"ShowKeys":false}""");
        Check(keyboard.Name == mouse.Name && keyboard.Layer!.Width > mouse.Layer!.Width, "Expected two separate Keyframe overlays");
        var window = new OverlayEditorWindow([keyboard, mouse], keyboard);
        var root = (Grid)window.Content;
        var size = new Size(1280, 720);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var picker = (ComboBox)window.FindName("LayerPicker");
        var stage = (Canvas)window.FindName("Stage");
        var box = (Grid)window.FindName("Box");
        Check(picker.Items.Count == 2 && picker.SelectedIndex == 0 && stage.Children.OfType<Image>().Count() == 2,
            "Shared editor should show both overlays and select the requested card");
        window.Move(364, 310, 1.55);
        double right = Canvas.GetLeft(box) + box.Width;
        double bottom = Canvas.GetTop(box) + box.Height;
        picker.SelectedIndex = 1;
        double height = mouse.Layer!.Height * 2.4 * 720 / 1080;
        window.Move(right + 3, bottom - height - 2, 2.4, snap: true);
        Check(Math.Abs(Canvas.GetLeft(box) - right) < .01 && Math.Abs(Canvas.GetTop(box) + box.Height - bottom) < .01,
            "Mouse did not snap to the right and bottom edges of the keyboard");
        Check(mouse.Layer.Placement == null && keyboard.Layer!.Placement == null, "Draft leaked to the encoder");
        root.UpdateLayout();
        if (Environment.GetEnvironmentVariable("AURA_EDITOR_TEST_PNG") is { } file)
        {
            var bitmap = new RenderTargetBitmap(1280, 720, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.ChangeExtension(file, "shared.png"));
            encoder.Save(stream);
        }
        window.Close();
        Check(keyboard.Layer!.Placement == null && mouse.Layer.Placement == null, "Cancelling changed the layout");

        // Exercise the real WPF save handler without moving or capturing the user's desktop.
        var dialog = new OverlayEditorWindow([keyboard, mouse], mouse)
        {
            Width = 1280, Height = 720, Left = -30000, Top = -30000, ShowActivated = false, Topmost = false
        };
        dialog.Loaded += (_, _) =>
        {
            var selection = (ComboBox)dialog.FindName("LayerPicker");
            Check(selection.SelectedIndex == 1, "Mouse card was not preselected");
            dialog.Move(800, 230, 1.2);
            dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog)!,
                Environment.TickCount, Key.Tab) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            Check(selection.SelectedIndex == 0, "Tab did not cycle overlapping layers");
            dialog.Move(160, 220, 1.6);
            int before = updates;
            ((Button)dialog.FindName("ApplyLayout")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(updates == before + 1, "Recorder must receive the complete layout in one update");
        };
        Check(dialog.ShowDialog() == true, "Shared edit failed");
        var a = keyboard.Layer.Placement;
        var b = mouse.Layer.Placement;
        Check(a?.Scale == 1.6 && b?.Scale == 1.2 && a.X < b.X, "Saving overwrote another plugin's draft");
        string PathFor(PluginSession s) => Path.Combine(s.DataDirectory, "aura-placement.json");
        Check(OverlayPlacement.Read(PathFor(keyboard)) == a && OverlayPlacement.Read(PathFor(mouse)) == b,
            "Missing saved placements");
        using (File.Open(PathFor(mouse), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                PluginSession.SavePlacements([(keyboard, null), (mouse, null)]);
                throw new Exception("Saved through a locked placement file");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Check(OverlayPlacement.Read(PathFor(keyboard)) == a && keyboard.Layer.Placement == a && mouse.Layer.Placement == b,
            "Failed save should preserve the last good layout");
        Console.WriteLine("OK: split Keyframe, shared editor, selection, snapping, cancel, batch save and rollback");
    }

    private static void TestScreenOverlay()
    {
        var settings = Services.Settings.Current;
        settings.MonitorIndex = 0;
        settings.MonitorDeviceId = "";
        var monitor = MonitorLayout.For(0)!.Value;
        var host = Services.Plugins;
        var package = PluginCompiler.Compile("Display.cs", System.Text.Encoding.UTF8.GetBytes(Source), default);
        var entry = new PluginEntry("Display.cs", source: true) { Compiled = package };
        host.Entries.Add(entry);
        host.Enable(entry, package);
        var session = entry.Session!;
        var page = new PluginsPage();
        page.OnLanguageChanged();
        page.Measure(new Size(820, 900));
        page.Arrange(new Rect(0, 0, 820, 900));
        page.UpdateLayout();
        var mode = Descendants<ComboBox>(page).Single(b => b.Name == "ScreenModeChoice");
        PluginScreenWindow? Screen() => Application.Current.Windows.OfType<PluginScreenWindow>().SingleOrDefault();
        Check(mode.SelectedIndex == 0 && Screen() == null, "Video only must be the default");
        var before = host.Overlays;
        var foreground = NativeMethods.GetForegroundWindow();
        mode.SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
        PumpUntil(() => Screen()?.IsVisible == true);
        var hwnd = new WindowInteropHelper(Screen()!).Handle;
        int styles = NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE);
        const int required = NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW |
            NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOPMOST;
        Check((styles & required) == required && NativeMethods.GetForegroundWindow() == foreground, "Overlay captured focus or mouse");
        Check(NativeMethods.GetWindowDisplayAffinity(hwnd, out var affinity) && affinity == NativeMethods.WDA_EXCLUDEFROMCAPTURE,
            "Desktop overlay is not excluded from capture");
        Check(ReferenceEquals(before, host.Overlays) && session.IsPreviewVisible, "Screen mode affected recording");
        var placement = new OverlayPlacement(0.7, 0.4, 0.65);
        session.SavePlacement(placement);
        var r = OverlayPlacement.Bounds(session.Layer!, monitor.Width, monitor.Height, placement);
        Check(NativeMethods.GetWindowRectRaw(hwnd, out var bounds) &&
              Math.Abs(bounds.Right - bounds.Left - r.Width) < 1 && Math.Abs(bounds.Left - monitor.X - r.X) < 1 &&
              Math.Abs(bounds.Bottom - bounds.Top - r.Height) < 1 && Math.Abs(bounds.Top - monitor.Y - r.Y) < 1,
            "Screen window does not match the saved video placement");
        session.SetEditing(true);
        Check(Screen() == null, "Duplicate overlay in placement editor");
        session.SetEditing(false);
        Check(Screen()?.IsVisible == true, "Missing overlay after placement");
        session.SetOverlay(null);
        Check(Screen() == null && host.Overlays.Layers.Length == 0, "Clearing overlay left a copy");
        session.SetOverlay(PluginUi.Badge("FPS", "97"));
        Check(Screen()?.IsVisible == true, "Overlay did not resume");
        host.Disable(entry);
        Check(Screen() == null, "Disabling the plugin left a desktop window");
        host.Enable(entry, package);
        Check(entry.Session!.ScreenMode == 1 && Screen()?.IsVisible == true, "Screen mode not persisted");
        entry.Session.SetScreenMode(false);
        Check(Screen() == null && host.Overlays.Layers.Length == 1, "Video-only switch removed video layer");
        host.Disable(entry);
        host.Entries.Remove(entry);
        Console.WriteLine("OK: live mode picker, click-through and no focus, capture exclusion, exact bounds, edit, restore and stop");
    }

    private static void TestPlugin()
    {
        Check(!PluginPackage.ValidId("../escape") && !PluginPackage.ValidId("Aura.PluginSdk"), "Invalid id");
        var project = PluginsPage.CreateProject("Demo");
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = project, UseShellExecute = false };
        foreach (var arg in new[] { "publish", "Demo.csproj", "-c", "Release", "-o", @"..\..\Plugins\Demo", "-p:NuGetAudit=false" })
            start.ArgumentList.Add(arg);
        using var build = Process.Start(start)!;
        build.WaitForExit();
        Check(build.ExitCode == 0, "Generated project failed to build");
        using var host = new PluginHost();
        host.Initialize(safeMode: true);
        var entry = host.Entries.Single(p => p.Id == "Demo");
        Check(entry.Session == null, "Discovery started plugin");
        var package = new PluginPackage(entry.Folder);
        var dll = Path.Combine(entry.Folder, "Demo.dll");
        File.Copy(dll, Path.Combine(entry.Folder, "Other.dll"));
        Check(new PluginPackage(entry.Folder).Hash != package.Hash, "Dependency was not covered");
        File.WriteAllText(dll, "broken");
        host.Enable(entry, package);
        var session = entry.Session ?? throw new Exception(entry.Error);
        var token = session.Stopping;
        Check(!session.TryAddHotkey("W", () => { }), "Accepted a plain letter");
        Check(!session.TryAddHotkey("Alt+F10", () => { }), "Overrode a replay binding");
        Loc.Lang = AppLanguage.En;
        session.Dispatch(new(EventKind.SettingsChanged, Detail: "language"));
        Check(session.Name == "Clip log" && session.ClipCommands.Single().En == "Add to log", "English plugin");
        Loc.Lang = AppLanguage.Ru;
        session.Dispatch(new(EventKind.SettingsChanged, Detail: "language"));
        Check(session.Name == "Журнал клипов" && session.Commands.Single().Ru == "Где журнал?", "Russian plugin");
        session.Dispatch(new(EventKind.ReplaySaved, "first.mp4"));
        session.ClipCommands.Single().Run("second.mp4");
        var log = File.ReadAllText(Path.Combine(session.DataDirectory, "clips.txt"));
        Check(log.Contains("first.mp4") && log.Contains("second.mp4"), "Plugin commands/events did not run");
        host.Dispose();
        Check(token.IsCancellationRequested && entry.Session == null, "Session not closed");
        using var another = new PluginHost();
        another.Discover();
        var bad = another.Entries.Single(p => p.Id == "Demo");
        another.Enable(bad, new PluginPackage(bad.Folder));
        Check(bad.Session == null && bad.Error != null, "Broken plugin was not isolated");
        Remove(another, bad);
        Check(File.Exists(Path.Combine(project, "Demo.csproj")) && File.Exists(Path.Combine(session.DataDirectory, "clips.txt")),
            "Removing DLL deleted its project or data");
        Console.WriteLine("OK: removed active source, restored default, removed bad DLL, preserved settings");
        Console.WriteLine("OK: generated SDK project, loading, events, commands, shutdown, bad DLL");
    }

    private static void TestCompositor()
    {
        D3D11.D3D11CreateDevice(null, Vortice.Direct3D.DriverType.Warp,
            DeviceCreationFlags.BgraSupport, [Vortice.Direct3D.FeatureLevel.Level_11_0],
            out ID3D11Device device, out _, out ID3D11DeviceContext context).CheckError();
        using (device)
        using (context)
        using (var compositor = new PluginCompositor(device, context))
        using (var frame = device.CreateTexture2D(new Texture2DDescription
        {
            Width = 1920, Height = 1080, Format = Format.B8G8R8A8_UNorm,
            ArraySize = 1, MipLevels = 1, SampleDescription = new(1, 0), BindFlags = BindFlags.RenderTarget
        }))
        using (var target = device.CreateRenderTargetView(frame))
        {
            context.ClearRenderTargetView(target, new Vortice.Mathematics.Color4(0, 0, 1, 1));
            var layer = new OverlayImage(1, 1, [0, 0, 128, 128], Corner.BottomLeft, 12);
            var second = new OverlayImage(1, 1, [0, 255, 0, 255], Corner.TopRight, 12);
            var result = compositor.Composite(frame, [layer, second]);
            var pixels = ScreenshotService.ReadPixels(device, context, result).Bgra;
            int first = ((1080 - 13) * 1920 + 12) * 4;
            int last = (12 * 1920 + 1920 - 13) * 4;
            Check(pixels[first] == 127 && pixels[first + 2] == 128 && pixels[last + 1] == 255, "Wrong alpha or position");
            Check(compositor.Composite(frame, []) == frame, "Disabled overlay copied input");
            Check(ScreenshotService.ReadPixels(device, context, frame).Bgra[first] == 255, "Modified source");
            ScreenshotService.ReleaseStaging();
        }
        Console.WriteLine("OK: D3D11 WARP overlay composition, alpha, original frame");
    }

    private static void TestExport()
    {
        var item = Task.Run(async () =>
        {
            var composition = new MediaComposition();
            composition.Clips.Add(MediaClip.CreateFromColor(Windows.UI.Color.FromArgb(255, 25, 195, 125),
                TimeSpan.FromSeconds(3)));
            var folder = await StorageFolder.GetFolderFromPathAsync(SettingsManager.Dir);
            var file = await folder.CreateFileAsync("source.mp4");
            var result = await composition.RenderToFileAsync(file, Windows.Media.Editing.MediaTrimmingPreference.Precise,
                Windows.Media.MediaProperties.MediaEncodingProfile.CreateMp4(Windows.Media.MediaProperties.VideoEncodingQuality.Vga));
            Check(result == Windows.Media.Transcoding.TranscodeFailureReason.None, "MP4 fixture failed");
            var output = await VideoEditor.TrimLosslessAsync(file.Path, TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
            var clip = new ClipItem(output, SettingsManager.Dir);
            Check(clip.SizeBytes == new FileInfo(output).Length && clip.SizeBytes > 0, "Export size mismatch");
            await ClipThumbnails.LoadAsync(clip);
            return clip;
        }).GetAwaiter().GetResult();
        var toast = NotificationService.ExportContent(item.SizeText, false);
        Check(toast.Title == Loc.Text("Готово для отправки", "Ready to share") && toast.Subtitle == item.SizeText, "Wrong export toast");
        Check(item.Thumbnail != null, "Windows did not return MP4 thumbnail");
        Console.WriteLine($"OK: trimmed MP4, thumbnail, {toast.Title} / {toast.Subtitle}");
    }

    private static void TestLanguageChoice()
    {
        Loc.Lang = AppLanguage.System;
        var system = Loc.Lang;
        var settings = Services.Settings;
        settings.Current.SaveRootPath = settings.Current.ScreenshotFolder = SettingsManager.Dir;
        var page = new AppSettingsPage(() => 0, () => new DrawingImage());
        var oldContext = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            page.SetActive(true);
        }
        finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
        var combo = (ComboBox)page.FindName("LanguageChoice");
        void Apply(string group)
        {
            if (group != "language") return;
            Loc.Lang = settings.Current.Language;
            page.OnLanguageChanged();
        }
        settings.Changed += Apply;
        try
        {
            foreach (var choice in new[] { AppLanguage.En, AppLanguage.Ru, AppLanguage.System })
            {
                combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().Single(i => (string)i.Tag == choice.ToString());
                var persisted = new SettingsManager();
                persisted.Load();
                Check(persisted.Current.Language == choice, "Language preference not saved");
                bool english = (choice == AppLanguage.System ? system : choice) == AppLanguage.En;
                Check(page.Title == (english ? "App" : "Приложение"), "Title language");
                Check((string)((ComboBoxItem)combo.Items[0]).Content == (english ? "Use system language" : "Как в системе"), "Live XAML translation");
                Check(PluginsPage.Prompt().Contains(english ? "Plugin task" : "Задача плагина"), "Prompt language");
            }
        }
        finally { settings.Changed -= Apply; page.SetActive(false); }
        Console.WriteLine("OK: App language selector, live translation, prompt, persistence and system language");
    }

    private static void LoadTheme()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var resource in new[] { "Palette.Dark", "Icons", "Base", "Controls", "Clips" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/Aura;component/Theme/{resource}.xaml", UriKind.Relative) });
    }

    private static void TestVideoSettings()
    {
        LoadTheme();
        Services.Settings.Current.Fps = 165;
        var page = new CapturePage();
        page.SetActive(true);
        var text = (TextBox)page.FindName("CustomFps");
        Check(text.Text == "165", "Custom FPS lost");
        text.Text = "97";
        page.ApplyPending();
        Check(Services.Settings.Current.Fps == 97, "FPS not applied");
        ((ListBox)page.FindName("FpsSeg")).SelectedIndex = 1;
        Check(text.Text == "60", "Preset did not update custom field");
        var monitors = (ComboBox)page.FindName("Monitor");
        var monitor = new ComboBoxItem { Tag = new MonitorDescription(1, "Display", 1920, 1080, false) { RefreshHz = 360 } };
        monitors.Items.Add(monitor);
        monitors.SelectedItem = monitor;
        ((Button)page.FindName("MonitorFps")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(text.Text == "240", "Monitor button did not enforce engine limit");
        page.RevertPending();
        Check(text.Text == "97", "FPS revert failed");
        page.SetActive(false);
        Console.WriteLine("OK: custom FPS, apply, monitor selection and revert");
    }
}
