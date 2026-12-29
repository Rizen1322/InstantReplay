using Aura.Core.GameDetection;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ForegroundGameCacheTests
{
    [Fact]
    public void Same_process_and_window_can_enter_leave_and_reenter_fullscreen()
    {
        int inspections = 0, geometryReads = 0;
        bool fullscreen = false;
        var cache = new GameDetector.ForegroundCache(pid =>
        {
            inspections++;
            return new("Viewer", requiresFullscreen: true);
        }, hwnd =>
        {
            Assert.Equal((nint)77, hwnd);
            geometryReads++;
            return fullscreen;
        });

        Assert.Equal("Desktop", cache.Lookup(12, 77));
        fullscreen = true;
        Assert.Equal("Viewer", cache.Lookup(12, 77));
        fullscreen = false;
        Assert.Equal("Desktop", cache.Lookup(12, 77));
        fullscreen = true;
        Assert.Equal("Viewer", cache.Lookup(12, 77));
        Assert.Equal(1, inspections);
        Assert.Equal(4, geometryReads);
    }

    [Fact]
    public void Known_games_and_ignored_programs_do_not_depend_on_geometry()
    {
        int inspections = 0;
        var cache = new GameDetector.ForegroundCache(pid =>
        {
            inspections++;
            return new(pid == 12 ? "Game" : "Desktop");
        }, _ => throw new Exception("Known process queried window geometry"));

        Assert.Equal("Game", cache.Lookup(12, 77));
        Assert.Equal("Game", cache.Lookup(12, 77));
        Assert.Equal("Game", cache.Lookup(12, 78));
        Assert.Equal("Desktop", cache.Lookup(22, 78));
        Assert.Equal(3, inspections);
    }

    [Fact]
    public void Failed_inspection_is_retried_without_caching_a_desktop_result()
    {
        int attempts = 0;
        var cache = new GameDetector.ForegroundCache(_ =>
        {
            if (++attempts == 1) throw new InvalidOperationException();
            return new("Game");
        }, _ => false);
        Assert.Throws<InvalidOperationException>(() => cache.Lookup(4, 9));
        Assert.Equal("Game", cache.Lookup(4, 9));
        Assert.Equal(2, attempts);
    }
}
