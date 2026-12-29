using Aura.Core.Tools;
using Xunit;

namespace InstantReplay.Tests;

public class EditHistoryTests
{
    [Fact]
    public void Count_cap_keeps_recent_edits_and_branching_discards_redo()
    {
        var history = new EditHistory<string>(_ => 1, limit: 3);
        foreach (string state in new[] { "a", "b", "c", "d", "d" }) history.Remember(state);
        Assert.Equal(3, history.UndoCount);
        string current = "e";
        foreach (string before in new[] { "d", "c", "b" })
        {
            Assert.True(history.TryUndo(current, out var previous));
            Assert.Equal(before, previous);
            Assert.Equal(3, history.UndoCount + history.RedoCount);
            current = previous;
        }
        Assert.False(history.TryUndo(current, out _));
        foreach (string expected in new[] { "c", "d", "e" })
        {
            Assert.True(history.TryRedo(current, out var next));
            Assert.Equal(expected, next);
            current = next;
        }
        Assert.False(history.TryRedo(current, out _));
        Assert.True(history.TryUndo(current, out var branch));
        history.Remember(branch);
        Assert.False(history.TryRedo("f", out _));
        Assert.True(history.TryUndo("f", out var previousBranch));
        Assert.Equal("d", previousBranch);
    }

    [Fact]
    public void Both_directions_share_the_budget_and_an_oversized_edit_is_a_boundary()
    {
        var history = new EditHistory<string>(s => s.Length, budget: 8);
        foreach (string item in new[] { "aa", "bbb", "cccc" }) history.Remember(item);
        Assert.Equal(7, history.EstimatedBytes);
        Assert.True(history.TryUndo("dddddd", out var previous));
        Assert.Equal("cccc", previous);
        Assert.Equal(6, history.EstimatedBytes);
        Assert.False(history.TryUndo(previous, out _));
        Assert.True(history.TryRedo(previous, out var next));
        Assert.Equal("dddddd", next);
        history.Remember("too-large");
        Assert.False(history.TryUndo("z", out _));
        Assert.Equal(0, history.EstimatedBytes);
        history.Remember("fresh");
        Assert.True(history.TryUndo("back", out _));
        history.Clear();
        Assert.Equal(0, history.EstimatedBytes);
        Assert.Equal(0, history.UndoCount + history.RedoCount);
        Assert.Null(history.Nearest);
    }

    [Fact]
    public void Snapshots_reuse_unchanged_lists_and_keep_older_segments_and_sound_edits_intact()
    {
        var part = new VideoSegment("sample", TimeSpan.Zero, TimeSpan.FromSeconds(15));
        var items = Enumerable.Repeat(part, 1000).ToList();
        var first = EditSnapshot.Capture(items, null);
        Assert.Same(first, EditSnapshot.Capture(items, first));
        items[500] = part with { AudioEvents = [new AudioEvent(0, part.Start, part.End)] };
        var changed = EditSnapshot.Capture(items, first);
        Assert.Same(first[999], changed[999]);
        Assert.Empty(first[500].AudioEvents);
        Assert.Single(changed[500].AudioEvents);
        Assert.True(EditSnapshot.EstimateBytes(changed) > EditSnapshot.EstimateBytes(first));
        Assert.True(EditSnapshot.EstimateBytes(changed, 2) > EditSnapshot.EstimateBytes(changed));
        items.Insert(250, part with { Path = "new" });
        var inserted = EditSnapshot.Capture(items, changed);
        Assert.Equal(items, inserted);
        Assert.Same(changed[500], inserted[501]);
        items.RemoveRange(410, 200);
        Assert.Equal(items, EditSnapshot.Capture(items, inserted));
        Assert.Equal(1000, first.Count);
    }

    [Fact]
    public void Single_clip_editor_limits_cut_history_and_releases_it_on_close()
    {
        var part = new VideoSegment("sample", TimeSpan.Zero, TimeSpan.FromSeconds(210));
        var montage = new VideoMontage(part);
        for (int i = 0; i < 200; i++) Assert.True(montage.Remove(TimeSpan.Zero, TimeSpan.FromSeconds(i + 1)));
        int undone = 0;
        while (montage.Undo()) undone++;
        Assert.Equal(128, undone);
        Assert.Equal(TimeSpan.FromSeconds(72), Assert.Single(montage.Segments).Start);
        Assert.True(montage.Reset());
        Assert.True(montage.CanUndo);
        montage.ClearHistory();
        Assert.False(montage.CanUndo);
        Assert.False(montage.HasCuts);
    }
}
