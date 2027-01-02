using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PodRunner.Client;
using PodRunner.Services;
using Shared.Protocol;

namespace PodRunner.Hosting;

/// <summary>
/// Drives the single-run pod lifecycle under the .NET Generic Host:
/// connects to ControlPlane, waits for commands, executes the run or reports cancellation,
/// records the exit code, and triggers graceful host shutdown.
/// </summary>
public sealed class PodRunnerHostedService(
    IRunnerChannelClient channelClient,
    RunOrchestrator orchestrator,
    RunnerChannelOptions channelOptions,
    PodRunnerExitCode exitCode,
    IHostApplicationLifetime lifetime,
    ILogger<PodRunnerHostedService> logger) : BackgroundService
{
    private readonly IRunnerChannelClient _channelClient =
        channelClient ?? throw new ArgumentNullException(nameof(channelClient));
    private readonly RunOrchestrator _orchestrator =
        orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
    private readonly RunnerChannelOptions _channelOptions =
        channelOptions ?? throw new ArgumentNullException(nameof(channelOptions));
    private readonly PodRunnerExitCode _exitCode =
        exitCode ?? throw new ArgumentNullException(nameof(exitCode));
    private readonly IHostApplicationLifetime _lifetime =
        lifetime ?? throw new ArgumentNullException(nameof(lifetime));
    private readonly ILogger<PodRunnerHostedService> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runId = _channelOptions.RunId;

        try
        {
            await _channelClient.ConnectAndReportReadyAsync(stoppingToken).ConfigureAwait(false);
            _logger.LogInformation("PodRunner ready for run {RunId}; waiting for commands", runId);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                stoppingToken,
                _channelClient.CancellationRequestedToken);

            await foreach (var command in _channelClient.Commands.ReadAllAsync(linkedCts.Token).ConfigureAwait(false))
            {
                if (command is StartTaskCommand startCmd)
                {
                    var outcome = await _orchestrator.ExecuteRunAsync(startCmd, linkedCts.Token).ConfigureAwait(false);
                    _logger.LogInformation("Run {RunId} finished with outcome {Outcome}", runId, outcome);
                    _exitCode.Value = outcome is RunOutcome.Completed or RunOutcome.Cancelled ? 0 : 1;
                    return;
                }

                if (command is CancelTaskCommand cancel)
                {
                    _logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, cancel.Reason);
                    var reported = await RunnerCancellationReporter.ReportCancelledAsync(
                        _channelClient,
                        cancel.Reason,
                        _logger).ConfigureAwait(false);
                    _exitCode.Value = reported ? 0 : 1;
                    return;
                }
            }

            _exitCode.Value = 0;
        }
        catch (OperationCanceledException) when (_channelClient.CancellationRequestedToken.IsCancellationRequested)
        {
            var reason = _channelClient.CancellationReason ?? "Cancelled by ControlPlane.";
            _logger.LogInformation("Run {RunId} cancelled: {Reason}", runId, reason);
            var reported = await RunnerCancellationReporter.ReportCancelledAsync(
                _channelClient,
                reason,
                _logger).ConfigureAwait(false);
            _exitCode.Value = reported ? 0 : 1;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("PodRunner shutting down for run {RunId}", runId);
            _exitCode.Value = 0;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogError(ex, "Unexpected internal cancellation/timeout for run {RunId}", runId);
            _exitCode.Value = 1;
        }
        catch (RunnerProtocolException ex)
        {
            _logger.LogError(ex, "Fatal protocol error ({RejectCode}) for run {RunId}", ex.RejectCode, runId);
            _exitCode.Value = 1;
        }
        finally
        {
            _lifetime.StopApplication();
        }
    }
}
