using System.Threading.Channels;
using Aura.Core.Logging;

namespace Aura.Core.Tools;

/// <summary>
/// Не вызывает подписчика на стеке нативного кодека. WinRT может держать блокировку до
/// возврата из Progress, а синхронный Cancel из этого обработчика будет ждать сам себя.
/// Медленному подписчику достаточно последнего значения. Перед публикацией завершаем доставку.
/// </summary>
internal sealed class RenderProgress : IProgress<double>, IAsyncDisposable
{
    private readonly Channel<double> _updates = Channel.CreateBounded<double>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
        AllowSynchronousContinuations = false
    });
    private readonly Task _delivery;

    private RenderProgress(IProgress<double> target) => _delivery = DeliverAsync(target);

    public static RenderProgress? Create(IProgress<double>? target) => target is null ? null : new(target);

    public void Report(double value) => _updates.Writer.TryWrite(value);

    private async Task DeliverAsync(IProgress<double> target)
    {
        await foreach (double value in _updates.Reader.ReadAllAsync().ConfigureAwait(false))
            ReportSafely(target, value);
    }

    public static void ReportSafely(IProgress<double>? target, double value)
    {
        try { target?.Report(value); }
        catch (Exception ex) { Log.Warn("Editor", $"Обработчик прогресса экспорта: {ex.Message}"); }
    }

    public ValueTask DisposeAsync()
    {
        _updates.Writer.TryComplete();
        return new(_delivery);
    }
}
