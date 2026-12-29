using Aura.Core.Tools;
using Xunit;

namespace InstantReplay.Tests;

public sealed class RenderProgressTests
{
    private sealed class Sink(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    [Fact]
    public async Task Native_callback_returns_before_observer_finishes_and_only_latest_update_is_queued()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var received = new List<double>();
        bool timedOut = false;
        var progress = RenderProgress.Create(new Sink(value =>
        {
            received.Add(value);
            first.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) timedOut = true;
        }))!;
        try
        {
            progress.Report(.1);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 11; i < 100; i++) progress.Report(i / 100.0);
        }
        finally
        {
            release.Set();
            await progress.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        progress.Report(1);
        Assert.False(timedOut);
        Assert.Equal([.1, .99], received);
    }

    [Fact]
    public async Task Broken_progress_handler_cannot_turn_a_published_export_into_failure()
    {
        var sink = new Sink(_ => throw new InvalidOperationException("test view"));
        await using (var progress = RenderProgress.Create(sink)) progress!.Report(.4);
        RenderProgress.ReportSafely(sink, 1);
        Assert.Null(RenderProgress.Create(null));
    }
}
