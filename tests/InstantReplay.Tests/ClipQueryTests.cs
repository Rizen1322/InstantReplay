using Aura.Core.Library;
using Aura.Core.Storage;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ClipQueryTests
{
    private const long Mb = 1024L * 1024L;
    private static readonly DateTime Today = new(2026, 12, 25);

    private static ClipQueryFields Video(string game, string name, long sizeMb, DateTime localCreated, TimeSpan? duration = null, string? resolution = null) =>
        new(name, game, name + ".mp4", localCreated, sizeMb * Mb, IsScreenshot: false, IsProtected: false, duration, resolution);

    private static ClipQueryFields Shot(string game, string name, long sizeMb, DateTime localCreated) =>
        new(name, game, name + ".png", localCreated, sizeMb * Mb, IsScreenshot: true, IsProtected: false, Duration: null, Resolution: null);

    private static ClipQueryFields Gif(string game, string name, long sizeMb, DateTime localCreated) =>
        new(name, game, name + ".gif", localCreated, sizeMb * Mb, IsScreenshot: false, IsProtected: false, Duration: null, Resolution: null, IsGif: true);

    private static List<ClipQueryFields> Apply(IEnumerable<ClipQueryFields> items, ClipFilter filter) =>
        ClipQuery.Apply(items, filter, static x => x, Today);

    [Fact]
    public void Resolution_filter_accepts_height_and_common_dimension_separators()
    {
        var clips = new[]
        {
            Video("Game", "match", 3, Today, resolution: "1920×1080"),
            Video("Game", "other", 3, Today, resolution: "1080×1920")
        };
        foreach (string query in new[] { "1080p", "1080P", "1920x1080", "1920 X 1080", "1920×1080", "1920х1080" })
        {
            Assert.True(ClipQuery.MayMatchResolution(query));
            Assert.Equal("match", Assert.Single(Apply(clips, new(Query: query))).Title);
        }
        Assert.False(ClipQuery.MayMatchResolution("Game 2"));
    }

    [Fact]
    public void Filters_by_date_ranges()
    {
        var items = new[]
        {
            Video("CS2", "today", 20, Today.AddHours(12)),
            Video("CS2", "week", 20, Today.AddDays(-6)),
            Video("CS2", "month", 20, Today.AddDays(-20)),
            Video("CS2", "year", 20, Today.AddDays(-200)),
            Video("CS2", "old", 20, Today.AddDays(-400)),
        };

        Assert.Equal(["today"], Apply(items, new(Date: ClipDateFilter.Today)).Select(i => i.Title));
        Assert.Equal(["today", "week"], Apply(items, new(Date: ClipDateFilter.Last7Days)).Select(i => i.Title));
        Assert.Equal(["today", "week", "month"], Apply(items, new(Date: ClipDateFilter.Last30Days)).Select(i => i.Title));
        Assert.Equal(["today", "week", "month", "year"], Apply(items, new(Date: ClipDateFilter.LastYear)).Select(i => i.Title));
    }

    [Fact]
    public void Filters_by_size_ranges()
    {
        var items = new[]
        {
            Video("CS2", "tiny", 8, Today),
            Video("CS2", "medium", 50, Today),
            Video("CS2", "large", 250, Today),
            Video("CS2", "huge", 900, Today),
        };

        Assert.Equal(["tiny"], Apply(items, new(Size: ClipSizeFilter.UpTo10Mb)).Select(i => i.Title));
        Assert.Equal(["medium"], Apply(items, new(Size: ClipSizeFilter.From10To100Mb)).Select(i => i.Title));
        Assert.Equal(["large"], Apply(items, new(Size: ClipSizeFilter.From100To500Mb)).Select(i => i.Title));
        Assert.Equal(["huge"], Apply(items, new(Size: ClipSizeFilter.Over500Mb)).Select(i => i.Title));
    }

    [Fact]
    public void Filters_by_duration_excludes_screenshots_and_keeps_unloaded_videos()
    {
        var items = new[]
        {
            Video("CS2", "short", 10, Today, TimeSpan.FromSeconds(25)),
            Video("CS2", "mid", 10, Today, TimeSpan.FromSeconds(90)),
            Video("CS2", "long", 10, Today, TimeSpan.FromMinutes(5)),
            Video("CS2", "unknown", 10, Today, duration: null),
            Shot("CS2", "shot", 2, Today),
        };

        Assert.Equal(["short", "unknown"], Apply(items, new(Duration: ClipDurationFilter.UpTo30s)).Select(i => i.Title));
        Assert.Equal(["mid", "unknown"], Apply(items, new(Duration: ClipDurationFilter.From30sTo2m)).Select(i => i.Title));
        Assert.Equal(["long", "unknown"], Apply(items, new(Duration: ClipDurationFilter.Over2m)).Select(i => i.Title));
    }

    [Fact]
    public void Search_matches_title_game_filename_and_resolution()
    {
        var items = new[]
        {
            Video("CS2", "clutch", 10, Today, resolution: "2560×1440"),
            Shot("Valorant", "ace_frame", 2, Today),
        };

        Assert.Single(Apply(items, new(Query: "1440")));
        Assert.Single(Apply(items, new(Query: ".png")));
        Assert.Single(Apply(items, new(Query: "valorant")));
        Assert.Single(Apply(items, new(Query: "clutch")));
    }

    [Fact]
    public void HasActiveFilters_tracks_non_default_state()
    {
        Assert.False(new ClipFilter().HasActiveFilters);
        Assert.True(new ClipFilter(Date: ClipDateFilter.Today).HasActiveFilters);
        Assert.True(new ClipFilter(Size: ClipSizeFilter.UpTo10Mb).HasActiveFilters);
        Assert.True(new ClipFilter(Duration: ClipDurationFilter.Over2m).HasActiveFilters);
        Assert.True(new ClipFilter(Query: "cs2").HasActiveFilters);
    }

    [Fact]
    public void Gif_is_included_in_library_and_excluded_from_screenshots_and_duration_filters()
    {
        Assert.True(ClipIndex.IsLibraryFile(@"C:\Videos\CS2\clutch.gif"));

        var items = new[]
        {
            Video("CS2", "clip", 15, Today, TimeSpan.FromSeconds(20)),
            Shot("CS2", "shot", 2, Today),
            Gif("CS2", "loop", 4, Today),
        };

        Assert.Equal(["clip", "shot", "loop"], Apply(items, new(Type: ClipTypeFilter.All)).Select(i => i.Title));
        Assert.Equal(["clip", "loop"], Apply(items, new(Type: ClipTypeFilter.Clips)).Select(i => i.Title));
        Assert.Equal(["shot"], Apply(items, new(Type: ClipTypeFilter.Screenshots)).Select(i => i.Title));
        Assert.Equal(["clip"], Apply(items, new(Duration: ClipDurationFilter.UpTo30s)).Select(i => i.Title));
    }
}
