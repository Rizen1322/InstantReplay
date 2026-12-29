namespace Aura.Core.Plugins;

/// <summary>Один потребитель в UI. При выходе он забирает и ещё не обработанные события.</summary>
internal sealed class PluginEvents<T>
{
    private readonly object _sync = new();
    private Queue<T> _queue = [];
    private bool _closed;
    private bool _paused;
    private bool _scheduled;

    internal void PauseDelivery()
    {
        lock (_sync) _paused = true;
    }

    internal void Publish(T message, Action scheduleDrain)
    {
        lock (_sync)
        {
            if (_closed) return;
            _queue.Enqueue(message);
            if (_paused || _scheduled) return;
            _scheduled = true;
        }
        try { scheduleDrain(); }
        catch
        {
            // Диспетчер не принял вызов. Сохраняем очередь до следующего события или выхода.
            lock (_sync) _scheduled = false;
            throw;
        }
    }

    internal void Drain(Action<T> dispatch, bool close = false)
    {
        Queue<T> batch;
        lock (_sync)
        {
            _scheduled = false;
            if (close) _closed = true;
            else if (_paused) return;
            if (_queue.Count == 0) return;
            batch = _queue;
            _queue = [];
        }
        // События из самого обработчика получат отдельный проход диспетчера.
        while (batch.TryDequeue(out var message)) dispatch(message);
    }
}
