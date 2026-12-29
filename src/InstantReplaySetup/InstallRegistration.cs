using System.IO;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace InstantReplaySetup;

/// <summary>Откат каждого внешнего изменения в обратном порядке, включая неудавшуюся операцию.</summary>
internal sealed class InstallRegistration : IDisposable
{
    private readonly Stack<Action> _restore = new();

    internal void Change(Action apply, Action restore)
    {
        _restore.Push(restore);
        apply();
    }

    internal void Shortcut(string path, Action<string> create)
    {
        var old = new FileInfo(path);
        if (old.Exists && (old.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Ярлык ведёт через файловую ссылку: " + path);
        byte[]? content = old.Exists ? File.ReadAllBytes(path) : null;
        Change(() =>
        {
            create(path);
            if (!File.Exists(path)) throw new IOException("Не удалось создать ярлык: " + path);
        }, () =>
        {
            if (content is null) File.Delete(path);
            else File.WriteAllBytes(path, content);
        });
    }

    [SupportedOSPlatform("windows")]
    internal void RegistryValues(string keyPath, IReadOnlyDictionary<string, object> values)
    {
        using var prior = Registry.LocalMachine.OpenSubKey(keyPath);
        if (prior is null)
            _restore.Push(() =>
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key is { ValueCount: 0, SubKeyCount: 0 })
                    Registry.LocalMachine.DeleteSubKey(keyPath, throwOnMissingSubKey: false);
            });
        using var key = Registry.LocalMachine.CreateSubKey(keyPath);
        foreach (var (name, value) in values)
        {
            object? previous = prior?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var kind = previous is null ? RegistryValueKind.Unknown : prior!.GetValueKind(name);
            Change(() => key.SetValue(name, value), () =>
            {
                using var rollback = Registry.LocalMachine.CreateSubKey(keyPath);
                if (previous is null) rollback.DeleteValue(name, throwOnMissingValue: false);
                else rollback.SetValue(name, previous, kind);
            });
        }
    }

    internal void Complete() => _restore.Clear();

    public void Dispose()
    {
        List<Exception>? failures = null;
        while (_restore.TryPop(out var restore))
        {
            try { restore(); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures is not null)
            throw new AggregateException("Не удалось полностью восстановить регистрацию. Повторите установку Aura.", failures);
    }
}
