using Aura.Core.Capture;
using Xunit;

namespace InstantReplay.Tests;

public sealed class CaptureResourcePairTests
{
    private sealed class Resource : IDisposable
    {
        public int Releases;
        public void Dispose() => Assert.Equal(1, ++Releases);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Failed_resize_keeps_old_pair_and_allows_retry_in_both_directions(int failAt)
    {
        var resources = new List<Resource>();
        CaptureResourcePair<Resource, Resource>? current = null;
        Resource Make(int step, int fail)
        {
            if (step == fail) throw new InvalidOperationException();
            var value = new Resource();
            resources.Add(value);
            return value;
        }

        void Resize(int width, int fail = 0)
        {
            if (current?.Matches(width, 10) == true) return;
            CaptureResourcePair<Resource, Resource>.Replace(ref current, width, 10,
                () => Make(1, fail), _ => Make(2, fail));
        }

        Resize(10);
        var original = current!;
        Assert.Throws<InvalidOperationException>(() => Resize(20, failAt));
        Resize(10);
        Assert.Same(original, current);
        Assert.Equal(0, original.Source.Releases);
        Assert.Equal(0, original.Dependent.Releases);
        if (failAt == 2) Assert.Equal(1, resources[^1].Releases);
        Resize(20);
        Assert.True(current!.Matches(20, 10));
        Resize(10);
        Assert.True(current!.Matches(10, 10));
        current.Dispose();
        Assert.Equal(5 + failAt, resources.Count);
        Assert.All(resources, item => Assert.Equal(1, item.Releases));
    }
}
