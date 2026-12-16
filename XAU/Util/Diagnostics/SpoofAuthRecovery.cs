namespace XAU.Util.Diagnostics;

/// <summary>
/// Waits for a new authenticated Xbox token before a spoof retries a rejected heartbeat.
/// Recovery runs through the OAuth/SISU path; if silent refresh fails, it returns false and
/// the caller waits for an interactive re-login instead.
/// </summary>
internal static class SpoofAuthRecovery
{
    internal static async Task<bool> WaitForFreshTokenAsync(
        Func<Task<bool>> recover,
        Func<bool> isFresh,
        TimeSpan timeout,
        CancellationToken stopToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        stopToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        deadline.CancelAfter(timeout);
        try
        {
            await recover().WaitAsync(deadline.Token);
            while (!isFresh())
                await (delay ?? Task.Delay)(TimeSpan.FromMilliseconds(250), deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (!stopToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return false;
        }
    }
}
