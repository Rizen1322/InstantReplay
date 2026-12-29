using Aura.Core.SystemIntegration;
using Xunit;
using Instance = Aura.Core.SystemIntegration.InstallShutdown.Instance;

namespace InstantReplay.Tests;

public sealed class UpdateGateTests
{
    [Fact]
    public async Task Recording_started_during_download_blocks_the_installer_and_external_quit()
    {
        using var commands = new SemaphoreSlim(1, 1);
        bool recording = false;
        var gate = new UpdateGate(commands, () => recording);
        Assert.True(gate.CanInstall);
        recording = true;
        Assert.False(gate.CanInstall);
        Assert.False(await gate.TryLaunchAsync(() => throw new Exception("should not start")));
        Assert.False(gate.TryPrepareExit());
        Assert.Equal(1, commands.CurrentCount);
        recording = false;
        Assert.True(gate.TryPrepareExit());
        Assert.False(commands.Wait(0));
        Assert.Null(gate.TryBeginWrite());
    }

    [Fact]
    public async Task Handoff_blocks_new_commands_and_writes_until_a_failed_installer_returns()
    {
        using var commands = new SemaphoreSlim(1, 1);
        var gate = new UpdateGate(commands, () => false);
        var installer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = gate.TryLaunchAsync(() => installer.Task);
        Assert.False(commands.Wait(0));
        Assert.False(gate.CanInstall);
        Assert.Null(gate.TryBeginWrite());
        Assert.False(await gate.TryLaunchAsync(() => Task.CompletedTask));
        installer.SetException(new IOException("installer failed after startup"));
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.True(gate.CanInstall);
        Assert.Equal(1, commands.CurrentCount);
        using var write = gate.TryBeginWrite();
        Assert.NotNull(write);
    }

    [Fact]
    public async Task Request_during_handoff_checks_writers_again_and_can_retry()
    {
        using var commands = new SemaphoreSlim(1, 1);
        bool pending = false;
        var gate = new UpdateGate(commands, () => pending);
        Assert.True(await gate.TryLaunchAsync(() =>
        {
            pending = true;
            Assert.False(gate.TryPrepareExit());
            pending = false;
            Assert.True(gate.TryPrepareExit());
            return Task.CompletedTask;
        }));
    }

    [Fact]
    public async Task An_inflight_command_or_screenshot_blocks_both_exit_paths()
    {
        using var commands = new SemaphoreSlim(1, 1);
        var gate = new UpdateGate(commands, () => false);
        await commands.WaitAsync();
        Assert.False(await gate.TryLaunchAsync(() => Task.CompletedTask));
        Assert.False(gate.TryPrepareExit());
        commands.Release();
        using (var first = gate.TryBeginWrite())
        using (var second = gate.TryBeginWrite())
        {
            first!.Dispose();
            Assert.False(gate.CanInstall);
            Assert.False(gate.TryPrepareExit());
            Assert.False(await gate.TryLaunchAsync(() => Task.CompletedTask));
        }
        Assert.True(gate.CanInstall);
    }

    private static readonly string Root = Path.GetFullPath("fixture");
    private static readonly Instance App = new(101, Path.Combine(Root, "app", "Aura.exe"));
    private static readonly Instance Host = new(102, Path.Combine(Root, "app", "Aura.EncoderHost.exe"));
    private static readonly Instance Other = new(103, Path.Combine(Root + "-dev", "app", "Aura.exe"));

    [Fact]
    public void Shutdown_targets_only_the_selected_install_and_waits_for_a_slow_writer_and_its_host()
    {
        int seconds = 0;
        List<int?> asked = [];
        string? closed = InstallShutdown.WaitForExit([Root],
            () => seconds < 25 ? [App, Host, Other] : seconds < 32 ? [Host, Other] : [Other],
            pid => { asked.Add(pid); return true; }, _ => false,
            () => TimeSpan.FromSeconds(seconds), () => seconds++);
        Assert.Equal(32, seconds);
        Assert.Equal(App.Executable, closed);
        Assert.Equal(new int?[] { App.Id }, asked);
    }

    [Fact]
    public void Delivered_quit_is_not_acknowledged_while_the_original_owner_is_alive()
    {
        using var mutex = new Mutex(initiallyOwned: true);
        bool acknowledged = true;
        var waiter = new Thread(() => acknowledged = InstallShutdown.ConfirmQuit(mutex, TimeSpan.Zero));
        waiter.Start();
        waiter.Join();
        mutex.ReleaseMutex();
        Assert.False(acknowledged);
        Assert.True(InstallShutdown.ConfirmQuit(mutex, TimeSpan.Zero));
    }

    [Fact]
    public void Other_installation_alone_never_receives_any_signal()
    {
        var unrelated = new Instance(104, Path.Combine(Root, "app", "Utility.exe"));
        string? closed = InstallShutdown.WaitForExit([Root], () => [Other, unrelated], _ => throw new Exception("unexpected signal"),
            _ => false, () => TimeSpan.Zero, () => throw new Exception("unexpected wait"));
        Assert.Null(closed);
    }

    [Fact]
    public void Explicit_busy_response_prevents_modifications_immediately()
    {
        int seconds = 0;
        Assert.Throws<IOException>(() => InstallShutdown.WaitForExit([Root], () => [App, Host],
            pid => pid == App.Id, pid => pid == App.Id, () => TimeSpan.FromSeconds(seconds), () => seconds++));
        Assert.Equal(1, seconds);
    }

    [Fact]
    public void Ambiguous_legacy_instance_must_be_closed_manually()
    {
        int seconds = 0;
        Assert.Throws<IOException>(() => InstallShutdown.WaitForExit([Root], () => [App, Other],
            pid => { Assert.Equal(App.Id, pid); return false; }, _ => false,
            () => TimeSpan.FromSeconds(seconds), () => seconds++));
        Assert.Equal(5, seconds);
    }

    [Fact]
    public void Legacy_listener_startup_can_be_retried_without_forcing_quit()
    {
        int seconds = 0;
        bool delivered = false;
        var legacy = new Instance(150, Path.Combine(Root, "app", "InstantReplay.exe"));
        InstallShutdown.WaitForExit([Root], () => delivered ? [] : [legacy],
            pid => delivered = pid is null && seconds == 3, _ => false,
            () => TimeSpan.FromSeconds(seconds), () => seconds++);
        Assert.True(delivered);
        Assert.Equal(4, seconds);
    }

    [Fact]
    public void Unresponsive_application_aborts_install_even_after_receiving_quit()
    {
        int seconds = 0;
        int signals = 0;
        Assert.Throws<TimeoutException>(() => InstallShutdown.WaitForExit([Root], () => [App],
            _ => { signals++; return true; }, _ => false, () => TimeSpan.FromSeconds(seconds), () => seconds++));
        Assert.Equal(180, seconds);
        Assert.Equal(1, signals);
    }
}
