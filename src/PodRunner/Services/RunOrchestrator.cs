using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Services;

/// <summary>
/// Coordinates the full run lifecycle inside a pod:
/// Egress Guard -> Git workspace preparation -> Harness execution (with live chat, interactive auth, and cancellation).
/// </summary>
public sealed class RunOrchestrator(
    IRunnerChannelClient channelClient,
    IEgressGuard egressGuard,
    Uri? proxyUri,
    Uri controlPlaneUrl,
    IGitWorkspacePreparer? workspacePreparer = null,
    IHarnessFactory? harnessFactory = null,
    string? workspaceDirectory = null,
    ILogger<RunOrchestrator>? logger = null,
    RunnerInteractiveAuthHandler? authHandler = null,
    IHarnessEventSink? eventSink = null)
{
    private readonly IRunnerChannelClient _channelClient =
        channelClient ?? throw new ArgumentNullException(nameof(channelClient));
    private readonly IEgressGuard _egressGuard =
        egressGuard ?? throw new ArgumentNullException(nameof(egressGuard));
    private readonly Uri _controlPlaneUrl =
        controlPlaneUrl ?? throw new ArgumentNullException(nameof(controlPlaneUrl));
    private readonly IGitWorkspacePreparer? _workspacePreparer = workspacePreparer;
    private readonly IHarnessFactory? _harnessFactory = harnessFactory;
    private readonly string _workspaceDirectory = string.IsNullOrWhiteSpace(workspaceDirectory)
        ? GetDefaultWorkspaceDirectory()
        : workspaceDirectory;
    private readonly ILogger<RunOrchestrator> _logger = logger ?? NullLogger<RunOrchestrator>.Instance;
    private readonly RunnerInteractiveAuthHandler? _authHandler = authHandler;
    private readonly IHarnessEventSink? _eventSink = eventSink;

    public async Task<RunOutcome> ExecuteRunAsync(
        StartTaskCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var state = new RunCompletionState();

        // Link CancellationRequestedToken up front so CancelTaskCommand aborts VerifyingProxy and PreparingWorkspace too.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _channelClient.CancellationRequestedToken);

        try
        {
            var proxyEnv = await VerifyProxyAsync(command, state, runCts.Token).ConfigureAwait(false);
            if (proxyEnv is null)
            {
                return RunOutcome.ProxyCheckFailed;
            }

            var harness = ResolveHarness(command.HarnessType);
            if (harness is null)
            {
                return await CompleteFailureOnceAsync(
                    state,
                    RunLogSource.Runner,
                    "UNSUPPORTED_HARNESS",
                    $"Harness type '{command.HarnessType}' is not registered in this PodRunner.",
                    RunOutcome.Failed).ConfigureAwait(false);
            }

            var prepResult = await PrepareWorkspaceAsync(command, proxyEnv, runCts.Token).ConfigureAwait(false);
            if (!prepResult.Succeeded)
            {
                return await CompleteFailureOnceAsync(
                    state,
                    RunLogSource.Git,
                    prepResult.ErrorCode ?? "WORKSPACE_PREPARE_FAILED",
                    prepResult.ErrorMessage ?? "Failed to prepare git workspace.",
                    RunOutcome.Failed).ConfigureAwait(false);
            }

            var result = await RunHarnessWithCommandPumpAsync(
                command,
                harness,
                proxyEnv,
                reason =>
                {
                    state.TrySetCancelReason(reason);
                    runCts.Cancel();
                },
                runCts.Token).ConfigureAwait(false);

            return await ReportOutcomeOnceAsync(state, result).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_channelClient.CancellationRequestedToken.IsCancellationRequested || state.CancelReason is not null)
        {
            var reason = state.CancelReason ?? _channelClient.CancellationReason ?? "Cancelled by ControlPlane.";
            _logger.LogInformation("Run {RunId} cancelled: {Reason}", command.RunId, reason);
            await CompleteCancelledOnceAsync(state, reason).ConfigureAwait(false);
            return RunOutcome.Cancelled;
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "Run {RunId} timed out", command.RunId);
            return await CompleteFailureOnceAsync(
                state,
                RunLogSource.Harness,
                "RUN_TIMEOUT",
                ex.Message,
                RunOutcome.TimedOut).ConfigureAwait(false);
        }
        catch (RunnerProtocolException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception during run {RunId}", command.RunId);
            return await CompleteFailureOnceAsync(
                state,
                RunLogSource.Harness,
                "HARNESS_EXCEPTION",
                ex.Message,
                RunOutcome.Failed).ConfigureAwait(false);
        }
    }

    public async Task<RunOutcome> ExecuteWithEgressGuardAsync(
        StartTaskCommand command,
        Func<StartTaskCommand, IReadOnlyDictionary<string, string>, CancellationToken, Task<RunOutcome>> runHarness,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(runHarness);

        var proxyEnv = await VerifyProxyAsync(command, new RunCompletionState(), cancellationToken).ConfigureAwait(false);
        if (proxyEnv is null)
        {
            return RunOutcome.ProxyCheckFailed;
        }

        return await runHarness(command, proxyEnv, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyDictionary<string, string>?> VerifyProxyAsync(
        StartTaskCommand command,
        RunCompletionState state,
        CancellationToken cancellationToken)
    {
        await _channelClient.SendStatusChangedAsync(
            RunStatus.VerifyingProxy,
            "Verifying proxy connectivity",
            cancellationToken).ConfigureAwait(false);

        var guardResult = await _egressGuard.VerifyAsync(
            proxyUri,
            _controlPlaneUrl,
            command,
            cancellationToken).ConfigureAwait(false);

        if (!guardResult.Succeeded)
        {
            // Use an independent grace token (inside CompleteFailureOnceAsync) so a concurrent
            // CancelTaskCommand cannot interrupt reporting ProxyCheckFailed and trigger a duplicate Cancelled.
            await CompleteFailureOnceAsync(
                state,
                RunLogSource.EgressGuard,
                guardResult.ErrorCode ?? "PROXY_CHECK_FAILED",
                guardResult.ErrorMessage ?? "Proxy verification failed.",
                RunOutcome.ProxyCheckFailed,
                logPrefix: "Egress Guard blocked run").ConfigureAwait(false);

            return null;
        }

        var okMessage = guardResult.Skipped
            ? "Egress Guard skipped via explicit dev/mock option."
            : $"Egress Guard verified exit IP {guardResult.ObservedExitIp}.";

        await _channelClient.SendLogAsync(
            RunLogLevel.Info,
            RunLogSource.EgressGuard,
            okMessage,
            cancellationToken).ConfigureAwait(false);

        return guardResult.ProxyEnvironment;
    }

    private IAgentHarness? ResolveHarness(HarnessType harnessType)
    {
        if (_harnessFactory is null)
        {
            throw new InvalidOperationException("HarnessFactory must be configured to execute a run.");
        }

        return _harnessFactory.Resolve(harnessType);
    }

    private async Task<WorkspacePrepareResult> PrepareWorkspaceAsync(
        StartTaskCommand command,
        IReadOnlyDictionary<string, string> proxyEnv,
        CancellationToken cancellationToken)
    {
        var skipGit = command.Options is not null &&
                      command.Options.TryGetValue("workspace.skipGit", out var skipRaw) &&
                      string.Equals(skipRaw, "true", StringComparison.OrdinalIgnoreCase);

        // Always transition VerifyingProxy -> PreparingWorkspace per ADR-002 state machine.
        await _channelClient.SendStatusChangedAsync(
            RunStatus.PreparingWorkspace,
            skipGit
                ? "Skipping git preparation; ensuring workspace directory."
                : $"Preparing workspace for branch '{command.BranchName}'",
            cancellationToken).ConfigureAwait(false);

        if (skipGit)
        {
            Directory.CreateDirectory(_workspaceDirectory);
            return WorkspacePrepareResult.Ok(wasCloned: false);
        }

        if (_workspacePreparer is null)
        {
            throw new InvalidOperationException("GitWorkspacePreparer must be configured unless workspace.skipGit=true.");
        }

        return await _workspacePreparer.PrepareAsync(
            new WorkspacePrepareRequest(
                _workspaceDirectory,
                command.RepositoryUrl,
                command.BranchName,
                proxyEnv),
            (level, text, logCt) => _channelClient.SendLogAsync(level, RunLogSource.Git, text, logCt),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<HarnessResult> RunHarnessWithCommandPumpAsync(
        StartTaskCommand command,
        IAgentHarness harness,
        IReadOnlyDictionary<string, string> proxyEnv,
        Action<string> onCancel,
        CancellationToken cancellationToken)
    {
        await _channelClient.SendStatusChangedAsync(
            RunStatus.Running,
            $"Starting {command.HarnessType} harness.",
            cancellationToken).ConfigureAwait(false);

        var userMessages = Channel.CreateUnbounded<UserMessageCommand>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true
        });

        var authHandler = _authHandler ?? new RunnerInteractiveAuthHandler(
            _channelClient,
            NullLogger<RunnerInteractiveAuthHandler>.Instance);
        var eventSink = _eventSink ?? new RunnerHarnessEventSink(_channelClient);

        using var pumpCts = new CancellationTokenSource();

        var pumpTask = PumpCommandsAsync(
            userMessages.Writer,
            authHandler,
            onCancel,
            pumpCts.Token);

        try
        {
            var homeDirectory = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrWhiteSpace(homeDirectory))
            {
                homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            var harnessContext = new HarnessExecutionContext(
                Command: command,
                WorkspaceDirectory: _workspaceDirectory,
                ProxyEnvironment: proxyEnv,
                UserMessages: userMessages.Reader,
                AuthHandler: authHandler,
                Events: eventSink,
                HomeDirectory: homeDirectory);

            return await harness.RunAsync(harnessContext, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await pumpCts.CancelAsync().ConfigureAwait(false);
            userMessages.Writer.TryComplete();
            try
            {
                await pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping the command pump after harness completion.
            }
        }
    }

    private async Task<RunOutcome> ReportOutcomeOnceAsync(RunCompletionState state, HarnessResult result)
    {
        if (!TryBeginTerminalReport(state))
        {
            return result.Outcome;
        }

        using var reportCts = CreateGraceCts();

        if (result.Outcome == RunOutcome.Cancelled &&
            _channelClient.CurrentStatus != RunStatus.Starting)
        {
            await _channelClient.SendStatusChangedAsync(
                RunStatus.Cancelling,
                result.Summary ?? "Cancelled.",
                reportCts.Token).ConfigureAwait(false);
        }

        await _channelClient.SendCompletedAsync(
            result.Outcome,
            summary: result.Summary,
            errorCode: result.ErrorCode,
            errorMessage: result.ErrorMessage,
            retryAfter: result.RetryAfter,
            cancellationToken: reportCts.Token).ConfigureAwait(false);

        return result.Outcome;
    }

    private async Task CompleteCancelledOnceAsync(RunCompletionState state, string reason)
    {
        if (!TryBeginTerminalReport(state))
        {
            return;
        }

        await RunnerCancellationReporter.ReportCancelledAsync(
            _channelClient,
            reason,
            _logger).ConfigureAwait(false);
    }

    private async Task<RunOutcome> CompleteFailureOnceAsync(
        RunCompletionState state,
        RunLogSource source,
        string errorCode,
        string errorMessage,
        RunOutcome outcome,
        string logPrefix = "Run failed")
    {
        if (!TryBeginTerminalReport(state))
        {
            return outcome;
        }

        using var reportCts = CreateGraceCts();

        await _channelClient.SendLogAsync(
            RunLogLevel.Error,
            source,
            $"{logPrefix} ({errorCode}): {errorMessage}",
            reportCts.Token).ConfigureAwait(false);

        await _channelClient.SendCompletedAsync(
            outcome,
            summary: errorMessage,
            errorCode: errorCode,
            errorMessage: errorMessage,
            cancellationToken: reportCts.Token).ConfigureAwait(false);

        return outcome;
    }

    private bool TryBeginTerminalReport(RunCompletionState state)
    {
        if (state.TerminalReported || _channelClient.CurrentStatus.IsTerminal())
        {
            return false;
        }

        state.TerminalReported = true;
        return true;
    }

    private async Task PumpCommandsAsync(
        ChannelWriter<UserMessageCommand> userMessages,
        RunnerInteractiveAuthHandler authHandler,
        Action<string> onCancel,
        CancellationToken cancellationToken)
    {
        await foreach (var command in _channelClient.Commands.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            switch (command)
            {
                case UserMessageCommand userMsg:
                    userMessages.TryWrite(userMsg);
                    break;

                case AuthCodeCommand authCmd:
                    authHandler.TrySubmitAuthCode(authCmd);
                    break;

                case CancelTaskCommand cancelCmd:
                    onCancel(string.IsNullOrWhiteSpace(cancelCmd.Reason)
                        ? "Cancelled by ControlPlane."
                        : cancelCmd.Reason);
                    return;

                case StartTaskCommand duplicateStart:
                    _logger.LogWarning(
                        "Ignoring duplicate StartTaskCommand {CommandId} while run {RunId} is active.",
                        duplicateStart.CommandId,
                        duplicateStart.RunId);
                    break;
            }
        }
    }

    private static CancellationTokenSource CreateGraceCts() =>
        new(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));

    private static string GetDefaultWorkspaceDirectory() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "agents-platform-workspace")
            : "/workspace";

    private sealed class RunCompletionState
    {
        private string? _cancelReason;

        public bool TerminalReported { get; set; }
        public string? CancelReason => Volatile.Read(ref _cancelReason);

        public void TrySetCancelReason(string reason) =>
            Interlocked.CompareExchange(ref _cancelReason, reason, null);
    }
}
