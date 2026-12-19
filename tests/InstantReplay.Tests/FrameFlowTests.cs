using Aura.Core.Engine;
using Xunit;

namespace InstantReplay.Tests;

public sealed class FrameFlowTests
{
    [Fact]
    public void Unavailable_gpu_counter_is_different_from_a_measured_idle_engine()
    {
        Assert.Null(Aura.Core.Hardware.GpuEngineLoad.Busiest(IntPtr.Zero));
        Assert.Equal("н/д", Aura.Core.Hardware.GpuEngineLoad.PercentOrUnknown(null));
        Assert.Equal("н/д", Aura.Core.Hardware.GpuEngineLoad.PercentOrUnknown(double.NaN));
        Assert.Equal("0%", Aura.Core.Hardware.GpuEngineLoad.PercentOrUnknown(0));
        Assert.Equal("95%", Aura.Core.Hardware.GpuEngineLoad.PercentOrUnknown(95));
    }

    [Fact]
    public void Source_refresh_skips_and_static_repeats_are_not_confirmed_drops()
    {
        var flow = new FrameFlow(0, 144, 60, 60, 0, 12, 0, 0, 10, 0, 0);
        Assert.False(flow.CapturePressure);
        Assert.False(flow.EncoderPressure);
        Assert.Contains("повторов 12", flow.EncoderNote);
    }

    [Fact]
    public void Queue_pressure_before_conversion_and_late_arrivals_stay_visible_even_at_sixty_fps()
    {
        var flow = new FrameFlow(0, 60, 60, 60, 0, 5, 0, 3, 0, 2, 0);
        Assert.True(flow.CapturePressure);
        Assert.True(flow.EncoderPressure);
        Assert.Contains("занята 3", flow.CaptureNote);
        Assert.Contains("опоздали 2", flow.EncoderNote);
    }

    [Fact]
    public void No_slot_does_not_double_count_and_a_rebuilt_pipeline_resets_the_baseline()
    {
        var prev = new FrameFlow(1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 1);
        var current = prev with { Received = 5, BrokerNoSlot = 1, Dropped = 4, EncoderNoSlot = 3 };
        var delta = current.Since(prev)!.Value;
        Assert.Equal(3, delta.Dropped);
        Assert.Equal(2, delta.EncoderNoSlot);
        Assert.True(delta.CapturePressure);
        Assert.Equal("потери 3", delta.EncoderNote);
        Assert.Null(prev.Since(current));
        Assert.Null((current with { Generation = 2 }).Since(prev));
    }
}
