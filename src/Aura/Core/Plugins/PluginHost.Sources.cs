using System.Windows.Threading;
using Microsoft.Win32;
using Aura.Core.Settings;

namespace Aura.Core.Plugins;

internal sealed partial class PluginHost
{
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _delay;
    private CancellationTokenSource? _scan;
    private bool _safeMode;
    private readonly SemaphoreSlim _compiler = new(1);

    private void WatchSources(bool safeMode)
    {
        _safeMode = safeMode;
        if (safeMode) return;
        var ui = Dispatcher.CurrentDispatcher;
        _delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _delay.Tick += (_, _) => { _delay.Stop(); _ = ScanSourcesAsync(); };
        _watcher = new FileSystemWatcher(Root, "*.cs")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        _watcher.Created += Schedule;
        _watcher.Changed += Schedule;
        _watcher.Renamed += Schedule;
        _watcher.Deleted += Schedule;
        _watcher.Error += Schedule;
        _watcher.EnableRaisingEvents = true;
        _ = ScanSourcesAsync(compileInactive: false);

        void Schedule(object sender, EventArgs args) => ui.InvokeAsync(() =>
        {
            if (_disposed || _stopping) return;
            _delay.Stop();
            _delay.Start();
        });
    }

    private void StopWatching()
    {
        _watcher?.Dispose();
        _delay?.Stop();
        _scan?.Cancel();
        _scan?.Dispose();
    }

    // Explorer and some editors keep the new file locked until the copy completes.
    private static async Task<byte[]> ReadSourceAsync(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await Task.Run(() => PluginCompiler.Read(path), token); }
            catch (IOException ex) when (attempt < 4 && (ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(150 * (attempt + 1), token);
            }
        }
    }

    private static string? RememberedHash(string id)
    {
        using var trusted = Registry.LocalMachine.OpenSubKey(TrustKey);
        return trusted?.GetValue(id) as string;
    }

    internal async Task ScanSourcesAsync(bool compileInactive = true)
    {
        if (_disposed || _stopping) return;
        _scan?.Cancel();
        _scan?.Dispose();
        _scan = new();
        var token = _scan.Token;
        try
        {
            var names = Directory.EnumerateFiles(Root, "*.cs")
                .Where(f => !File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint))
                .Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var old in Entries.Where(p => p.Source && !p.Removing && !names.Contains(p.Id)).ToArray())
            {
                Entries.Remove(old);
                Stop(old);
                Changed?.Invoke();
            }
            foreach (var id in names.Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var entry = Entries.Find(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
                if (entry == null) Entries.Add(entry = new PluginEntry(id, source: true));
                if (!entry.Source || entry.Removing) continue;
                try
                {
                    if (!compileInactive)
                    {
                        // На старте Roslyn нужен только сохранённым активным
                        // расширениям. Сверка готовой сборки ниже остаётся обязательной.
                        if (RememberedHash(id) is null) continue;
                    }
                    byte[] source = await ReadSourceAsync(entry.Folder, token);
                    token.ThrowIfCancellationRequested();
                    if (entry.SourceBytes != null && source.AsSpan().SequenceEqual(entry.SourceBytes)) continue;
                    Stop(entry);
                    entry.SourceBytes = null;
                    entry.Compiled = null;
                    entry.Error = null;
                    entry.Building = true;
                    Changed?.Invoke();

                    await _compiler.WaitAsync(token);
                    PluginPackage package;
                    try { package = await Task.Run(() => PluginCompiler.Compile(id, source, token), token); }
                    finally { _compiler.Release(); }
                    token.ThrowIfCancellationRequested();
                    entry.SourceBytes = source;
                    entry.Compiled = package;
                    entry.Building = false;
                    string? hash = RememberedHash(id);
                    entry.Remembered = hash != null;
                    if (!_safeMode && hash == package.Hash) Enable(entry, package);
                    else if (hash != null && hash != package.Hash)
                        entry.Error = Loc.Text("Файл изменился. Проверьте код и включите новую версию.", "The file changed. Review the code and enable the new version.");
                    Changed?.Invoke();
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    entry.Building = false;
                    entry.Compiled = null;
                    entry.SourceBytes = null;
                    Fail(entry, ex);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Logging.Log.Warn("Plugins", ex.Message); }
    }
}
