using Microsoft.AspNetCore.SignalR.Client;

namespace PodRunner.Client;

internal sealed class RunnerReconnectPolicy(
    IReadOnlyList<TimeSpan> delays,
    Func<bool> shouldStop) : IRetryPolicy
{
    private readonly IReadOnlyList<TimeSpan> _delays = delays.Count > 0
        ? delays
        : throw new ArgumentException("Delays must not be empty.", nameof(delays));

    private readonly Func<bool> _shouldStop = shouldStop ?? throw new ArgumentNullException(nameof(shouldStop));

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        if (_shouldStop())
        {
            return null;
        }

        var index = (int)Math.Min(retryContext.PreviousRetryCount, _delays.Count - 1);
        return _delays[index];
    }
}
