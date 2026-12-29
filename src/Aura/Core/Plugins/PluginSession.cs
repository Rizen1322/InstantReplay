using System.Runtime.InteropServices;
using System.Text.Json;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Aura.Core.Hotkeys;
using Aura.Core.Settings;
using Aura.PluginSdk;

namespace Aura.Core.Plugins;

internal sealed record OverlayImage(int Width, int Height, byte[] Pixels, Corner Corner, int Margin, OverlayPlacement? Placement = null);

internal sealed class PluginSession(string id, Action refreshLayers) : IAuraContext, IDisposable, INotifyPropertyChanged
{
    private readonly Action _refreshLayers = refreshLayers;
    private readonly CancellationTokenSource _stop = new();
    private PluginPackage.Loader? _loader;
    private IAuraPlugin? _plugin;
    internal string Id => id;
    internal string Name { get; private set; } = "";
    internal string Description { get; private set; } = "";
    internal FrameworkElement? Panel { get; private set; }
    internal List<(string Ru, string En, Action Run)> Commands { get; } = [];
    internal List<(string Ru, string En, Action<string> Run)> ClipCommands { get; } = [];
    internal OverlayImage? Layer { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    public BitmapSource? Preview { get; private set; }
    public bool CanPlace => Preview != null;
    private OverlayPlacement? _placement;
    private string PlacementFile => Path.Combine(DataDirectory, "aura-placement.json");
    private string ScreenFile => Path.Combine(DataDirectory, "aura-screen.enabled");
    private Views.PluginScreenWindow? _screen;
    private bool _onScreen, _editing, _previewVisible;
    public int ScreenMode => _onScreen ? 1 : 0;
    internal void SetScreenMode(bool show)
    {
        if (_stop.IsCancellationRequested || show == _onScreen) return;
        try
        {
            _onScreen = show;
            SyncScreen();
            if (_onScreen)
            {
                if (!File.Exists(ScreenFile)) File.Open(ScreenFile, FileMode.CreateNew, FileAccess.Write).Dispose();
            }
            else File.Delete(ScreenFile);
        }
        catch (Exception ex)
        {
            Log(ex.Message);
            Notify(Name, Loc.Text("Не удалось сохранить режим отображения.", "Could not save the display mode."));
        }
        finally { PropertyChanged?.Invoke(this, new(nameof(ScreenMode))); }
    }

    internal void SetEditing(bool editing)
    {
        _editing = editing;
        SyncScreen();
    }

    private void CloseScreen()
    {
        _screen?.Close();
        _screen = null;
    }

    private void SyncScreen()
    {
        if (_stop.IsCancellationRequested || !_onScreen || _editing || Layer == null || Preview == null)
        {
            CloseScreen();
            return;
        }
        try { (_screen ??= new()).Present(Layer, Preview); }
        catch (Exception ex)
        {
            CloseScreen();
            _onScreen = false;
            PropertyChanged?.Invoke(this, new(nameof(ScreenMode)));
            Log(ex.Message);
            Notify(id, Loc.Text("Windows не удалось вывести оверлей поверх игры. В видео он останется.",
                "Windows could not show the game overlay. It will still appear in videos."));
        }
    }

    internal void SavePlacement(OverlayPlacement? placement) => SavePlacements([(this, placement)]);

    // Keep recording the previous layout until every changed file has been written.
    internal static void SavePlacements(IEnumerable<(PluginSession Session, OverlayPlacement? Placement)> edits)
    {
        var changes = edits.Where(e => !e.Session._stop.IsCancellationRequested && e.Session._placement != e.Placement).ToArray();
        var written = new Stack<PluginSession>();
        try
        {
            foreach (var (session, placement) in changes)
            {
                session.WritePlacement(placement);
                written.Push(session);
            }
        }
        catch
        {
            foreach (var session in written)
            {
                try { session.WritePlacement(session._placement); }
                catch (Exception ex) { session.Log(ex.Message); }
            }
            throw;
        }
        foreach (var (session, placement) in changes)
        {
            session._placement = placement;
            if (session.Layer != null) session.Layer = session.Layer with { Placement = placement };
        }
        foreach (var update in changes.Select(e => e.Session._refreshLayers).Distinct()) update();
        foreach (var (session, _) in changes) session.SyncScreen();
    }

    private void WritePlacement(OverlayPlacement? placement)
    {
        string temp = PlacementFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(placement));
            File.Move(temp, PlacementFile, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public string DataDirectory { get; } = Path.Combine(SettingsManager.Dir, "PluginData", id);
    public CancellationToken Stopping => _stop.Token;
    public string Language => Loc.English ? "en" : "ru";
    public bool IsPreviewVisible
    {
        get => _previewVisible || _editing || _screen?.IsVisible == true;
        internal set => _previewVisible = value;
    }
    public bool IsCapturing => Services.Engine.IsRecordingToFile || Services.Engine.ReplayActive;
    public AuraStatus Status
    {
        get
        {
            var e = Services.Engine;
            var s = Services.Settings.Current;
            var (width, height) = e.OutputSize;
            var (game, mic) = e.AudioLevels;
            return new(e.State.ToString(), e.ReplayActive, e.IsRecordingToFile, e.RecordingElapsed,
                e.BufferedDuration, s.Fps, width, height, game, mic, s.SaveRootPath);
        }
    }

    internal void Start(PluginPackage package)
    {
        Directory.CreateDirectory(DataDirectory);
        _placement = OverlayPlacement.Read(PlacementFile);
        _onScreen = File.Exists(ScreenFile);
        _plugin = (_loader = new PluginPackage.Loader(package)).Create();
        _plugin.Start(this);
        Name = _plugin.Name;
        Description = _plugin.Description;
        Panel = _plugin.CreatePanel();
    }

    internal void Dispatch(AuraEvent message)
    {
        if (_plugin == null) return;
        if (message is { Kind: EventKind.SettingsChanged, Detail: "video" or "" })
            _screen?.Reposition();
        _plugin.OnEvent(message);
        if (message is { Kind: EventKind.SettingsChanged, Detail: "language" })
        {
            Name = _plugin.Name;
            Description = _plugin.Description;
        }
    }

    // RegisterHotKey доставляет только зарегистрированные комбинации в UI-поток.
    // Ни один обработчик плагина не попадает в хук клавиатуры или поток захвата.
    private readonly Dictionary<int, Action> _hotkeys = [];
    private static int _nextId = 0x6200;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    public bool TryAddHotkey(string combo, Action run)
    {
        if (_stop.IsCancellationRequested || !HotkeyParser.TryParse(combo, out var key) ||
            !(key.ctrl || key.alt || key.win) || HotkeyParser.IsMouseButton(key.vk) ||
            HotkeyConflicts.Bindings(Services.Settings.Current).Any(b =>
                HotkeyParser.TryParse(b.Combo, out var existing) && existing == key)) return false;
        uint mods = 0x4000u | (key.alt ? 1u : 0) | (key.ctrl ? 2u : 0) |
                    (key.shift ? 4u : 0) | (key.win ? 8u : 0);
        if (_nextId == 0xA000) _nextId = 0x6200;
        int number = _nextId++;
        if (!RegisterHotKey(0, number, mods, key.vk)) return false;
        if (_hotkeys.Count == 0) ComponentDispatcher.ThreadFilterMessage += Filter;
        _hotkeys.Add(number, run);
        return true;
    }

    private void Filter(ref MSG msg, ref bool handled)
    {
        if (handled || msg.message != 0x0312 || msg.hwnd != 0 ||
            !_hotkeys.TryGetValue((int)msg.wParam, out var action)) return;
        handled = true;
        Services.Ui.Enqueue(() =>
        {
            if (_stop.IsCancellationRequested || Services.Hotkeys.Suspended) return;
            try { action(); }
            catch (Exception ex) { Logging.Log.Error("Plugins", ex); }
        });
    }

    public void AddCommand(string title, Action run) => AddCommand(title, title, run);
    public void AddCommand(string ru, string en, Action run) => Commands.Add((ru, en, run));
    public void AddClipCommand(string title, Action<string> run) => AddClipCommand(title, title, run);
    public void AddClipCommand(string ru, string en, Action<string> run) => ClipCommands.Add((ru, en, run));
    public void Log(string message) => Logging.Log.Info("Plugins", $"[{id}] {message}");
    public void Notify(string title, string? detail = null) =>
        Services.Notifications.Show(Notifications.NotificationKind.Info, title, detail);
    public void SaveReplay(int? seconds = null) => Services.Engine.SaveReplay(seconds);
    public void ToggleReplay() => App.ToggleEngine();
    public void StartRecording() => App.SafeStartRecording();
    public void StopRecording() => App.SafeStopRecording();
    public Task ScreenshotAsync(bool region = false) => region ? App.TakeRegionScreenshotAsync() : App.TakeScreenshotAsync();
    public void Compress(string path) => Views.ClipCommands.CompressPath(path);
    public void SetMicrophone(bool enabled)
    {
        if (Services.Settings.Current.CaptureMicrophone != enabled)
            Services.Settings.Update(s => s.CaptureMicrophone = enabled, "audio");
    }
    public void SetVideo(int fps, int bitrateMbps)
    {
        if (fps is < AppSettings.MinFps or > AppSettings.MaxFps) throw new ArgumentOutOfRangeException(nameof(fps));
        if (bitrateMbps is < 4 or > 150) throw new ArgumentOutOfRangeException(nameof(bitrateMbps));
        var current = Services.Settings.Current;
        if (current.Fps == fps && current.BitrateMbps == bitrateMbps) return;
        Services.Settings.Update(s => { s.Fps = fps; s.BitrateMbps = bitrateMbps; }, "video");
    }

    public void SetOverlay(BitmapSource? image, Corner corner = Corner.BottomLeft, int margin = 24)
    {
        if (_stop.IsCancellationRequested) return;
        if (image == null) Layer = null;
        else
        {
            int w = image.PixelWidth, h = image.PixelHeight;
            if (w is <= 0 or > 4096 || h is <= 0 or > 4096 || w * h > 4_194_304)
                throw new ArgumentOutOfRangeException(nameof(image));
            if (image.Format != PixelFormats.Pbgra32)
                image = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
            byte[] pixels = new byte[w * h * 4];
            image.CopyPixels(pixels, w * 4, 0);
            Layer = new(w, h, pixels, corner, Math.Clamp(margin, 0, 4096), _placement);
        }
        bool previouslyVisible = CanPlace;
        Preview = image;
        _refreshLayers();
        SyncScreen();
        PropertyChanged?.Invoke(this, new(nameof(Preview)));
        if (previouslyVisible != CanPlace) PropertyChanged?.Invoke(this, new(nameof(CanPlace)));
    }

    public void Dispose()
    {
        CloseScreen();
        ComponentDispatcher.ThreadFilterMessage -= Filter;
        foreach (int number in _hotkeys.Keys) UnregisterHotKey(0, number);
        _hotkeys.Clear();
        try { _stop.Cancel(); }
        catch (Exception ex) { Log(ex.Message); }
        try { _plugin?.Dispose(); }
        catch (Exception ex) { Log(ex.Message); }
        _plugin = null;
        Panel = null;
        Layer = null;
        Preview = null;
        Commands.Clear();
        ClipCommands.Clear();
        _stop.Dispose();
        _loader?.Unload();
    }
}
