using InstantReplaySetup;
using Xunit;

namespace InstantReplay.Tests;

public sealed class DesktopRemovalTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("aura-remove-test-");
    private string Root => _fixture.FullName;
    private string Marker => Path.Combine(Root, ".aura-install-root");
    private string App => Path.Combine(Root, "app", "Aura.exe");
    private string Self => Path.Combine(Root, "app", "AuraUninstall.exe");

    public DesktopRemovalTests()
    {
        _fixture.CreateSubdirectory("app");
        File.WriteAllText(Marker, "marker");
        File.WriteAllText(App, "synthetic");
        File.WriteAllText(Self, "fake uninstaller");
    }

    [Fact]
    public void Locked_marker_is_detected_before_any_removal_or_registration_change()
    {
        using (File.Open(Marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => InstallRemoval.Apply(Root, Self, () => Assert.Fail(), () => Assert.Fail(), _ => Assert.Fail()));
        Assert.True(File.Exists(App));
        Assert.True(File.Exists(Self));
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public void Locked_binary_leaves_the_entire_installation_and_retry_path_intact()
    {
        using (File.Open(App, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => InstallRemoval.Apply(Root, Self, () => Assert.Fail(), () => Assert.Fail(), _ => Assert.Fail()));
        Assert.True(File.Exists(Marker));
        Assert.True(File.Exists(App));
        Assert.True(File.Exists(Self));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Cleanup_start_component_or_registration_failure_preserves_retry(int failAt)
    {
        void Fail(int step) { if (step == failAt) throw new IOException("injected"); }
        bool unregistered = false;
        Assert.Throws<IOException>(() => InstallRemoval.Apply(Root, Self, () => Fail(1),
            () => { Fail(2); unregistered = true; }, _ => Fail(0)));
        Assert.False(unregistered);
        Assert.True(File.Exists(Marker));
        Assert.Equal("fake uninstaller", File.ReadAllText(Self));
        Assert.Empty(Directory.GetFiles(Root, ".aura-cleanup-*"));
        InstallRemoval.Apply(Root, "external setup", () => { }, () => unregistered = true, _ => Assert.Fail());
        Assert.True(unregistered);
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void Both_entry_points_only_unregister_after_the_application_paths_are_removed()
    {
        string notes = Path.Combine(Root, "notes.txt");
        File.WriteAllText(notes, "user");
        string? deferred = null;
        InstallRemoval.Apply(Root, Self, () => { }, () =>
        {
            Assert.NotNull(deferred);
            Assert.True(File.Exists(deferred));
            Assert.True(File.Exists(Marker));
            Assert.False(File.Exists(App));
            Assert.False(File.Exists(Self));
        }, path => deferred = path);
        Assert.False(File.Exists(Marker));
        Assert.Equal("user", File.ReadAllText(notes));
        string script = InstallRemoval.CleanupScript(new FileInfo(deferred!), 123, "fixture", false);
        Assert.Contains("$parent.Handle", script);
        Assert.Contains("setup.log", script);
        int wait = script.IndexOf("$parent.WaitForExit()", StringComparison.Ordinal);
        int remove = script.IndexOf("[IO.File]::Delete($file)", StringComparison.Ordinal);
        int message = script.IndexOf("MessageBox]::Show", StringComparison.Ordinal);
        Assert.True(wait > 0 && wait < remove && remove < message);
        Assert.DoesNotContain("Remove-Item", script);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(false, -1)]
    public void Identity_and_task_errors_preserve_the_retry_entry(bool package, int code)
    {
        (int Code, string Output) Failure(string script)
        {
            Assert.Contains("$ErrorActionPreference = 'Stop'", script);
            Assert.Contains("if ($null -ne (Get-AuraComponent))", script);
            Assert.DoesNotContain("SilentlyContinue", script);
            if (package)
            {
                Assert.Contains("Get-AppxPackage -Name 'Rizen1322.Aura' -ErrorAction Stop", script);
                Assert.Contains("Remove-AppxPackage -ErrorAction Stop", script);
            }
            else
            {
                Assert.Contains("'Aura-S-1-5-21-99'", script);
                Assert.Contains("$tasks.DeleteTask($name, 0)", script);
                Assert.Contains("-2147024894", script);
            }
            return (code, "injected component failure");
        }

        var exception = Assert.Throws<IOException>(() => InstallRemoval.Apply(Root, Self, () =>
        {
            if (package) InstallComponents.RemoveIdentityPackage(Failure);
            else InstallComponents.RemoveStartupTask("S-1-5-21-99", Failure);
        }, () => Assert.Fail(), _ => { }));
        Assert.Contains("injected component failure", exception.Message);
        Assert.Equal("fake uninstaller", File.ReadAllText(Self));
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public void Missing_already_removed_and_still_registered_components_have_different_outcomes()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Only in-memory variables are passed to PowerShell. No task, package,
        // process management or file commands from the uninstaller run here.
        string probe = InstallComponents.VerifiedRemovalScript(
            """
            if ($scenario -eq 'probe-error') { throw 'unavailable' }
            if ($script:present) { 'fixture' }
            """,
            """
            $script:calls++
            if ($scenario -eq 'remove-error') { throw 'blocked' }
            if ($scenario -ne 'remains') { $script:present = $false }
            """);
        var (code, output) = InstallComponents.RunPowerShell($$"""
            foreach ($scenario in 'absent','removed','remains','probe-error','remove-error') {
                $script:present = $scenario -ne 'absent'
                $script:calls = 0
                $failed = $false
                try {
                    {{probe}}
                } catch { $failed = $true }
                if ($failed -ne ($scenario -in 'remains','probe-error','remove-error')) { throw "status $scenario" }
                if ($script:calls -ne [int]($scenario -notin 'absent','probe-error')) { throw "calls $scenario" }
            }
            'confirmed'
            """);
        Assert.True(code == 0, output);
        Assert.Equal("confirmed", output);
    }

    [Fact]
    public void Silent_cleanup_logs_both_results_after_the_initiator_exits()
    {
        string script = InstallRemoval.CleanupScript(new FileInfo(Self), 42, "fixture", true);
        Assert.Contains("$show = $false", script);
        Assert.DoesNotContain("exit 0", script);
        int wait = script.IndexOf("$parent.WaitForExit()", StringComparison.Ordinal);
        int previous = script.IndexOf("$parent.ExitCode", StringComparison.Ordinal);
        int remove = script.IndexOf("[IO.File]::Delete($file)", StringComparison.Ordinal);
        int success = script.IndexOf("$result = 0", StringComparison.Ordinal);
        int failure = script.IndexOf("$result = 1", StringComparison.Ordinal);
        int log = script.IndexOf("[IO.File]::AppendAllText", StringComparison.Ordinal);
        Assert.True(wait > 0 && wait < previous && previous < remove);
        Assert.True(remove < success && success < failure && failure < log);
        Assert.Contains("код $result", script[log..]);
        Assert.Contains("exit $result", script[log..]);
    }

    public void Dispose()
    {
        _fixture.Refresh();
        if (_fixture.Exists) _fixture.Delete(recursive: true);
    }
}
