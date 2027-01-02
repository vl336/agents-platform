using Microsoft.Extensions.Logging;
using PodRunner.Client;
using Shared.Protocol;

namespace PodRunner.Services;

/// <summary>
/// Reports run cancellation to ControlPlane within a bounded grace period,
/// ensuring Cancelling is emitted only from non-starting, non-terminal states.
/// </summary>
public static class RunnerCancellationReporter
{
    public static async Task<bool> ReportCancelledAsync(
        IRunnerChannelClient channelClient,
        string reason,
        ILogger logger,
        TimeSpan? gracePeriod = null)
    {
        ArgumentNullException.ThrowIfNull(channelClient);
        ArgumentNullException.ThrowIfNull(logger);

        if (channelClient.CurrentStatus.IsTerminal())
        {
            return true;
        }

        var effectiveGrace = gracePeriod ?? TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds);
        try
        {
            using var completeCts = new CancellationTokenSource(effectiveGrace);
            if (channelClient.CurrentStatus != RunStatus.Starting)
            {
                await channelClient.SendStatusChangedAsync(
                    RunStatus.Cancelling,
                    reason,
                    completeCts.Token).ConfigureAwait(false);
            }

            await channelClient.SendCompletedAsync(
                RunOutcome.Cancelled,
                summary: reason,
                cancellationToken: completeCts.Token).ConfigureAwait(false);

            return true;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Timed out reporting cancellation completion.");
            return false;
        }
    }
}
