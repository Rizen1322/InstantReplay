using Aura.Core.Buffering;
using Xunit;

namespace InstantReplay.Tests;

public sealed class ReplayMemoryPlanTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void Budget_matches_real_aac_rings_including_the_shared_game_track(bool game, bool mic, bool mixed)
    {
        var plan = new ReplayMemoryPlan(game, mic, mixed);
        var audio = new ReplayAudioBuffer();
        audio.Allocate(120, game, mic, mixed);
        Assert.Equal(audio.CapacityBytes, plan.AudioBytes(120, includeSnapshot: false));
        long ticks = (120 + ReplayVideoBuffer.SlackSeconds) * TimeSpan.TicksPerSecond;
        long expectedCopy = 0;
        if (game || mic && mixed) expectedCopy += ReplayAudioBuffer.TrackCapacityBytes(ReplayAudioBuffer.StereoBitrate, ticks);
        if (mic && !mixed) expectedCopy += ReplayAudioBuffer.TrackCapacityBytes(ReplayAudioBuffer.MonoBitrate, ticks);
        Assert.Equal(audio.CapacityBytes + expectedCopy, plan.AudioBytes(120, includeSnapshot: true));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    [InlineData(20, false)]
    [InlineData(150, false)]
    [InlineData(200, true)]
    public void Full_video_and_first_aac_snapshot_fit_the_same_two_gib_budget(int mbps, bool mixed)
    {
        const long cap = 2L << 30;
        var plan = new ReplayMemoryPlan(true, true, mixed);
        long rate = mbps * 1_000_000L;
        int seconds = plan.MaximumSeconds(rate, false, cap);
        long Total(int s) => ReplayVideoBuffer.AllocatedCapacityBytes(rate, s) + plan.AudioBytes(s, true);
        Assert.InRange(seconds, 5, 1800);
        Assert.True(Total(seconds) <= cap);
        if (seconds < 1800) Assert.True(Total(seconds + 1) > cap);
        if (mbps == 5)
        {
            Assert.True(Total(1649) > cap);
            Assert.True(seconds < 1649);
            Assert.Equal(1800, plan.MaximumSeconds(rate, true, cap));
        }
    }
}
