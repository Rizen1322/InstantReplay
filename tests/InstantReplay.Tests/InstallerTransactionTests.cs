using InstantReplaySetup;
using Xunit;
using Aura.Core.SystemIntegration;
using System.IO.Compression;

namespace InstantReplay.Tests;

public sealed class InstallerTransactionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aura-install-test-" + Guid.NewGuid().ToString("N"));

    public InstallerTransactionTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "app"));
        File.WriteAllText(Path.Combine(_root, ".aura-install-root"), "test");
        File.WriteAllText(Path.Combine(_root, "app", "Aura.exe"), "old");
    }

    private static void Payload(InstallTransaction transaction)
    {
        File.WriteAllText(Path.Combine(transaction.StagingDirectory, "Aura.exe"), "new");
        File.WriteAllText(Path.Combine(transaction.StagingDirectory, "AuraUninstall.exe"), "uninstall");
    }

    private static MemoryStream Archive(params string[] files)
    {
        var payload = new MemoryStream();
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("assets/");
            foreach (string file in files)
            {
                using var output = zip.CreateEntry(file).Open();
                output.Write("new"u8);
            }
        }
        payload.Position = 0;
        return payload;
    }

    [Fact]
    public void Extraction_reports_file_count_and_bytes_and_keeps_the_old_version_until_commit()
    {
        using var payload = Archive("Aura.exe", "AuraUninstall.exe", "assets/test.widget");
        using var transaction = new InstallTransaction(_root);
        var progress = new List<(int, int)>();
        long bytes = transaction.Stage(payload, new InstallOperation(), (done, total) => progress.Add((done, total)));
        Assert.Equal(9, bytes);
        Assert.Equal((3, 3), Assert.Single(progress));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        transaction.Install();
        transaction.Complete();
        InstalledFiles.Inspect(Path.Combine(_root, "app"));
        Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "app", "assets", "test.widget")));
    }

    [Fact]
    public void Cancel_mid_extraction_removes_new_package_resources_and_preserves_old_install()
    {
        var warnings = new List<string>();
        var operation = new InstallOperation();
        using var payload = Archive(Enumerable.Range(1, 25).Select(n => $"assets/{n}.widget").ToArray());
        using (var transaction = new InstallTransaction(_root, warnings.Add))
            Assert.Throws<OperationCanceledException>(() =>
                transaction.Stage(payload, operation, (done, total) =>
                {
                    Assert.Equal(12, done);
                    Assert.Equal(25, total);
                    Assert.True(operation.RequestClose());
                }));
        Assert.Empty(warnings);
        Assert.False(InstallTransaction.IsPending(_root));
        Assert.Single(Directory.GetDirectories(_root));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
    }

    [Fact]
    public void Duplicate_entries_abort_in_staging_before_any_change_to_current_install()
    {
        using var payload = Archive("Aura.exe", "assets/item.widget", "assets/item.widget");
        using (var transaction = new InstallTransaction(_root))
            Assert.ThrowsAny<IOException>(() => transaction.Stage(payload, new InstallOperation(), (_, _) => { }));
        Assert.Single(Directory.GetDirectories(_root));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
    }

    [Fact]
    public void Failed_registration_restores_previous_binaries()
    {
        using (var transaction = new InstallTransaction(_root))
        {
            Payload(transaction);
            transaction.Install();
            Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        }
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public void Incomplete_payload_does_not_touch_previous_version()
    {
        using (var transaction = new InstallTransaction(_root))
            Assert.Throws<InvalidDataException>(transaction.Install);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
    }

    [Fact]
    public void Successful_install_keeps_new_version()
    {
        using (var transaction = new InstallTransaction(_root))
        {
            Payload(transaction);
            transaction.Install();
            transaction.Complete();
        }
        Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public void Update_requires_marker_and_application()
    {
        InstallTransaction.ValidateUpdateRoot(_root);
        File.Delete(Path.Combine(_root, ".aura-install-root"));
        Assert.Throws<InvalidOperationException>(() => InstallTransaction.ValidateUpdateRoot(_root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Next_run_recovers_after_interruption_before_or_after_second_move(bool secondMove)
    {
        string id = Guid.NewGuid().ToString("N");
        string app = Path.Combine(_root, "app");
        string staging = Path.Combine(_root, "app.new-" + id);
        string backup = Path.Combine(_root, "app.old-" + id);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "Aura.exe"), "new");
        File.WriteAllText(Path.Combine(_root, ".aura-install-pending"), id + "|True");
        Directory.Move(app, backup);
        if (secondMove) Directory.Move(staging, app);
        InstallTransaction.Recover(_root);
        InstallTransaction.Recover(_root);
        Assert.False(InstallTransaction.IsPending(_root));
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "Aura.exe")));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public void Interrupted_fresh_install_can_be_retried_without_adopting_unregistered_files()
    {
        string app = Path.Combine(_root, "app");
        string id = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(_root, ".aura-install-pending"), id + "|False");
        InstallTransaction.Recover(_root);
        Assert.False(Directory.Exists(app));
        Assert.False(InstallTransaction.IsPending(_root));
        InstallTransaction.ValidateTargetRoot(_root);
    }

    [Fact]
    public void Invalid_recovery_record_never_selects_paths_for_deletion()
    {
        File.WriteAllText(Path.Combine(_root, ".aura-install-pending"), "../app|false");
        Assert.Throws<IOException>(() => InstallTransaction.Recover(_root));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
    }

    [Fact]
    public void Duplicate_and_nested_registration_paths_are_filtered_before_install()
    {
        string machine = _root;
        string perUser = _root + Path.DirectorySeparatorChar;
        Assert.Equal([machine], InstallTransaction.PreviousRoots(_root + "-next", [machine, perUser]));
        Assert.Empty(InstallTransaction.PreviousRoots(machine, [machine, perUser]));
        Assert.Throws<IOException>(() => InstallTransaction.PreviousRoots(Path.Combine(_root, "app", "Aura"), [machine]));
        Assert.Throws<IOException>(() => InstallTransaction.PreviousRoots(Directory.GetParent(machine)!.FullName, [machine]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Registration_failure_restores_shortcuts_registry_and_binaries(int at)
    {
        string menu = Path.Combine(_root, "Aura.lnk");
        string desktop = Path.Combine(_root, "desktop.lnk");
        File.WriteAllText(menu, "old menu");
        string[] fields = ["version", "location", "uninstall"];
        void Write(int index, Action mutation)
        {
            mutation();
            if (at == index) throw new IOException("injected");
        }
        Assert.Throws<IOException>(() =>
        {
            using var transaction = new InstallTransaction(_root);
            Payload(transaction);
            transaction.Install();
            using var registration = new InstallRegistration();
            registration.Shortcut(menu, path => Write(0, () => File.WriteAllText(path, "new menu")));
            registration.Shortcut(desktop, path => Write(1, () => File.WriteAllText(path, "new desktop")));
            for (int i = 0; i < fields.Length; i++)
            {
                int index = i;
                string old = fields[index];
                registration.Change(() => Write(index + 2, () => fields[index] = "new"), () => fields[index] = old);
            }
        });
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        Assert.Equal("old menu", File.ReadAllText(menu));
        Assert.False(File.Exists(desktop));
        Assert.Equal(["version", "location", "uninstall"], fields);
    }

    [Fact]
    public void Closing_before_commit_cancels_and_during_switch_defers()
    {
        var abort = new InstallOperation();
        Assert.True(abort.RequestClose());
        Assert.Throws<OperationCanceledException>(abort.BeginCommit);
        var commit = new InstallOperation();
        commit.RememberClosed("old.exe");
        commit.BeginCommit();
        Assert.False(commit.RequestClose());
        commit.CheckCancellation();
        commit.Complete();
        Assert.True(commit.CloseRequested);
        Assert.True(commit.Committed);
        Assert.Null(commit.PreviousExecutable);
    }

    [Theory]
    [InlineData("Captures/test.mp4")]
    [InlineData("new/recording.MP4.part")]
    [InlineData("Снимки/Screenshot_1.png")]
    [InlineData("Assets/Screenshot_2.png")]
    [InlineData("libvlc/win-x64/lua/http/images/Screenshot_3.png")]
    [InlineData("notes.txt")]
    [InlineData("private.dll")]
    [InlineData("data.xml")]
    [InlineData("my.pdb")]
    [InlineData("other.msix")]
    [InlineData("library.sha256")]
    [InlineData("ru/My.resources.dll")]
    [InlineData("libvlc/win-x64/plugins/custom.dll")]
    [InlineData("libvlc/win-x64/lua/http/private.html")]
    [InlineData("settings.json")]
    [InlineData("profile/settings.json.bak")]
    public void Existing_user_files_abort_install_and_uninstall_before_any_deletion(string relative)
    {
        string app = Path.Combine(_root, "app");
        string capture = Path.GetFullPath(Path.Combine(app, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(capture)!);
        File.WriteAllText(capture, "recording");
        InstallTransaction.ValidateUpdateRoot(_root);
        using (var transaction = new InstallTransaction(_root))
        {
            Payload(transaction);
            Assert.Contains(capture, Assert.Throws<IOException>(transaction.Install).Message);
        }
        Assert.Throws<IOException>(() => InstalledFiles.Inspect(app).Delete());
        Assert.Equal("recording", File.ReadAllText(capture));
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "Aura.exe")));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public void An_extra_file_in_a_package_with_inventory_is_preserved_even_if_it_looks_like_a_binary()
    {
        string app = Path.Combine(_root, "app");
        InstalledFiles.RecordPackage(app, ["Aura.exe"]);
        File.WriteAllText(Path.Combine(app, "private.dll"), "plugin");
        Assert.Throws<IOException>(() => InstalledFiles.Inspect(app));
        Assert.Equal("plugin", File.ReadAllText(Path.Combine(app, "private.dll")));
    }

    [Fact]
    public void Published_package_files_and_runtime_plugin_cache_are_recognized()
    {
        string app = Path.Combine(_root, "app");
        string[] paths = ["Aura.exe", "Aura.Media64.dll", "Aura.Identity.msix", "InstantReplay.dll", "Assets/logo.png", "libvlc/win-x64/lua/http/images/Audio-48.png",
            "libvlc/win-x64/lua/http/css/ui-lightness/images/ui-icons_ffffff_256x240.png", "ru/Aura.resources.dll"];
        foreach (string relative in paths.Skip(1).Append("libvlc/win-x64/plugins/plugins.dat"))
        {
            string path = Path.Combine(app, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "package");
        }
        InstalledFiles.Inspect(app);
        InstalledFiles.RecordPackage(app, paths);
        InstalledFiles.Inspect(app).Delete();
        Assert.False(Directory.Exists(app));
        Assert.True(File.Exists(Path.Combine(_root, ".aura-install-root")));
    }

    [Fact]
    public void Files_arriving_after_cleanup_inspection_are_not_deleted()
    {
        string app = Path.Combine(_root, "app");
        var plan = InstalledFiles.Inspect(app);
        string late = Path.Combine(app, "Screenshot_9.png");
        File.WriteAllText(late, "pixels");
        Assert.ThrowsAny<IOException>(() => plan.Delete());
        Assert.Equal("pixels", File.ReadAllText(late));
    }

    [Fact]
    public void A_late_recording_in_the_old_tree_survives_commit()
    {
        var warnings = new List<string>();
        using var transaction = new InstallTransaction(_root, warnings.Add);
        Payload(transaction);
        transaction.Install();
        string backup = Assert.Single(Directory.GetDirectories(_root, "app.old-*"));
        string late = Path.Combine(backup, "recording.mp4");
        File.WriteAllText(late, "recording");
        transaction.Complete();
        Assert.Equal("new", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        Assert.Equal("recording", File.ReadAllText(late));
        Assert.Contains(late, Assert.Single(warnings));
    }

    [Fact]
    public void A_late_recording_in_the_new_tree_survives_rollback()
    {
        using (var transaction = new InstallTransaction(_root))
        {
            Payload(transaction);
            transaction.Install();
            File.WriteAllText(Path.Combine(_root, "app", "new.mp4.part"), "unfinished");
        }
        Assert.Equal("old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
        string saved = Assert.Single(Directory.GetFiles(_root, "new.mp4.part", SearchOption.AllDirectories));
        Assert.Equal("unfinished", File.ReadAllText(saved));
    }

    [Fact]
    public void Folder_picker_rejects_program_trees_but_accepts_similar_siblings()
    {
        string app = Path.Combine(_root, "app");
        string elsewhere = Path.Combine(_root, "app-other");
        Assert.True(InstallLocation.IsInside(app + Path.DirectorySeparatorChar, app));
        Assert.True(InstallLocation.IsInside(Path.Combine(app, "Nested", "..", "Shots"), app));
        Assert.False(InstallLocation.IsInside(elsewhere, app));
        Assert.True(InstallLocation.IsProgramFolder(app, app));
        Assert.True(InstallLocation.IsProgramFolder(Path.Combine(app, "..", "app", "Shots"), app));
        Assert.True(InstallLocation.IsProgramFolder(Path.Combine(app, "Shots"), elsewhere));
        Assert.False(InstallLocation.IsProgramFolder(elsewhere, app));
        Assert.False(InstallLocation.IsProgramFolder(Path.Combine(_root, "Recordings"), app));
    }

    [Fact]
    public void Installation_does_not_harden_an_unrelated_nonempty_directory()
    {
        InstallTransaction.ValidateTargetRoot(_root);
        File.Delete(Path.Combine(_root, ".aura-install-root"));
        Assert.Throws<InvalidOperationException>(() => InstallTransaction.ValidateTargetRoot(_root));
    }

    [Fact]
    public void Existing_marker_is_not_truncated_during_update()
    {
        string marker = Path.Combine(_root, ".aura-install-root");
        InstallTransaction.EnsureMarker(_root);
        Assert.Equal("test", File.ReadAllText(marker));
    }

    [Fact]
    public void Fresh_install_creates_a_marker()
    {
        string marker = Path.Combine(_root, ".aura-install-root");
        File.Delete(marker);
        InstallTransaction.EnsureMarker(_root);
        Assert.Contains("Aura installation root", File.ReadAllText(marker));
    }

    [Fact]
    public void Locked_previous_binary_leaves_either_complete_new_or_intact_old_version()
    {
        bool committed = false;
        using (var held = new FileStream(Path.Combine(_root, "app", "Aura.exe"),
                   FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            using (var transaction = new InstallTransaction(_root))
            {
                Payload(transaction);
                try { transaction.Install(); transaction.Complete(); committed = true; }
                catch (IOException) { }
            }
            Assert.Equal(committed ? "new" : "old", File.ReadAllText(Path.Combine(_root, "app", "Aura.exe")));
            Assert.Equal(committed, File.Exists(Path.Combine(_root, "app", "AuraUninstall.exe")));
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
