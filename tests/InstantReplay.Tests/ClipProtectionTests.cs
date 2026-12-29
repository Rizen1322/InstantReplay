using Aura.Core.Storage;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ClipProtectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Aura-protection-");
    private string Local(string file) => Path.Combine(_root.FullName, file);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Replacing_a_selected_file_while_confirming_does_not_authorize_its_deletion(bool protectSecond)
    {
        string selected = Local("a.mp4"), replacement = Local("b.mp4");
        File.WriteAllText(selected, "source");
        File.WriteAllText(replacement, "second");
        var store = new ClipProtection(Local("marks.txt"));
        var stamp = File.GetLastWriteTimeUtc(selected);
        if (OperatingSystem.IsWindows()) File.SetLastWriteTimeUtc(replacement, stamp);
        else File.SetLastWriteTimeUtc(replacement, stamp.AddMinutes(2));
        if (protectSecond) store.Set(replacement, true);
        var target = store.SelectForDeletion(selected, 6, stamp);
        Assert.NotNull(target);
        Assert.True(store.CanDelete(target));
        File.Move(selected, Local("moved.mp4"));
        File.Move(replacement, selected);
        Assert.False(store.CanDelete(target));
        if (protectSecond) Assert.Null(store.SelectForDeletion(selected, 6, File.GetLastWriteTimeUtc(selected)));
    }

    [Fact]
    public void Changed_creation_time_does_not_remove_protection_from_the_same_file_id()
    {
        if (!OperatingSystem.IsWindows()) return;
        string original = Local("first.mp4"), renamed = Local("renamed.mp4"), marks = Local("marks.txt");
        File.WriteAllText(original, "video");
        new ClipProtection(marks).Set(original, true);
        File.Move(original, renamed);
        // A newly occupied name can supply its previous creation time on Windows.
        var creation = File.GetCreationTimeUtc(renamed);
        File.SetCreationTimeUtc(renamed, creation.AddDays(-2));
        Assert.NotEqual(creation, File.GetCreationTimeUtc(renamed));
        var after = new ClipProtection(marks);
        Assert.Null(after.SelectForDeletion(renamed, 5, File.GetLastWriteTimeUtc(renamed)));
        Assert.Equal(ClipProtection.Status.ConfirmIdentity, after.GetStatus(renamed));
        Assert.Throws<IOException>(() => after.Set(renamed, false));
        after.Set(renamed, true);
        Assert.Equal(ClipProtection.Status.Protected, new ClipProtection(marks).GetStatus(renamed));
        after.Set(renamed, false);
        Assert.NotNull(after.SelectForDeletion(renamed, 5, File.GetLastWriteTimeUtc(renamed)));
    }

    [Fact]
    public void Deletion_rechecks_the_selection_and_current_protection_after_confirmation()
    {
        var store = new ClipProtection(Local("marks.txt"));
        string path = Local("record.mp4");
        File.WriteAllText(path, "video");
        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Null(store.SelectForDeletion(path, 6, stamp));
        Assert.Null(store.SelectForDeletion(path, 5, stamp.AddSeconds(1)));
        var target = store.SelectForDeletion(path, 5, stamp);
        Assert.NotNull(target);
        store.Set(path, true);
        Assert.False(store.CanDelete(target));
        store.Set(path, false);
        Assert.True(store.CanDelete(target));
        File.AppendAllText(path, " changed");
        Assert.False(store.CanDelete(target));
        File.Delete(path);
        Assert.False(store.CanDelete(target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Protection_follows_external_rename_and_not_a_replacement(bool legacy)
    {
        string source = Local("record.mp4"), target = Local("moved.mp4"), file = Local("protected.txt");
        File.WriteAllText(source, "original");
        if (legacy) File.WriteAllText(file, source);
        else new ClipProtection(file).Set(source, true);
        Assert.True(new ClipProtection(file).Contains(source));
        File.Move(source, target);
        File.WriteAllText(source, "new");
        var after = new ClipProtection(file);
        if (OperatingSystem.IsWindows()) Assert.False(after.Contains(source));
        Assert.True(after.Contains(target));
        var reopened = new ClipProtection(file);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(ClipProtection.Status.Protected, reopened.GetStatus(target));
            reopened.Set(target, false);
            Assert.False(new ClipProtection(file).Contains(target));
        }
    }

    [Fact]
    public void Failed_move_never_assigns_protection_to_the_destination()
    {
        string source = Local("a.mp4"), target = Local("b.mp4"), file = Local("protected.txt");
        File.WriteAllText(source, "protected");
        File.WriteAllText(target, "different");
        var store = new ClipProtection(file);
        store.Set(source, true);
        Assert.ThrowsAny<IOException>(() => store.Rename(source, target));
        Assert.True(store.Contains(source));
        Assert.False(store.Contains(target));
        Assert.Equal("different", File.ReadAllText(target));
    }

    [Fact]
    public void Denied_file_move_keeps_only_the_source_mark_across_reopen()
    {
        if (!OperatingSystem.IsWindows()) return;
        string source = Local("a.mp4"), target = Local("b.mp4"), file = Local("protected.txt");
        File.WriteAllText(source, "protected");
        var store = new ClipProtection(file);
        store.Set(source, true);
        using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.ThrowsAny<IOException>(() => store.Rename(source, target));
        File.WriteAllText(target, "different");
        var reopened = new ClipProtection(file);
        Assert.True(reopened.Contains(source));
        Assert.False(reopened.Contains(target));
    }

    [Fact]
    public void Failed_mark_update_rolls_back_the_file_and_in_memory_state()
    {
        string source = Local("a.mp4"), target = Local("b.mp4"), file = Local("protected.txt");
        File.WriteAllText(source, "protected");
        var store = new ClipProtection(file);
        store.Set(source, true);
        File.Move(file, file + ".old");
        Directory.CreateDirectory(file); // Публикация списка в занятое имя завершится ошибкой.
        try
        {
            var error = Record.Exception(() => store.Rename(source, target));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal("protected", File.ReadAllText(source));
            Assert.False(File.Exists(target));
            Assert.True(store.Contains(source));
            Assert.False(store.Contains(target));
        }
        finally
        {
            Directory.Delete(file);
            File.Move(file + ".old", file);
        }
        Assert.True(new ClipProtection(file).Contains(source));
        store.Rename(source, target);
        Assert.False(File.Exists(source));
        Assert.True(new ClipProtection(file).Contains(target));
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Theory]
    [InlineData("Матч.cut2.mp4")]
    [InlineData("Матч.PART.mp4")]
    [InlineData("LPT2.mp4")]
    [InlineData("занят.mp4")]
    public void Rename_cannot_hide_a_clip_or_occupy_a_writer_name(string filename)
    {
        string source = Local("a.mp4"), target = Local(filename), file = Local("protected.txt");
        File.WriteAllText(source, "protected");
        File.WriteAllText(Local("занят.mp4.part"), "unfinished");
        var store = new ClipProtection(file);
        store.Set(source, true);
        Assert.ThrowsAny<IOException>(() => store.Rename(source, target));
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.True(new ClipProtection(file).Contains(source));
    }

    [Fact]
    public void Missing_volume_keeps_identity_until_the_file_returns()
    {
        string path = Local("a.mp4"), file = Local("protected.txt");
        File.WriteAllText(path, "preserve");
        new ClipProtection(file).Set(path, true);
        File.Move(path, Local("offline.mp4"));
        Assert.True(new ClipProtection(file).Contains(path));
        File.Move(Local("offline.mp4"), path);
        Assert.Equal(ClipProtection.Status.Protected, new ClipProtection(file).GetStatus(path));
    }

    public void Dispose()
    {
        foreach (var item in _root.GetFiles()) item.Delete();
        _root.Delete();
    }
}
