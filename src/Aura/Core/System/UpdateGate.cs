namespace Aura.Core.SystemIntegration;

/// <summary>
/// Во время скачивания запись разрешена. Только перед запуском установщика
/// занимаем очередь команд движка и закрываем вход новым сохранениям.
/// </summary>
internal sealed class UpdateGate(SemaphoreSlim commands, Func<bool> pendingWrites)
{
    private readonly object _sync = new();
    private bool _installing;
    private int _writes;
    private TaskCompletionSource? _drain;

    public bool Closing { get { lock (_sync) return _drain is not null; } }

    public async Task DrainForShutdownAsync()
    {
        Task drained;
        bool waitForCommands;
        lock (_sync)
        {
            waitForCommands = _drain is null && !_installing;
            _drain ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_writes == 0) _drain.TrySetResult();
            drained = _drain.Task;
        }
        if (waitForCommands) await commands.WaitAsync().ConfigureAwait(false);
        await drained.ConfigureAwait(false);
    }

    public bool CanInstall
    {
        get
        {
            lock (_sync)
                return _drain is null && !_installing && commands.CurrentCount != 0 && _writes == 0 && !pendingWrites();
        }
    }

    public IDisposable? TryBeginWrite()
    {
        lock (_sync)
        {
            if (_installing || _drain is not null) return null;
            _writes++;
            return new Write(this);
        }
    }

    private sealed class Write(UpdateGate owner) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_released) return;
                _released = true;
                if (--owner._writes == 0) owner._drain?.TrySetResult();
            }
        }
    }

    public async Task<bool> TryLaunchAsync(Func<Task> launch)
    {
        if (!TryEnter(exitRequest: false)) return false;
        try { await launch(); }
        finally
        {
            lock (_sync)
            {
                _installing = false;
                commands.Release();
            }
        }
        return true;
    }

    // Успешный запрос открывает штатный выход в том же потоке UI.
    // Установщик мог быть запущен как отсюда, так и снаружи.
    public bool TryPrepareExit() => TryEnter(exitRequest: true);

    private bool TryEnter(bool exitRequest)
    {
        lock (_sync)
        {
            if (_drain is not null) return exitRequest;
            if (_installing) return exitRequest && _writes == 0 && !pendingWrites();
            if (_writes != 0 || !commands.Wait(0)) return false;
            try
            {
                if (pendingWrites()) return false;
                _installing = true;
                return true;
            }
            finally { if (!_installing) commands.Release(); }
        }
    }
}
