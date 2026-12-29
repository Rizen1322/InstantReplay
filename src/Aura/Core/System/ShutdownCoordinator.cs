namespace Aura.Core.SystemIntegration;

internal sealed class ShutdownCoordinator
{
    private TaskCompletionSource? _repeat;

    // После выбора «Подождать» вопрос повторяется только по команде «Выход» в трее.
    internal void RequestConfirmation() => Volatile.Read(ref _repeat)?.TrySetResult();

    /// <summary>Таймер разрешает спросить пользователя, но сам никогда не прерывает запись.</summary>
    internal async Task<bool> WaitForWritersAsync(Task writers, Action warn,
        Func<Task, bool> confirmExit, Func<TimeSpan, Task>? delay = null)
    {
        delay ??= Task.Delay;
        if (!writers.IsCompleted && await Task.WhenAny(writers, delay(TimeSpan.FromSeconds(5))) != writers)
        {
            warn();
            if (!writers.IsCompleted) await Task.WhenAny(writers, delay(TimeSpan.FromSeconds(25)));
            while (!writers.IsCompleted)
            {
                if (confirmExit(writers) && !writers.IsCompleted) return false;
                var repeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _repeat, repeat);
                try { await Task.WhenAny(writers, repeat.Task); }
                finally { Volatile.Write(ref _repeat, null); }
            }
        }
        await writers;
        return true;
    }

    // Синхронный обработчик плагина может заблокировать сам Dispatcher.
    // Проверяем срок из потока пула и только после завершения всех файлов.
    internal static async Task<bool> FinishPluginsAsync(Task plugins, TimeSpan budget)
    {
        if (await Task.WhenAny(plugins, Task.Delay(budget)).ConfigureAwait(false) != plugins)
            return plugins.IsCompletedSuccessfully;
        await plugins.ConfigureAwait(false);
        return true;
    }
}
