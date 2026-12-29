using Aura.Core.Capture;
using Aura.Core.Plugins;
using Aura.Core.SystemIntegration;
using Xunit;

namespace InstantReplay.Tests;

public sealed class DesktopLifetimeTests
{
    [Fact]
    public async Task Exit_waits_for_encoding_and_rejects_another_save()
    {
        var root = Directory.CreateTempSubdirectory("aura-pending-shots-");
        try
        {
            using var commands = new SemaphoreSlim(1, 1);
            var gate = new UpdateGate(commands, () => false);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<string> Save()
            {
                using var token = gate.TryBeginWrite();
                return await ScreenshotFiles.SaveAsync(root.FullName, async output =>
                {
                    output.WriteByte(6);
                    await release.Task;
                    output.WriteByte(8);
                });
            }
            var image = Save();
            var exit = gate.DrainForShutdownAsync();
            Assert.False(exit.IsCompleted);
            Assert.Null(gate.TryBeginWrite());
            Assert.Empty(root.GetFiles("*.png"));
            release.SetResult();
            await exit.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new byte[] { 6, 8 }, File.ReadAllBytes(await image));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Screenshot_scratch_has_a_short_expiry_and_does_not_keep_4k_buffers()
    {
        var scratch = new ScreenshotScratch();
        byte[] small = [1, 2, 3];
        scratch.Return(small, 1000);
        Assert.Same(small, scratch.Take(2000));
        Assert.Null(scratch.Take(2001));
        scratch.Return(small, 5000);
        Assert.Null(scratch.Take(11000));
        scratch.Return(new byte[3840 * 2160 * 4], 15000);
        Assert.Null(scratch.Take(15001));
        GC.KeepAlive(small);
    }

    [Fact]
    public void Failed_dispatcher_post_keeps_events_and_the_next_post_retries_once()
    {
        var events = new PluginEvents<string>();
        var journal = new List<string>();
        int scheduled = 0;
        Assert.Throws<InvalidOperationException>(() => events.Publish("first", () => throw new InvalidOperationException()));
        events.Publish("second", () => scheduled++);
        events.Publish("third", () => scheduled++);
        Assert.Equal(1, scheduled);
        events.Drain(journal.Add);
        events.Drain(journal.Add, close: true);
        Assert.Equal(["first", "second", "third"], journal);
    }

    [Fact]
    public void Failing_observer_does_not_skip_other_subscribers_or_undo_a_save()
    {
        var journal = new List<string>();
        Action<string> handlers = text => journal.Add("before " + text);
        handlers += _ => throw new InvalidOperationException("test observer");
        handlers += text => journal.Add("after " + text);
        Aura.Core.Observers.Notify("Test", handlers, send => send("saved"));
        Assert.Equal(["before saved", "after saved"], journal);
    }

    [Fact]
    public void Exit_delivers_the_final_recording_once_before_the_journal_is_closed()
    {
        var events = new PluginEvents<string>();
        List<string> journal = [];
        int scheduled = 0;
        events.Publish("replay", () => scheduled++);
        events.PauseDelivery();
        events.Drain(journal.Add);
        Assert.Empty(journal);
        events.Publish("final recording", () => scheduled++);
        events.Drain(journal.Add, close: true);
        events.Publish("too late", () => scheduled++);
        events.Drain(journal.Add);
        Assert.Equal(1, scheduled);
        Assert.Equal(new[] { "replay", "final recording" }, journal);
    }

    [Fact]
    public async Task Slow_shutdown_keeps_writers_alive_until_the_user_confirms()
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var intervals = new List<TimeSpan>();
        int warnings = 0, questions = 0;
        var coordinator = new ShutdownCoordinator();
        Task<bool> waiting = coordinator.WaitForWritersAsync(writing.Task, () => warnings++,
            _ => ++questions == 2, interval => { intervals.Add(interval); return Task.CompletedTask; });
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, questions);
        coordinator.RequestConfirmation();
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(writing.Task.IsCompleted);
        Assert.Equal(1, warnings);
        Assert.Equal(2, questions);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(25)], intervals);
    }

    [Fact]
    public async Task Pending_exports_and_queued_commands_delay_exit_without_repeating_the_dialog()
    {
        using var commands = new SemaphoreSlim(1, 1);
        await commands.WaitAsync();
        var gate = new UpdateGate(commands, () => false);
        using var render = gate.TryBeginWrite();
        using var screenshot = gate.TryBeginWrite();
        Assert.False(gate.CanInstall);
        var draining = gate.DrainForShutdownAsync();
        var coordinator = new ShutdownCoordinator();
        int questions = 0;
        var waiting = coordinator.WaitForWritersAsync(draining, () => { }, _ =>
        {
            questions++;
            return false;
        }, _ => Task.CompletedTask);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, questions);
        commands.Release();
        screenshot!.Dispose();
        Assert.Null(gate.TryBeginWrite());
        Assert.False(waiting.IsCompleted);
        render!.Dispose();
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        coordinator.RequestConfirmation();
        Assert.Equal(1, questions);
    }

    [Fact]
    public async Task Finishing_while_the_dialog_is_open_never_discards_a_completed_file()
    {
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(await new ShutdownCoordinator().WaitForWritersAsync(writing.Task, () => { },
            _ => writing.TrySetResult(), _ => Task.CompletedTask));
        Assert.True(await ShutdownCoordinator.FinishPluginsAsync(Task.CompletedTask, TimeSpan.Zero));
        var stalled = new TaskCompletionSource();
        Assert.False(await ShutdownCoordinator.FinishPluginsAsync(stalled.Task, TimeSpan.Zero));
    }

    [Fact]
    public void Overlay_reuses_two_buffers_while_protecting_a_third_held_by_the_compositor()
    {
        const int size = 511 * 274 * 4;
        var overlay = new OverlayPixels(size);
        overlay.Publish(p => p[0] = 77);
        using var old = overlay.ReadLatest();
        var used = new HashSet<byte[]>();
        for (int i = 1; i <= 100; ++i)
        {
            long version = overlay.Publish(p => { used.Add(p); p[0] = (byte)i; });
            using var active = overlay.ReadLatest();
            Assert.Equal(version, active.Version);
            Assert.Equal((byte)i, active.Pixels[0]);
            Assert.Equal(77, old.Pixels[0]);
            Assert.NotSame(old.Pixels, active.Pixels);
        }
        Assert.Equal(2, used.Count);
        Assert.Throws<IOException>(() => overlay.Publish(p => { p[0] = 0; throw new IOException("copy failed"); }));
        using var unchanged = overlay.ReadLatest();
        Assert.Equal(100, unchanged.Pixels[0]);
    }
}
