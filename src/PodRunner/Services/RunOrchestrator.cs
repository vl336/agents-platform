using PodRunner.Client;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Services;

/// <summary>
/// Coordinates the startup verification gate (Egress Guard) before invoking a harness
/// so that no agent process ever starts if the proxy check fails.
/// </summary>
public sealed class RunOrchestrator(
    IRunnerChannelClient channelClient,
    IEgressGuard egressGuard,
    Uri? proxyUri,
    Uri controlPlaneUrl)
{
    private readonly IRunnerChannelClient _channelClient =
        channelClient ?? throw new ArgumentNullException(nameof(channelClient));
    private readonly IEgressGuard _egressGuard =
        egressGuard ?? throw new ArgumentNullException(nameof(egressGuard));
    private readonly Uri _controlPlaneUrl =
        controlPlaneUrl ?? throw new ArgumentNullException(nameof(controlPlaneUrl));

    public async Task<RunOutcome> ExecuteWithEgressGuardAsync(
        StartTaskCommand command,
        Func<StartTaskCommand, IReadOnlyDictionary<string, string>, CancellationToken, Task<RunOutcome>> runHarness,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(runHarness);

        await _channelClient.SendStatusChangedAsync(
            RunStatus.VerifyingProxy,
            $"Verifying proxy profile '{command.ProxyProfile}'",
            cancellationToken).ConfigureAwait(false);

        var guardResult = await _egressGuard.VerifyAsync(
            proxyUri,
            _controlPlaneUrl,
            command,
            cancellationToken).ConfigureAwait(false);

        if (!guardResult.Succeeded)
        {
            var errorMessage = guardResult.ErrorMessage ?? "Proxy verification failed.";
            var errorCode = guardResult.ErrorCode ?? "PROXY_CHECK_FAILED";

            await _channelClient.SendLogAsync(
                RunLogLevel.Error,
                RunLogSource.EgressGuard,
                $"Egress Guard blocked run ({errorCode}): {errorMessage}",
                cancellationToken).ConfigureAwait(false);

            await _channelClient.SendCompletedAsync(
                RunOutcome.ProxyCheckFailed,
                summary: errorMessage,
                errorCode: errorCode,
                errorMessage: errorMessage,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            return RunOutcome.ProxyCheckFailed;
        }

        var okMessage = guardResult.Skipped
            ? "Egress Guard skipped via explicit dev/mock option."
            : $"Egress Guard verified exit IP {guardResult.ObservedExitIp} via profile '{command.ProxyProfile}'.";

        await _channelClient.SendLogAsync(
            RunLogLevel.Info,
            RunLogSource.EgressGuard,
            okMessage,
            cancellationToken).ConfigureAwait(false);

        return await runHarness(command, guardResult.ProxyEnvironment, cancellationToken).ConfigureAwait(false);
    }
}
