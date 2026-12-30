using System.Security.Principal;
using Microsoft.Win32;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;
using Aura.Core.Settings;
using Aura.PluginSdk;

namespace Aura.Core.Plugins;

internal sealed class PluginEntry(string id, bool source = false)
{
    internal string Id => id;
    internal bool Removing { get; set; }
    internal bool Source => source;
    internal bool Building { get; set; }
    internal PluginPackage? Compiled { get; set; }
    internal byte[]? SourceBytes { get; set; }
    internal bool Remembered { get; set; }
    internal PluginSession? Session { get; set; }
    internal string? Error { get; set; }
    internal string Folder => Path.Combine(PluginHost.Root, id);
    public string Name => Session?.Name ?? (source ? Path.GetFileNameWithoutExtension(id) : id);
    public string Description => Session?.Description ?? (source
        ? id + (Building ? Loc.Text(" · Сборка…", " · Compiling…") : Compiled != null ? Loc.Text(" · Готов к включению", " · Ready to enable") : "")
        : $"{id}.dll");
}

// Обновление оверлея — самостоятельное изменение кадра, даже если WGC не прислал новый фон.
internal sealed record OverlaySnapshot(OverlayImage[] Layers, long LayoutChangedAt)
{
    internal long ChangedAt
    {
        get
        {
            long latest = LayoutChangedAt;
            foreach (var layer in Layers) latest = Math.Max(latest, layer.Buffer.ChangedAt);
            return latest;
        }
    }

    internal long TimestampFor(long capturedAt) => Math.Max(capturedAt, ChangedAt);
}

internal sealed partial class PluginHost : IDisposable
{
    internal const string DefaultFile = "Keyframe.cs";
    internal static string Root => Path.Combine(SettingsManager.Dir, "Plugins");
    internal List<PluginEntry> Entries { get; } = [];
    internal event Action? Changed;
    private volatile OverlaySnapshot _overlays = new([], long.MinValue);
    internal OverlaySnapshot Overlays => _overlays;
    private bool _disposed;

    // Профиль пользователя доступен для записи обычным программам, а Aura повышена.
    // Доверие конкретным байтам сохраняем отдельно от настроек, только по действию в UI.
    private static string TrustKey
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            string key = @"SOFTWARE\Aura\PluginTrust\" + (user.User?.Value ?? throw new InvalidOperationException());
            // Тестовая копия с другой папкой данных не использует и не удаляет доверие основного профиля.
            string profile = Path.GetFullPath(SettingsManager.Dir);
            if (profile.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Aura"),
                StringComparison.OrdinalIgnoreCase)) return key;
            return key + "\\" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(profile.ToUpperInvariant())));
        }
    }

    internal void Discover()
    {
        Directory.CreateDirectory(Root);
        Entries.RemoveAll(p => !p.Removing && !p.Source && p.Session == null && !Directory.Exists(p.Folder));
        foreach (var dir in Directory.EnumerateDirectories(Root).Order(StringComparer.OrdinalIgnoreCase))
        {
            string id = Path.GetFileName(dir);
            if (!PluginPackage.ValidId(id) || !File.Exists(Path.Combine(dir, id + ".dll")) ||
                Entries.Any(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) continue;
            Entries.Add(new(id));
        }
    }

    internal void Initialize(bool safeMode)
    {
        try
        {
            Discover();
            if (!safeMode)
            {
                try { InstallKeyframe(); }
                catch (Exception ex) { Logging.Log.Warn("Plugins", ex.Message); }
            }
            WatchSources(safeMode);
            using var trusted = Registry.LocalMachine.OpenSubKey(TrustKey);
            if (trusted == null) return;
            foreach (var entry in Entries.Where(p => !p.Removing && !p.Source).ToArray())
            {
                if (trusted.GetValue(entry.Id) is not string hash) continue;
                entry.Remembered = true;
                if (safeMode) continue;
                try
                {
                    var package = new PluginPackage(entry.Folder);
                    if (package.Hash == hash) Enable(entry, package);
                    else entry.Error = Loc.Text("Сборка изменилась. Проверьте и включите её заново.", "The build changed. Review it and enable it again.");
                }
                catch (Exception ex) { Fail(entry, ex); }
            }
        }
        catch (Exception ex) { Logging.Log.Warn("Plugins", ex.Message); }
    }

    internal void Enable(PluginEntry entry, PluginPackage package, bool remember = false)
    {
        if (entry.Removing || entry.Session != null || _disposed) return;
        if (package.Id != entry.Id) throw new InvalidOperationException();
        entry.Error = null;
        var session = new PluginSession(entry.Id, RefreshLayers);
        try
        {
            session.Start(package);
            if (remember)
            {
                using var key = Registry.LocalMachine.CreateSubKey(TrustKey);
                key.SetValue(entry.Id, package.Hash);
                entry.Remembered = true;
            }
            entry.Session = session;
            RefreshLayers();
        }
        catch (Exception ex)
        {
            session.Dispose();
            Fail(entry, ex);
        }
    }

    internal void Disable(PluginEntry entry)
    {
        Stop(entry);
        using var trusted = Registry.LocalMachine.OpenSubKey(TrustKey);
        if (trusted?.GetValue(entry.Id) != null)
        {
            using var key = Registry.LocalMachine.OpenSubKey(TrustKey, writable: true);
            key?.DeleteValue(entry.Id, throwOnMissingValue: false);
        }
        entry.Remembered = false;
        entry.Error = null;
    }

    // Маркер предотвращает повторную установку после удаления. Доверие проверяет ScanSourcesAsync.
    internal static void InstallKeyframe(bool restore = false)
    {
        string data = Path.Combine(SettingsManager.Dir, "PluginData", DefaultFile);
        string marker = Path.Combine(data, ".installed");
        string target = Path.Combine(Root, DefaultFile);
        string template = Path.Combine(AppContext.BaseDirectory, "PluginTemplate", DefaultFile);
        bool installed = File.Exists(marker);
        if (!restore && installed && !File.Exists(target)) return;
        Directory.CreateDirectory(Root);
        if ((File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0) return;
        if (File.Exists(target))
            UpgradeKeyframe(target, template, LegacyKeyframeHashes);
        else if (!installed || restore)
            File.Copy(template, target, overwrite: false);
        if (installed) return;
        Directory.CreateDirectory(data);
        File.Open(marker, FileMode.CreateNew, FileAccess.Write).Dispose();
    }

    internal async Task RemoveAsync(PluginEntry entry)
    {
        if (_disposed || entry.Removing || !Entries.Contains(entry)) return;
        string path = Path.GetFullPath(entry.Folder);
        if (!string.Equals(Path.GetDirectoryName(path), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path) != entry.Id ||
            (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            (entry.Source ? !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)
                          : !PluginPackage.ValidId(entry.Id) || !File.Exists(Path.Combine(path, entry.Id + ".dll"))))
            throw new IOException(Loc.Text("Путь плагина изменился. Обновите список.", "Plugin path changed. Refresh the list."));

        entry.Removing = true;
        try
        {
            if (entry.Source) _scan?.Cancel();
            Disable(entry);
            Changed?.Invoke();
            IStorageItem item = entry.Source ? await StorageFile.GetFileFromPathAsync(path)
                                             : await StorageFolder.GetFolderFromPathAsync(path);
            await item.DeleteAsync(StorageDeleteOption.Default);
            Entries.Remove(entry);
        }
        finally
        {
            entry.Removing = false;
            if (!_disposed)
            {
                Changed?.Invoke();
                if (entry.Source) _ = ScanSourcesAsync();
            }
        }
    }

    private void Stop(PluginEntry entry)
    {
        var session = entry.Session;
        entry.Session = null;
        RefreshLayers();
        session?.Dispose();
    }

    private void RefreshLayers()
    {
        var next = Entries.Select(p => p.Session?.Layer).OfType<OverlayImage>().ToArray();
        if (next.AsSpan().SequenceEqual(_overlays.Layers)) return;
        long ticks = (long)(System.Diagnostics.Stopwatch.GetTimestamp() *
            (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
        _overlays = new(next, ticks);
    }

    private void Fail(PluginEntry entry, Exception ex)
    {
        Stop(entry);
        entry.Error = ex.GetBaseException().Message;
        Logging.Log.Error("Plugins", $"[{entry.Id}] {ex}");
        Changed?.Invoke();
    }

    internal void Invoke(PluginEntry entry, PluginSession session, Action action)
    {
        if (entry.Session != session || _disposed) return;
        try { action(); }
        catch (Exception ex) { Fail(entry, ex); }
    }

    private readonly PluginEvents<AuraEvent> _events = new();
    private bool _stopping;

    internal void BeginShutdown()
    {
        if (_stopping) return;
        _stopping = true;
        _events.PauseDelivery();
        StopWatching();
    }

    internal void Publish(AuraEvent message) =>
        _events.Publish(message, () => Services.Ui.Enqueue(() => _events.Drain(Dispatch)));

    private void Dispatch(AuraEvent message)
    {
        try
        {
            foreach (var entry in Entries.ToArray())
                if (entry.Session is { } session) Invoke(entry, session, () => session.Dispatch(message));
            if (message is { Kind: EventKind.SettingsChanged, Detail: "language" }) Changed?.Invoke();
        }
        catch (Exception ex) { Logging.Log.Error("Plugins", $"Событие {message.Kind}: {ex}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        BeginShutdown();
        _events.Drain(Dispatch, close: true);
        _disposed = true;
        foreach (var entry in Entries.ToArray()) Stop(entry);
    }
}
