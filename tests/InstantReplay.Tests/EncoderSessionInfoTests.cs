using Aura.Core.Encoding;
using Aura.Core.Settings;
using Xunit;

namespace InstantReplay.Tests;

public sealed class EncoderSessionInfoTests
{
    private static NvencSession.Config Make(BitrateMode mode, int height = 1440, int fps = 60,
        VideoCodec codec = VideoCodec.HEVC, Func<string, string?>? env = null) =>
        NvencSession.ConfigFor(codec, height * 16 / 9, height, fps, 30_000_000,
            tenBit: codec != VideoCodec.H264, mode, env ?? (_ => null));

    [Theory]
    [InlineData(1080, 60, 5, 2, 1, 1)]
    [InlineData(1440, 30, 5, 2, 1, 1)]
    [InlineData(1440, 60, 4, 0, 0, 0)]
    [InlineData(1080, 120, 4, 0, 0, 0)]
    [InlineData(2160, 60, 4, 0, 0, 0)]
    [InlineData(2160, 120, 3, 0, 0, 0)]
    public void Both_modes_use_the_same_tools_for_a_given_pixel_rate(int height, int fps, int preset,
        int bFrames, int multipass, int aq)
    {
        foreach (var mode in new[] { BitrateMode.Quality, BitrateMode.Economy })
        {
            var c = Make(mode, height, fps);
            Assert.Equal((preset, bFrames, multipass, aq, 0, 0, 8, fps * 2),
                (c.Preset, c.BFrames, c.Multipass, c.SpatialAq, c.TemporalAq, c.Lookahead, c.BufferCount, c.GopLength));
        }
    }

    [Theory]
    [InlineData(2430, 5, 1, 2)]
    [InlineData(2432, 4, 0, 0)]
    [InlineData(2434, 4, 0, 0)]
    public void Exact_pixel_rate_boundary_agrees_with_pool_size_and_CQ_calibration(int width, int preset, int aq, int b)
    {
        foreach (var mode in new[] { BitrateMode.Quality, BitrateMode.Economy })
        {
            var c = NvencSession.ConfigFor(VideoCodec.HEVC, width, 1440, 60, 30_000_000, true, mode, _ => null);
            Assert.Equal((preset, aq, b, aq), (c.Preset, c.SpatialAq, c.BFrames, c.Multipass));
            Assert.Equal(preset == 5, NvencSession.UsesExtras(width, 1440, 60));
        }
    }

    [Fact]
    public void Invalid_developer_overrides_do_not_produce_unsigned_depth_or_mixed_profiles()
    {
        var c = Make(BitrateMode.Quality, 1080, env: name => name.EndsWith("MULTIPASS") ? "9" : "-1");
        Assert.Equal((0, 2, 1), (c.Lookahead, c.BFrames, c.Multipass));
        var manual = Make(BitrateMode.Quality, 1440, env: _ => "1");
        Assert.Equal((1, 1, 1), (manual.Lookahead, manual.BFrames, manual.Multipass));
    }

    [Fact]
    public void Sps_is_separate_from_the_preset_and_missing_headers_are_not_invented()
    {
        var c = Make(BitrateMode.Quality, codec: VideoCodec.H264);
        var info = EncoderSessionInfo.Direct(c, default, BitrateMode.Quality, false, "test");
        Assert.Null(info.WithSequenceHeader([0, 0, 1, 0x67, 100]).SpsProfile);
        Assert.Null(info.WithSequenceHeader(null).SpsProfile);
        var high = info.WithSequenceHeader([0, 0, 0, 1, 0x67, 100, 0, 41, 0x80]);
        Assert.Equal("High", high.SpsProfile);
        Assert.Equal("preset", high.Profile);
        var hevc = EncoderSessionInfo.Direct(Make(BitrateMode.Quality),
            new NvencSession.Applied { TenBit = 1 }, BitrateMode.Quality, false, "test");
        Assert.Equal("Main10", hevc.WithSequenceHeader([0, 0, 1, 0x42, 1, 1, 2, 0x20]).SpsProfile);
        Assert.Null(hevc.WithSequenceHeader([0, 0, 1, 0x40, 1, 1, 2, 0x20]).SpsProfile);
    }

    [Fact]
    public void A_busy_encoder_can_retry_only_after_releasing_the_input()
    {
        Assert.True(NvencSession.IsTransient(NvencSession.StatusEncoderBusy));
        Assert.Equal(1001, NvencSession.StatusUnmapFailed);
        Assert.False(NvencSession.IsTransient(NvencSession.StatusUnmapFailed));
        Assert.Contains("nvEncUnmapInputResource", NvencSession.StatusName(NvencSession.StatusUnmapFailed));
    }

    [Fact]
    public void Selection_changes_rc_not_preset_or_hq_tuning()
    {
        var applied = new NvencSession.Applied { TenBit = 1, BufferCount = 8 };
        var q = EncoderSessionInfo.Direct(Make(BitrateMode.Quality), applied, BitrateMode.Quality, false, "test");
        var e = EncoderSessionInfo.Direct(Make(BitrateMode.Economy), applied, BitrateMode.Economy, false, "test");
        Assert.Equal("VBR-CQ", q.RateControl);
        Assert.Equal("CBR", e.RateControl);
        Assert.Equal("Main10", q.Profile);
        Assert.Equal("HQ", e.Nvenc!.Tuning);
        Assert.Equal(e.Nvenc.Tuning, q.Nvenc!.Tuning);
        Assert.Equal(e.Nvenc.Preset, q.Nvenc.Preset);
        Assert.Equal(30_000_000, q.RequestedBps);
        Assert.Equal((0, 60_000_000, 60_000_000), (q.Nvenc.AverageBps, q.Nvenc.MaxBps, q.Nvenc.VbvBits));
        Assert.Equal((30_000_000, 30_000_000, 30_000_000), (e.Nvenc.AverageBps, e.Nvenc.MaxBps, e.Nvenc.VbvBits));
        Assert.Equal(25.41015625, q.Nvenc.TargetQuality!.Value);
        Assert.Null(e.Nvenc.TargetQuality);
    }

    [Fact]
    public void Failed_retry_features_and_unsupported_depth_do_not_leak_into_display()
    {
        var c = Make(BitrateMode.Quality, 1080, env: n => n == "AURA_NVENC_LOOKAHEAD" ? "16" : null);
        Assert.Equal((2, 16, 1, 1), (c.BFrames, c.Lookahead, c.Multipass, c.TenBit));
        var applied = new NvencSession.Applied { BFrames = 1, BufferCount = 9, SpatialAq = 1 };
        var s = EncoderSessionInfo.Direct(c, applied, BitrateMode.Quality, true, "test");
        Assert.Equal("NVENC-host", s.Backend);
        Assert.Equal("Main", s.Profile);
        Assert.Equal(8, s.Bits);
        Assert.Contains("8 бит", s.Label);
        Assert.Equal((1, 0, 0, 9), (s.Nvenc!.BFrames, s.Nvenc.Lookahead, s.Nvenc.Multipass, s.Nvenc.Buffers));
        var rejected = s.AfterReconfigure(2, false, -8);
        Assert.Equal((0, true, 1, 0), (rejected.Nvenc!.Multipass, rejected.Nvenc.SpatialAq,
            rejected.Nvenc.RejectedChanges, rejected.Nvenc.AcceptedChanges));
        var accepted = rejected.AfterReconfigure(1, false, 0);
        Assert.Equal((1, false, 1, 1), (accepted.Nvenc!.Multipass, accepted.Nvenc.SpatialAq,
            accepted.Nvenc.RejectedChanges, accepted.Nvenc.AcceptedChanges));
        Assert.True(s.Nvenc.SpatialAq);
    }

    [Theory]
    [InlineData(null, "RC ?")]
    [InlineData(0, "CBR")]
    [InlineData(3, "RC 3")]
    public void Windows_fallback_does_not_claim_NVENC_quality_or_ten_bit(int? actual, string rc)
    {
        var s = EncoderSessionInfo.Windows(VideoCodec.HEVC, false, 2560, 1440, 60, BitrateMode.Quality,
            30_000_000, (uint?)actual, "NVIDIA");
        Assert.Equal("Quality", s.RequestedMode);
        Assert.Null(s.Nvenc);
        Assert.Equal("MFT", s.Backend);
        Assert.Equal(rc, s.RateControl);
        Assert.DoesNotContain("10 бит", s.Label);
        Assert.DoesNotContain("NVENC", s.Label);
        Assert.DoesNotContain("CQ", s.Label);
    }

    [Fact]
    public void Active_adapter_is_not_inferred_from_the_discrete_GPU_in_the_hardware_list()
    {
        var active = EncoderSessionInfo.Windows(VideoCodec.HEVC, false, 2560, 1440, 60,
            BitrateMode.Quality, 30_000_000, 0, "AMD Radeon Graphics");
        var other = active.LabelFor("NVIDIA GeForce RTX 3070", "555.00");
        Assert.DoesNotContain("555.00", other);
        Assert.Contains("AMD Radeon Graphics", other);
        Assert.Contains("MFT", other);
        Assert.Contains("1.2.3", active.LabelFor(" amd RADEON graphics ", "1.2.3"));
        Assert.False((active with { Adapter = "" }).MatchesAdapter(""));
        Assert.DoesNotContain("555.00", (active with { Adapter = "" }).LabelFor(null, "555.00"));
    }

    [Theory]
    [InlineData(false, 5_529_600)]
    [InlineData(true, 11_059_200)]
    public void Packed_texture_size_uses_negotiated_depth_for_both_paths(bool ten, long bytes)
    {
        var mft = EncoderSessionInfo.Windows(VideoCodec.HEVC, ten, 2560, 1440, 60,
            BitrateMode.Quality, 30_000_000, 0, "test");
        var direct = EncoderSessionInfo.Direct(Make(BitrateMode.Quality),
            new NvencSession.Applied { TenBit = ten ? 1 : 0 }, BitrateMode.Quality, false, "test");
        Assert.Equal(bytes, mft.PackedTextureBytes);
        Assert.Equal(bytes, direct.PackedTextureBytes);
    }

    [Fact]
    public void Native_calls_keep_separate_wall_times_and_never_invent_zero_for_missing_samples()
    {
        var times = new NvencCallTimes();
        long second = System.Diagnostics.Stopwatch.Frequency;
        times.Copy(100, 100 + second / 10, 100 + second / 10 + second / 50);
        times.Submit(-1, -1);
        times.Submit(second / 20, -1);
        times.Submit(0, second / 5);
        var s = times.Take();
        Assert.Equal(100, s.DeviceWait.Max, 3);
        Assert.Equal(20, s.Copy.Max, 3);
        Assert.Equal(2, s.Map.Count);
        Assert.Equal(50, s.Map.Max, 3);
        Assert.Equal(1, s.Picture.Count);
        Assert.Equal(200, s.Picture.P95, 3);
        Assert.Equal(0, times.Take().Map.Count);
    }

    [Fact]
    public void Av1_never_claims_calibrated_cq_and_avc_profile_is_left_to_preset()
    {
        var applied = new NvencSession.Applied { BufferCount = 8 };
        var av1 = EncoderSessionInfo.Direct(Make(BitrateMode.Quality, codec: VideoCodec.AV1),
            applied, BitrateMode.Quality, false, "test");
        Assert.Equal("CBR", av1.RateControl);
        Assert.Null(av1.Nvenc!.TargetQuality);
        var avc = EncoderSessionInfo.Direct(Make(BitrateMode.Quality, codec: VideoCodec.H264),
            applied, BitrateMode.Quality, false, "test");
        Assert.Equal("H264", avc.Codec);
        Assert.Equal("preset", avc.Profile);
        Assert.Equal(8, avc.Bits);
    }
}
