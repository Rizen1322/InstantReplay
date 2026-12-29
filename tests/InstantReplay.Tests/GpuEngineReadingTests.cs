using Aura.Core.Engine;
using Aura.Core.Hardware;
using Xunit;

namespace InstantReplay.Tests;

public sealed class GpuEngineReadingTests
{
    [Theory]
    [InlineData(5, 95, false)]
    [InlineData(95, 5, true)]
    public void Stall_policy_uses_recording_adapter_only(double active, double other, bool starving)
    {
        const long luid = unchecked((long)0x89abcdef12345678);
        var reading = GpuEngineReading.From(new()
        {
            ["luid_0x89abcdef_0x12345678_phys_1_eng_0_engtype_3D"] = active,
            ["luid_0x89abcdef_0x12345679_phys_0_eng_0_engtype_3D"] = other
        }, luid);
        Assert.Equal(active, reading.AdapterPeak);
        Assert.Equal(95, reading.SystemPeak);
        Assert.Equal(starving, EncoderStallPolicy.IsStarved(0, reading.AdapterPeak ?? -1));
    }

    [Fact]
    public void Missing_adapter_error_and_zero_are_distinct()
    {
        string engine = GpuEngineReading.AdapterName(10) + "0_eng_1_engtype_3D";
        var first = GpuEngineReading.From(new() { [engine] = 97 }, 10);
        var missing = first.Accumulate(GpuEngineReading.From(new() { [engine] = 95 }, 20));
        Assert.False(missing.Failed);
        Assert.Null(missing.AdapterPeak);
        Assert.Equal(97, missing.SystemPeak);
        Assert.Null(GpuEngineReading.From(new() { [engine] = 95 }, null).AdapterPeak);
        var error = first.Accumulate(GpuEngineReading.Error);
        Assert.True(error.Failed);
        Assert.Null(error.AdapterPeak);
        var zero = error.Accumulate(GpuEngineReading.From(new() { [engine] = 0 }, 10));
        Assert.False(zero.Failed);
        Assert.Equal(0, zero.AdapterPeak);
    }
}
