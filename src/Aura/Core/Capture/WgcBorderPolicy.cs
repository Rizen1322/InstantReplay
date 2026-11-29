namespace Aura.Core.Capture;

internal enum WgcBorderDisableOutcome
{
    Disabled,
    TransientFailureExhausted,
    PermanentFailure
}

internal readonly record struct WgcBorderDisableResult(
    WgcBorderDisableOutcome Outcome,
    int Attempts,
    int ElapsedWaitMs,
    Exception? LastError);

/// <summary>
/// Повторное отключение жёлтой рамки WGC, когда DWM ещё перезапускается после
/// загрузки ПК или сброса видеодрайвера и отвечает DWM_E_COMPOSITIONDISABLED / RPC-ошибкой.
/// </summary>
internal static class WgcBorderPolicy
{
    internal const int DwmCompositionDisabledHResult = unchecked((int)0x80263001);
    internal const int RpcServerUnavailableHResult = unchecked((int)0x800706BA);
    internal const int RpcDisconnectedHResult = unchecked((int)0x80010108);
    internal const int RpcServerFaultHResult = unchecked((int)0x80010105);

    internal static readonly int[] DefaultRetryDelaysMs = [100, 150, 250, 400, 500, 600];

    public static bool IsTransientBorderError(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e.HResult is
                DwmCompositionDisabledHResult or
                RpcServerUnavailableHResult or
                RpcDisconnectedHResult or
                RpcServerFaultHResult)
            {
                return true;
            }
        }
        return false;
    }

    public static WgcBorderDisableResult TryDisableBorder(
        Action disableOnCurrentSession,
        Action recreateSession,
        Action<int> sleep,
        int[]? retryDelaysMs = null)
    {
        ArgumentNullException.ThrowIfNull(disableOnCurrentSession);
        ArgumentNullException.ThrowIfNull(recreateSession);
        ArgumentNullException.ThrowIfNull(sleep);

        Exception? lastError;
        try
        {
            disableOnCurrentSession();
            return new WgcBorderDisableResult(WgcBorderDisableOutcome.Disabled, Attempts: 1, ElapsedWaitMs: 0, LastError: null);
        }
        catch (Exception ex) when (IsTransientBorderError(ex))
        {
            lastError = ex;
        }
        catch (Exception ex)
        {
            return new WgcBorderDisableResult(WgcBorderDisableOutcome.PermanentFailure, Attempts: 1, ElapsedWaitMs: 0, LastError: ex);
        }

        int[] delays = retryDelaysMs ?? DefaultRetryDelaysMs;
        int attempts = 1;
        int elapsedWaitMs = 0;

        foreach (int delayMs in delays)
        {
            if (delayMs > 0)
            {
                sleep(delayMs);
                elapsedWaitMs += delayMs;
            }

            attempts++;

            try
            {
                recreateSession();
            }
            catch (Exception ex) when (IsTransientBorderError(ex))
            {
                lastError = ex;
                continue;
            }

            try
            {
                disableOnCurrentSession();
                return new WgcBorderDisableResult(WgcBorderDisableOutcome.Disabled, attempts, elapsedWaitMs, LastError: null);
            }
            catch (Exception ex) when (IsTransientBorderError(ex))
            {
                lastError = ex;
            }
            catch (Exception ex)
            {
                return new WgcBorderDisableResult(WgcBorderDisableOutcome.PermanentFailure, attempts, elapsedWaitMs, LastError: ex);
            }
        }

        return new WgcBorderDisableResult(WgcBorderDisableOutcome.TransientFailureExhausted, attempts, elapsedWaitMs, lastError);
    }
}
