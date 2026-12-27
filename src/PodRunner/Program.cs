using Microsoft.Extensions.Logging;
using PodRunner.Client;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

var controlPlaneUrlRaw = Environment.GetEnvironmentVariable("CONTROL_PLANE_URL");
var runIdRaw = Environment.GetEnvironmentVariable("RUNNER_RUN_ID");
var authToken = Environment.GetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable);
var podName = Environment.GetEnvironmentVariable("POD_NAME")
    ?? Environment.GetEnvironmentVariable("HOSTNAME")
    ?? Environment.MachineName;

var proxyUrlRaw = Environment.GetEnvironmentVariable("PROXY_URL")
    ?? Environment.GetEnvironmentVariable("HTTP_PROXY");
Uri? proxyUri = null;
if (!string.IsNullOrWhiteSpace(proxyUrlRaw) && Uri.TryCreate(proxyUrlRaw, UriKind.Absolute, out var parsedProxyUri))
{
    proxyUri = parsedProxyUri;
}

var egressPrimaryRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_URL");
var egressFallbackRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_FALLBACK_URL");
var egressTimeoutRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_TIMEOUT_SECONDS");

var egressOptions = new EgressGuardOptions
{
    PrimaryCheckUrl = !string.IsNullOrWhiteSpace(egressPrimaryRaw) && Uri.TryCreate(egressPrimaryRaw, UriKind.Absolute, out var pUrl)
        ? pUrl
        : new Uri("https://api.ipify.org"),
    FallbackCheckUrl = !string.IsNullOrWhiteSpace(egressFallbackRaw) && Uri.TryCreate(egressFallbackRaw, UriKind.Absolute, out var fUrl)
        ? fUrl
        : new Uri("https://ifconfig.me/ip"),
    Timeout = int.TryParse(egressTimeoutRaw, out var timeoutSec) && timeoutSec > 0
        ? TimeSpan.FromSeconds(timeoutSec)
        : TimeSpan.FromSeconds(ProtocolConstants.ProxyCheckTimeoutSeconds)
};

if (string.IsNullOrWhiteSpace(controlPlaneUrlRaw) ||
    !Uri.TryCreate(controlPlaneUrlRaw, UriKind.Absolute, out var controlPlaneUrl) ||
    !Guid.TryParse(runIdRaw, out var runId) ||
    string.IsNullOrWhiteSpace(authToken))
{
    Console.Error.WriteLine(
        $"Missing required environment variables: CONTROL_PLANE_URL, RUNNER_RUN_ID, {ProtocolConstants.TokenEnvironmentVariable}.");
    return 2;
}

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
    builder.SetMinimumLevel(LogLevel.Information);
});

var logger = loggerFactory.CreateLogger("PodRunner");

using var shutdownCts = new CancellationTokenSource();
ConsoleCancelEventHandler cancelKeyHandler = (_, e) =>
{
    e.Cancel = true;
    try
    {
        shutdownCts.Cancel();
    }
    catch (ObjectDisposedException)
    {
        // Process already exiting.
    }
};
EventHandler processExitHandler = (_, _) =>
{
    try
    {
        shutdownCts.Cancel();
    }
    catch (ObjectDisposedException)
    {
        // Process already exiting.
    }
};

Console.CancelKeyPress += cancelKeyHandler;
AppDomain.CurrentDomain.ProcessExit += processExitHandler;

try
{
    var options = new RunnerChannelOptions
    {
        ControlPlaneUrl = controlPlaneUrl,
        RunId = runId,
        PodName = podName,
        AuthToken = authToken
    };

    await using var client = new RunnerChannelClient(
        options,
        loggerFactory.CreateLogger<RunnerChannelClient>());

    var egressGuard = new EgressGuard(egressOptions, loggerFactory.CreateLogger<EgressGuard>());
    var orchestrator = new RunOrchestrator(client, egressGuard, proxyUri, controlPlaneUrl);

    try
    {
        await client.ConnectAndReportReadyAsync(shutdownCts.Token);
        logger.LogInformation("PodRunner ready for run {RunId}; waiting for commands", runId);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            shutdownCts.Token,
            client.CancellationRequestedToken);

        await foreach (var command in client.Commands.ReadAllAsync(linkedCts.Token))
        {
            if (command is StartTaskCommand startCmd)
            {
                var outcome = await orchestrator.ExecuteWithEgressGuardAsync(
                    startCmd,
                    async (_, _, ct) =>
                    {
                        logger.LogInformation("Egress Guard passed for run {RunId}; harness execution will be wired in T2.3", runId);
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        return RunOutcome.Completed;
                    },
                    linkedCts.Token);

                if (outcome == RunOutcome.ProxyCheckFailed)
                {
                    logger.LogError("Run {RunId} aborted by Egress Guard", runId);
                    return 1;
                }
            }
            else if (command is CancelTaskCommand cancel)
            {
                logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, cancel.Reason);
                using var completeCts = new CancellationTokenSource(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));
                await client.SendCompletedAsync(RunOutcome.Cancelled, summary: cancel.Reason, cancellationToken: completeCts.Token);
                break;
            }
        }

        return 0;
    }
    catch (OperationCanceledException) when (client.CancellationRequestedToken.IsCancellationRequested)
    {
        var reason = client.CancellationReason ?? "Cancelled by ControlPlane.";
        logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, reason);
        using var completeCts = new CancellationTokenSource(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));
        await client.SendCompletedAsync(RunOutcome.Cancelled, summary: reason, cancellationToken: completeCts.Token);
        return 0;
    }
    catch (OperationCanceledException)
    {
        logger.LogInformation("PodRunner shutting down for run {RunId}", runId);
        return 0;
    }
    catch (RunnerProtocolException ex)
    {
        logger.LogError(ex, "Fatal protocol error ({RejectCode}) for run {RunId}", ex.RejectCode, runId);
        return 1;
    }
}
finally
{
    Console.CancelKeyPress -= cancelKeyHandler;
    AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
}
