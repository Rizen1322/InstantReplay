using System.Runtime.InteropServices;
using Aura.Core.Capture;
using Xunit;

namespace InstantReplay.Tests;

public sealed class WgcBorderPolicyTests
{
    [Fact]
    public void Immediate_success_does_not_recreate_or_sleep()
    {
        int disableCalls = 0;
        int recreateCalls = 0;
        List<int> sleeps = [];

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () => disableCalls++,
            recreateSession: () => recreateCalls++,
            sleep: ms => sleeps.Add(ms));

        Assert.Equal(WgcBorderDisableOutcome.Disabled, result.Outcome);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(0, result.ElapsedWaitMs);
        Assert.Null(result.LastError);
        Assert.Equal(1, disableCalls);
        Assert.Equal(0, recreateCalls);
        Assert.Empty(sleeps);
    }

    [Fact]
    public void Transient_dwm_composition_disabled_recovers_on_third_attempt()
    {
        int disableCalls = 0;
        int recreateCalls = 0;
        List<int> sleeps = [];

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () =>
            {
                disableCalls++;
                if (disableCalls <= 2)
                    throw new COMException("Композиция рабочего стола отключена", WgcBorderPolicy.DwmCompositionDisabledHResult);
            },
            recreateSession: () => recreateCalls++,
            sleep: ms => sleeps.Add(ms),
            retryDelaysMs: [100, 150, 250]);

        Assert.Equal(WgcBorderDisableOutcome.Disabled, result.Outcome);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(250, result.ElapsedWaitMs);
        Assert.Null(result.LastError);
        Assert.Equal(3, disableCalls);
        Assert.Equal(2, recreateCalls);
        Assert.Equal([100, 150], sleeps);
    }

    [Theory]
    [InlineData(WgcBorderPolicy.DwmCompositionDisabledHResult)]
    [InlineData(WgcBorderPolicy.RpcServerUnavailableHResult)]
    [InlineData(WgcBorderPolicy.RpcDisconnectedHResult)]
    [InlineData(WgcBorderPolicy.RpcServerFaultHResult)]
    public void Recognizes_transient_dwm_and_rpc_hresults_including_inner_exceptions(int hresult)
    {
        var direct = new COMException("transient", hresult);
        var wrapped = new InvalidOperationException("outer", direct);

        Assert.True(WgcBorderPolicy.IsTransientBorderError(direct));
        Assert.True(WgcBorderPolicy.IsTransientBorderError(wrapped));
    }

    [Fact]
    public void Exhausted_retries_return_transient_failure_exhausted()
    {
        int disableCalls = 0;
        int recreateCalls = 0;
        int[] delays = [50, 100, 150];
        List<int> sleeps = [];

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () =>
            {
                disableCalls++;
                throw new COMException("Композиция рабочего стола отключена", WgcBorderPolicy.DwmCompositionDisabledHResult);
            },
            recreateSession: () => recreateCalls++,
            sleep: ms => sleeps.Add(ms),
            retryDelaysMs: delays);

        Assert.Equal(WgcBorderDisableOutcome.TransientFailureExhausted, result.Outcome);
        Assert.Equal(1 + delays.Length, result.Attempts);
        Assert.Equal(300, result.ElapsedWaitMs);
        Assert.IsType<COMException>(result.LastError);
        Assert.Equal(WgcBorderPolicy.DwmCompositionDisabledHResult, result.LastError!.HResult);
        Assert.Equal(1 + delays.Length, disableCalls);
        Assert.Equal(delays.Length, recreateCalls);
        Assert.Equal(delays, sleeps);
    }

    [Theory]
    [InlineData(unchecked((int)0x80004002))] // E_NOINTERFACE
    [InlineData(unchecked((int)0x80070005))] // E_ACCESSDENIED
    [InlineData(unchecked((int)0x887A0005))] // DXGI_ERROR_DEVICE_REMOVED
    public void Non_transient_errors_fail_immediately_without_retries(int hresult)
    {
        int disableCalls = 0;
        int recreateCalls = 0;
        List<int> sleeps = [];

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () =>
            {
                disableCalls++;
                throw new COMException("permanent", hresult);
            },
            recreateSession: () => recreateCalls++,
            sleep: ms => sleeps.Add(ms));

        Assert.Equal(WgcBorderDisableOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(1, result.Attempts);
        Assert.Equal(0, result.ElapsedWaitMs);
        Assert.IsType<COMException>(result.LastError);
        Assert.Equal(hresult, result.LastError!.HResult);
        Assert.Equal(1, disableCalls);
        Assert.Equal(0, recreateCalls);
        Assert.Empty(sleeps);
    }

    [Fact]
    public void Recreate_throwing_transient_error_once_retries_on_next_attempt()
    {
        int disableCalls = 0;
        int recreateCalls = 0;
        List<int> sleeps = [];

        WgcBorderDisableResult result = WgcBorderPolicy.TryDisableBorder(
            disableOnCurrentSession: () =>
            {
                disableCalls++;
                if (disableCalls == 1)
                    throw new COMException("DWM restarting", WgcBorderPolicy.DwmCompositionDisabledHResult);
            },
            recreateSession: () =>
            {
                recreateCalls++;
                if (recreateCalls == 1)
                    throw new COMException("DWM still down during CreateCaptureSession", WgcBorderPolicy.DwmCompositionDisabledHResult);
            },
            sleep: ms => sleeps.Add(ms),
            retryDelaysMs: [100, 150, 250]);

        Assert.Equal(WgcBorderDisableOutcome.Disabled, result.Outcome);
        Assert.Equal(3, result.Attempts);
        Assert.Equal(250, result.ElapsedWaitMs);
        Assert.Equal(2, disableCalls);
        Assert.Equal(2, recreateCalls);
        Assert.Equal([100, 150], sleeps);
    }

    [Fact]
    public void Recreate_throwing_non_transient_exception_propagates()
    {
        var expected = new InvalidOperationException("unexpected recreate failure");

        InvalidOperationException actual = Assert.Throws<InvalidOperationException>(() =>
            WgcBorderPolicy.TryDisableBorder(
                disableOnCurrentSession: () =>
                    throw new COMException("DWM restarting", WgcBorderPolicy.DwmCompositionDisabledHResult),
                recreateSession: () => throw expected,
                sleep: _ => { },
                retryDelaysMs: [100]));

        Assert.Same(expected, actual);
    }
}
