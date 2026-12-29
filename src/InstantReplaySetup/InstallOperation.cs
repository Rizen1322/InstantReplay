using System.IO;
using System.Threading;

namespace InstantReplaySetup;

/// <summary>Переход к замене файлов и запрос закрытия взаимно исключают друг друга.</summary>
internal sealed class InstallOperation
{
    private readonly object _sync = new();
    private bool _critical;
    internal bool CloseRequested { get; private set; }
    internal bool Committed { get; private set; }
    internal string? PreviousExecutable { get; private set; }

    internal bool RequestClose()
    {
        lock (_sync)
        {
            CloseRequested = true;
            return !_critical;
        }
    }

    internal void CheckCancellation()
    {
        lock (_sync)
            if (CloseRequested && !_critical) throw new OperationCanceledException();
    }

    internal void BeginCommit()
    {
        lock (_sync)
        {
            CheckCancellation();
            _critical = true;
        }
    }

    internal void RememberClosed(string? executable) => PreviousExecutable = executable;

    internal void Complete()
    {
        Committed = true;
        PreviousExecutable = null;
    }

    // Установка и оба варианта удаления должны захватывать тот же мьютекс.
    // Удерживается одним синхронным рабочим потоком, без await между Wait и Dispose.
    internal static IDisposable AcquireExclusive()
    {
        var mutex = new Mutex(false, @"Global\Aura.Installation");
        try
        {
            try
            {
                if (!mutex.WaitOne(0)) throw new IOException("Другая установка или удаление Aura ещё выполняется.");
            }
            catch (AbandonedMutexException) { /* прежний установщик завершился аварийно */ }
            return new Lease(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    private sealed class Lease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
