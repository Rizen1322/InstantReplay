using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;

namespace Aura.Core.SystemIntegration;

/// <summary>Установщик и оба способа удаления используют один протокол штатного выхода.</summary>
internal static class InstallShutdown
{
    public const string LegacyQuit = @"Global\Aura.Quit";
    public static string Request(int pid) => $@"Global\Aura.InstallQuit.{pid}";
    public static string Busy(int pid) => $@"Global\Aura.InstallBusy.{pid}";

    // У --quit код успеха означает, что владелец мьютекса действительно вышел.
    // Приложение удерживает его до завершения основного потока.
    public static bool ConfirmQuit(Mutex singleInstance, TimeSpan timeout)
    {
        try { if (!singleInstance.WaitOne(timeout)) return false; }
        catch (AbandonedMutexException) { /* прежний владелец завершился */ }
        singleInstance.ReleaseMutex();
        return true;
    }

    internal readonly record struct Instance(int Id, string Executable)
    {
        internal bool IsEncoder => Path.GetFileName(Executable)
            .Equals("Aura.EncoderHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    public static string? Close(IEnumerable<string> roots)
    {
        var clock = Stopwatch.StartNew();
        return WaitForExit(roots, Running, Signal, Refused, () => clock.Elapsed, () => Thread.Sleep(200));
    }

    public static void EnsureClosed(IEnumerable<string> roots)
    {
        var apps = ApplicationDirectories(roots);
        if (Running().Any(instance => IsTarget(apps, instance)))
            throw new IOException("Aura снова запущена. Завершите запись, выйдите из Aura и повторите.");
    }

    private static HashSet<string> ApplicationDirectories(IEnumerable<string> roots) =>
        roots.Select(root => Path.GetFullPath(Path.Combine(root, "app"))).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsTarget(HashSet<string> apps, Instance instance) =>
        apps.Contains(Path.GetDirectoryName(Path.GetFullPath(instance.Executable))!) &&
        Path.GetFileName(instance.Executable).ToLowerInvariant() is "aura.exe" or "instantreplay.exe" or "aura.encoderhost.exe";

    internal static string? WaitForExit(IEnumerable<string> roots, Func<Instance[]> running,
        Func<int?, bool> signal, Func<int, bool> refused, Func<TimeSpan> elapsed, Action wait)
    {
        var apps = ApplicationDirectories(roots);
        bool Target(Instance instance) => IsTarget(apps, instance);

        var requested = new HashSet<int>();
        string? closed = null;
        bool askedLegacy = false;
        while (true)
        {
            Instance[] all = running();
            Instance[] targets = all.Where(Target).ToArray();
            if (targets.Length == 0) return closed;
            if (targets.Any(p => requested.Contains(p.Id) && refused(p.Id)))
                throw new IOException("Aura ещё записывает или сохраняет файл. Завершите запись и повторите.");
            if (elapsed() >= TimeSpan.FromMinutes(3))
                throw new TimeoutException("Aura ещё не закрылась. Дождитесь сохранения файлов, выйдите из Aura и повторите.");

            // У отдельного процесса захвата то же имя Aura.exe. Сам он уйдёт
            // вместе с владельцем, поэтому не требуем от каждого PID слушателя.
            foreach (var target in targets)
                if (!target.IsEncoder && !requested.Contains(target.Id) && signal(target.Id))
                {
                    closed ??= target.Executable;
                    requested.Add(target.Id);
                }

            // Прежние версии слушали только общее событие. Оно допустимо, лишь
            // если нет другой копии программы за пределами выбранной установки.
            if (requested.Count == 0 && !askedLegacy && targets.Any(p => !p.IsEncoder) &&
                all.All(p => p.IsEncoder || Target(p)))
            {
                askedLegacy = signal(null);
                if (askedLegacy) closed ??= targets.First(p => !p.IsEncoder).Executable;
            }

            if (!askedLegacy && requested.Count == 0 && elapsed() >= TimeSpan.FromSeconds(5))
                throw new IOException("Не удалось запросить выход Aura. Выйдите из неё вручную и повторите.");
            wait();
        }
    }

    private static Instance[] Running()
    {
        var instances = new List<Instance>();
        foreach (string name in new[] { "Aura", "InstantReplay", "Aura.EncoderHost" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        string path = process.MainModule?.FileName ??
                            throw new IOException($"Не удалось определить путь {name}. Выйдите из Aura и повторите.");
                        instances.Add(new Instance(process.Id, path));
                    }
                    catch (Exception) when (process.HasExited) { }
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return instances.ToArray();
    }

    [SupportedOSPlatform("windows")]
    private static bool Signal(int? id)
    {
        if (!EventWaitHandle.TryOpenExisting(id is int pid ? Request(pid) : LegacyQuit, out var quit)) return false;
        using (quit)
        {
            if (id is int target && EventWaitHandle.TryOpenExisting(Busy(target), out var busy))
                using (busy) busy.Reset();
            return quit.Set();
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool Refused(int id)
    {
        if (!EventWaitHandle.TryOpenExisting(Busy(id), out var busy)) return false;
        using (busy) return busy.WaitOne(0);
    }
}
