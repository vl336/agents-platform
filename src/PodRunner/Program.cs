using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

var controlPlaneUrlRaw = Environment.GetEnvironmentVariable("CONTROL_PLANE_URL");
var runIdRaw = Environment.GetEnvironmentVariable("RUNNER_RUN_ID");
var authToken = Environment.GetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable);
var podName = Environment.GetEnvironmentVariable("POD_NAME")
    ?? Environment.GetEnvironmentVariable("HOSTNAME")
    ?? Environment.MachineName;

var proxyUrlRaw = Environment.GetEnvironmentVariable("PROXY_URL");
if (string.IsNullOrWhiteSpace(proxyUrlRaw))
{
    proxyUrlRaw = Environment.GetEnvironmentVariable("HTTP_PROXY");
}

Uri? proxyUri = null;
if (!string.IsNullOrWhiteSpace(proxyUrlRaw))
{
    if (!Uri.TryCreate(proxyUrlRaw, UriKind.Absolute, out var parsedProxyUri))
    {
        Console.Error.WriteLine($"Invalid PROXY_URL / HTTP_PROXY value: '{proxyUrlRaw}'.");
        return 2;
    }

    proxyUri = parsedProxyUri;
}

var egressPrimaryRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_URL");
var egressFallbackRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_FALLBACK_URL");
var egressTimeoutRaw = Environment.GetEnvironmentVariable("EGRESS_CHECK_TIMEOUT_SECONDS");

var primaryCheckUrl = new Uri("https://api.ipify.org");
if (!string.IsNullOrWhiteSpace(egressPrimaryRaw))
{
    if (!Uri.TryCreate(egressPrimaryRaw, UriKind.Absolute, out var parsedPrimary))
    {
        Console.Error.WriteLine($"Invalid EGRESS_CHECK_URL value: '{egressPrimaryRaw}'.");
        return 2;
    }

    primaryCheckUrl = parsedPrimary;
}

Uri? fallbackCheckUrl = new("https://ifconfig.me/ip");
if (!string.IsNullOrWhiteSpace(egressFallbackRaw))
{
    if (string.Equals(egressFallbackRaw.Trim(), "none", StringComparison.OrdinalIgnoreCase))
    {
        fallbackCheckUrl = null;
    }
    else if (Uri.TryCreate(egressFallbackRaw, UriKind.Absolute, out var parsedFallback))
    {
        fallbackCheckUrl = parsedFallback;
    }
    else
    {
        Console.Error.WriteLine($"Invalid EGRESS_CHECK_FALLBACK_URL value: '{egressFallbackRaw}'.");
        return 2;
    }
}

var checkTimeout = TimeSpan.FromSeconds(ProtocolConstants.ProxyCheckTimeoutSeconds);
if (!string.IsNullOrWhiteSpace(egressTimeoutRaw))
{
    if (!int.TryParse(egressTimeoutRaw, out var timeoutSec) || timeoutSec <= 0)
    {
        Console.Error.WriteLine($"Invalid EGRESS_CHECK_TIMEOUT_SECONDS value: '{egressTimeoutRaw}'.");
        return 2;
    }

    checkTimeout = TimeSpan.FromSeconds(timeoutSec);
}

var egressOptions = new EgressGuardOptions
{
    PrimaryCheckUrl = primaryCheckUrl,
    FallbackCheckUrl = fallbackCheckUrl,
    Timeout = checkTimeout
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
using var sigTermRegistration = OperatingSystem.IsWindows()
    ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
    {
        ctx.Cancel = true;
        try
        {
            shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Process already exiting.
        }
    });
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

    var workspaceDir = Environment.GetEnvironmentVariable("WORKSPACE_DIR");
    var initialSessionBundle = Environment.GetEnvironmentVariable(ProtocolConstants.SessionBundleEnvironmentVariable);
    var googleWorkspaceConfig = Environment.GetEnvironmentVariable(ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable);
    var egressGuard = new EgressGuard(egressOptions, loggerFactory.CreateLogger<EgressGuard>());
    var workspacePreparer = new GitWorkspacePreparer(loggerFactory.CreateLogger<GitWorkspacePreparer>());
    var agyAuthAdapter = new AgyAuthAdapter(loggerFactory.CreateLogger<AgyAuthAdapter>());
    var agyHarness = new AgyAgentHarness(agyAuthAdapter, loggerFactory.CreateLogger<AgyAgentHarness>());
    var harnessFactory = new HarnessRegistry([
        new MockAgentHarness(),
        agyHarness
    ]);
    var orchestrator = new RunOrchestrator(
        client,
        egressGuard,
        proxyUri,
        controlPlaneUrl,
        workspacePreparer,
        harnessFactory,
        workspaceDir,
        loggerFactory,
        initialSessionBundle,
        googleWorkspaceConfig);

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
                var outcome = await orchestrator.ExecuteRunAsync(startCmd, linkedCts.Token);
                logger.LogInformation("Run {RunId} finished with outcome {Outcome}", runId, outcome);
                return outcome is RunOutcome.Completed or RunOutcome.Cancelled ? 0 : 1;
            }
            else if (command is CancelTaskCommand cancel)
            {
                logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, cancel.Reason);
                try
                {
                    using var completeCts = new CancellationTokenSource(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));
                    if (client.CurrentStatus != RunStatus.Starting && !client.CurrentStatus.IsTerminal())
                    {
                        await client.SendStatusChangedAsync(RunStatus.Cancelling, cancel.Reason, completeCts.Token);
                    }

                    await client.SendCompletedAsync(RunOutcome.Cancelled, summary: cancel.Reason, cancellationToken: completeCts.Token);
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("Timed out reporting cancellation completion for run {RunId}", runId);
                    return 1;
                }
            }
        }

        return 0;
    }
    catch (OperationCanceledException) when (client.CancellationRequestedToken.IsCancellationRequested)
    {
        var reason = client.CancellationReason ?? "Cancelled by ControlPlane.";
        logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, reason);
        try
        {
            using var completeCts = new CancellationTokenSource(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));
            if (client.CurrentStatus != RunStatus.Starting && !client.CurrentStatus.IsTerminal())
            {
                await client.SendStatusChangedAsync(RunStatus.Cancelling, reason, completeCts.Token);
            }

            await client.SendCompletedAsync(RunOutcome.Cancelled, summary: reason, cancellationToken: completeCts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Timed out reporting cancellation completion for run {RunId}", runId);
            return 1;
        }
    }
    catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
    {
        logger.LogInformation("PodRunner shutting down for run {RunId}", runId);
        return 0;
    }
    catch (OperationCanceledException ex)
    {
        logger.LogError(ex, "Unexpected internal cancellation/timeout for run {RunId}", runId);
        return 1;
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
