using Aura.Core.Tools;
using Xunit;

namespace InstantReplay.Tests;

public sealed class VideoInfoCacheTests
{
    private static readonly VideoFileInfo Info = new(TimeSpan.FromSeconds(1), 1280, 720, 60, 2);
    private static readonly DateTime Stamp = DateTime.UnixEpoch;

    [Fact]
    public void Repeated_paths_refresh_recency_and_overwrites_do_not_take_extra_slots()
    {
        var cache = new VideoInfoCache(2);
        cache.Store("source.mp4", 100, Stamp, Info);
        cache.Store("b.mp4", 100, Stamp, Info);
        Assert.Same(Info, cache.Get("Source.MP4", 100, Stamp));
        cache.Store("temporary.mp4", 100, Stamp, Info);
        Assert.Null(cache.Get("b.mp4", 100, Stamp));
        var replaced = Info with { Fps = 30 };
        cache.Store("SOURCE.mp4", 101, Stamp, replaced);
        Assert.Same(Info, cache.Get("temporary.mp4", 100, Stamp));
        Assert.Same(replaced, cache.Get("source.mp4", 101, Stamp));
        Assert.Null(cache.Get("source.mp4", 100, Stamp));
        Assert.Null(cache.Get("temporary.mp4", 100, Stamp.AddTicks(1)));
    }

    [Fact]
    public void Concurrent_parses_of_many_temporary_paths_stay_bounded()
    {
        const int capacity = 32;
        var cache = new VideoInfoCache(capacity);
        Parallel.For(0, 10_000, i =>
        {
            string path = $"{i}.mp4";
            cache.Store(path, i, Stamp, Info);
            _ = cache.Get(path, i, Stamp);
        });
        Assert.Equal(capacity, Enumerable.Range(0, 10_000).Count(i => cache.Get($"{i}.mp4", i, Stamp) is not null));
    }
}
