using Aura.Core.Capture;
using Xunit;

namespace InstantReplay.Tests;

public sealed class CaptureHealthPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 11, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Desktop_not_ready_does_not_quarantine_backends_or_consume_switch_budget()
    {
        var policy = new CaptureHealthPolicy();
        for (int i = 0; i < 60; i++)
            Assert.True(policy.TryStartupFallback(CaptureBackend.Wgc, CaptureBackend.DesktopDuplication,
                Now.AddSeconds(i * 2), temporary: true));
        Assert.True(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(2)));
        Assert.True(policy.CanUse(CaptureBackend.DesktopDuplication, Now.AddMinutes(2)));
        Assert.True(policy.TryRecordSwitch(Now.AddMinutes(2)));
        Assert.True(policy.TryRecordSwitch(Now.AddMinutes(2)));
        Assert.False(policy.TryRecordSwitch(Now.AddMinutes(2)));
    }

    [Fact]
    public void Persistent_startup_failure_still_quarantines_the_failed_backend()
    {
        var policy = new CaptureHealthPolicy();
        Assert.True(policy.TryStartupFallback(CaptureBackend.Wgc, CaptureBackend.DesktopDuplication, Now, temporary: false));
        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now));
    }

    [Fact]
    public void OneBadWgcSecondDoesNotSwitch()
    {
        var policy = new CaptureHealthPolicy();

        Assert.False(policy.Observe(StarvedWgc(), Now).SwitchBackend);
    }

    [Fact]
    public void Stable_30_fps_game_at_240_fps_does_not_trigger_recovery()
    {
        var policy = new CaptureHealthPolicy();
        var sample = StarvedWgc() with
        {
            TargetFps = 240, RefreshHz = 144, FramesReceived = 30, FramesEncoded = 240, FramesDuplicated = 210
        };
        for (int i = 0; i < 60; i++)
            Assert.False(policy.Observe(sample, Now.AddSeconds(i)).SwitchBackend);
    }

    [Fact]
    public void Stable_low_refresh_or_low_input_during_warmup_establishes_its_own_cadence()
    {
        var policy = new CaptureHealthPolicy();
        for (int i = 0; i < 20; i++)
            Assert.False(policy.Observe(StarvedWgc() with { RefreshHz = 30 }, Now.AddSeconds(i)).SwitchBackend);
        policy.BeginSession();
        policy.Observe(StarvedWgc() with { Uptime = TimeSpan.FromSeconds(4) }, Now);
        for (int i = 0; i < 20; i++)
            Assert.False(policy.Observe(StarvedWgc(), Now.AddSeconds(i + 1)).SwitchBackend);
    }

    [Fact]
    public void A_collapse_from_144_to_two_fps_with_healthy_output_still_switches()
    {
        var policy = new CaptureHealthPolicy();
        var sample = StarvedWgc() with
        {
            TargetFps = 240, RefreshHz = 144, FramesReceived = 144, FramesEncoded = 240, FramesDuplicated = 96
        };
        for (int i = 0; i < 10; i++) policy.Observe(sample, Now.AddSeconds(i));
        sample = sample with { FramesReceived = 2, FramesDuplicated = 238 };
        for (int i = 10; i < 20; i++)
            Assert.Equal(i == 19, policy.Observe(sample, Now.AddSeconds(i)).SwitchBackend);
    }

    [Fact]
    public void TenStarvedWgcSecondsInGameSwitchToDda()
    {
        var policy = new CaptureHealthPolicy();
        CaptureHealthDecision decision = default;

        for (int i = 0; i < 10; i++)
            decision = policy.Observe(StarvedWgc(), Now.AddSeconds(i));

        Assert.True(decision.SwitchBackend);
        Assert.Contains("10", decision.Reason);
    }

    [Fact]
    public void StaticDesktopResetsStarvationStreak()
    {
        var policy = new CaptureHealthPolicy();
        for (int i = 0; i < 9; i++) policy.Observe(StarvedWgc(), Now.AddSeconds(i));

        policy.Observe(StarvedWgc() with { GameForeground = false }, Now.AddSeconds(9));

        Assert.False(policy.Observe(StarvedWgc(), Now.AddSeconds(10)).SwitchBackend);
    }

    [Fact]
    public void EncoderStarvationDoesNotBlameCapture()
    {
        var policy = new CaptureHealthPolicy();
        var sample = StarvedWgc() with { FramesEncoded = 30, FramesDuplicated = 20 };

        CaptureHealthDecision decision = default;
        for (int i = 0; i < 20; i++) decision = policy.Observe(sample, Now.AddSeconds(i));

        Assert.False(decision.SwitchBackend);
    }

    [Fact]
    public void WarmupSamplesDoNotCount()
    {
        var policy = new CaptureHealthPolicy();
        var warmup = StarvedWgc() with { Uptime = TimeSpan.FromSeconds(9) };

        for (int i = 0; i < 20; i++)
            Assert.False(policy.Observe(warmup, Now.AddSeconds(i)).SwitchBackend);
    }

    [Fact]
    public void DdaLowFrameRateDoesNotTriggerSoftSwitch()
    {
        var policy = new CaptureHealthPolicy();
        var sample = StarvedWgc() with { Backend = CaptureBackend.DesktopDuplication };

        CaptureHealthDecision decision = default;
        for (int i = 0; i < 20; i++) decision = policy.Observe(sample, Now.AddSeconds(i));

        Assert.False(decision.SwitchBackend);
    }

    [Fact]
    public void FiveFrozenDdaSecondsInGameTriggerSoftSwitch()
    {
        var policy = new CaptureHealthPolicy();
        CaptureHealthDecision decision = default;

        for (int i = 0; i < 5; i++)
            decision = policy.Observe(FrozenDda(), Now.AddSeconds(i));

        Assert.True(decision.SwitchBackend);
        Assert.Contains("DDA", decision.Reason);
    }

    [Fact]
    public void FrozenDdaOnStaticDesktopDoesNotSwitch()
    {
        var policy = new CaptureHealthPolicy();
        CaptureHealthDecision decision = default;

        for (int i = 0; i < 20; i++)
            decision = policy.Observe(
                FrozenDda() with { GameForeground = false }, Now.AddSeconds(i));

        Assert.False(decision.SwitchBackend);
    }

    [Fact]
    public void BackendFailureQuarantinesForTenMinutes()
    {
        var policy = new CaptureHealthPolicy();
        policy.Quarantine(CaptureBackend.Wgc, Now, CaptureQuarantine.Transient);

        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(9)));
        Assert.True(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(10)));
    }

    [Fact]
    public void SoftWgcFailureQuarantinesForProcessSession()
    {
        var policy = new CaptureHealthPolicy();
        policy.Quarantine(CaptureBackend.Wgc, Now, CaptureQuarantine.ProcessSession);

        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddDays(30)));
    }

    [Fact]
    public void ThirdSwitchWithinTenMinutesIsRejected()
    {
        var policy = new CaptureHealthPolicy();

        Assert.True(policy.TryRecordSwitch(Now));
        Assert.True(policy.TryRecordSwitch(Now.AddMinutes(1)));
        Assert.False(policy.TryRecordSwitch(Now.AddMinutes(2)));
        Assert.True(policy.TryRecordSwitch(Now.AddMinutes(11)));
    }

    [Fact]
    public void BackendUnavailableSelectsAlternativeAndQuarantinesFailedBackend()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.Wgc, CaptureFailureKind.BackendUnavailable,
            backendForced: false, Now);

        Assert.Equal(CaptureBackend.DesktopDuplication, selected);
        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(1)));
    }

    [Fact]
    public void DeviceLossRebuildsSameBackendWithoutQuarantine()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.Wgc, CaptureFailureKind.DeviceLost,
            backendForced: false, Now);

        Assert.Equal(CaptureBackend.Wgc, selected);
        Assert.True(policy.CanUse(CaptureBackend.Wgc, Now));
    }

    [Fact]
    public void DeviceLossReturnsToConfiguredPreferredBackend()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.DesktopDuplication, CaptureFailureKind.DeviceLost,
            backendForced: false, Now, preferredBackend: CaptureBackend.Wgc);

        Assert.Equal(CaptureBackend.Wgc, selected);
        Assert.True(policy.CanUse(CaptureBackend.DesktopDuplication, Now));
    }

    [Fact]
    public void CaptureFormatChangeRebuildsSameBackendWithoutQuarantine()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.DesktopDuplication, CaptureFailureKind.CaptureFormatChanged,
            backendForced: false, Now);

        Assert.Equal(CaptureBackend.DesktopDuplication, selected);
        Assert.True(policy.CanUse(CaptureBackend.DesktopDuplication, Now));
    }

    [Fact]
    public void DiagnosticOverrideNeverChangesBackend()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.Wgc, CaptureFailureKind.BackendUnavailable,
            backendForced: true, Now);

        Assert.Equal(CaptureBackend.Wgc, selected);
    }

    [Fact]
    public void SoftStallSelectsAlternativeAndQuarantinesWgcWithEscalation()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend selected = policy.SelectAfterFailure(
            CaptureBackend.Wgc, CaptureFailureKind.BackendStalled,
            backendForced: false, Now);

        Assert.Equal(CaptureBackend.DesktopDuplication, selected);
        // Первый раз: 15 минут, а не до конца сеанса
        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(14)));
        Assert.True(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(16)));

        // Второй раз: час
        policy.SelectAfterFailure(CaptureBackend.Wgc, CaptureFailureKind.BackendStalled,
                                  backendForced: false, Now.AddMinutes(20));
        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(70)));
        Assert.True(policy.CanUse(CaptureBackend.Wgc, Now.AddMinutes(81)));

        // Третий: до конца сеанса
        policy.SelectAfterFailure(CaptureBackend.Wgc, CaptureFailureKind.BackendStalled,
                                  backendForced: false, Now.AddMinutes(90));
        Assert.False(policy.CanUse(CaptureBackend.Wgc, Now.AddDays(30)));
    }

    [Fact]
    public void DdaStallCanUseQuarantinedWgcOnceWithoutPingPong()
    {
        var policy = new CaptureHealthPolicy();

        CaptureBackend afterWgcStall = policy.SelectAfterFailure(
            CaptureBackend.Wgc, CaptureFailureKind.BackendStalled,
            backendForced: false, Now);
        CaptureBackend afterDdaStall = policy.SelectAfterFailure(
            afterWgcStall, CaptureFailureKind.BackendStalled,
            backendForced: false, Now.AddMinutes(1));
        CaptureBackend afterSecondWgcStall = policy.SelectAfterFailure(
            afterDdaStall, CaptureFailureKind.BackendStalled,
            backendForced: false, Now.AddMinutes(2));

        Assert.Equal(CaptureBackend.DesktopDuplication, afterWgcStall);
        Assert.Equal(CaptureBackend.Wgc, afterDdaStall);
        Assert.Equal(CaptureBackend.Wgc, afterSecondWgcStall);
    }

    [Fact]
    public void SlowGameAtThirtyThreeFpsIsNotStarvation()
    {
        var policy = new CaptureHealthPolicy();
        var slowGame = StarvedWgc() with { FramesReceived = 33, FramesDuplicated = 27 };
        for (int i = 0; i < 60; i++)
            Assert.False(policy.Observe(slowGame, Now.AddSeconds(i)).SwitchBackend);
    }

    private static CaptureHealthSample StarvedWgc() => new(
        Backend: CaptureBackend.Wgc,
        TargetFps: 60,
        FramesReceived: 10,
        FramesEncoded: 55,
        FramesDuplicated: 25,
        GameForeground: true,
        Uptime: TimeSpan.FromSeconds(20));

    private static CaptureHealthSample FrozenDda() => new(
        Backend: CaptureBackend.DesktopDuplication,
        TargetFps: 60,
        FramesReceived: 0,
        FramesEncoded: 60,
        FramesDuplicated: 59,
        GameForeground: true,
        Uptime: TimeSpan.FromSeconds(20));

    [Fact]
    public void Repeated_starvation_switches_wait_longer_each_time()
    {
        var policy = new CaptureHealthPolicy();
        int FirstSwitch(DateTimeOffset start)
        {
            for (int i = 1; i <= 700; i++)
                if (policy.Observe(StarvedWgc(), start.AddSeconds(i)).SwitchBackend) return i;
            return -1;
        }
        Assert.Equal(10, FirstSwitch(Now));
        Assert.Equal(20, FirstSwitch(Now.AddMinutes(1)));    // не помогло: вдвое дольше
        Assert.Equal(40, FirstSwitch(Now.AddMinutes(2)));
        // 15 минут без пересборок: снова обычные 10 секунд
        Assert.Equal(10, FirstSwitch(Now.AddMinutes(30)));
    }
}
