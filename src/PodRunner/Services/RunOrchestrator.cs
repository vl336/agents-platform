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
    ILoggerFactory? loggerFactory = null,
    string? initialSessionBundleBase64 = null,
    string? googleWorkspaceConfigJson = null)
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
    private readonly string? _initialSessionBundleBase64 = string.IsNullOrWhiteSpace(initialSessionBundleBase64)
        ? null
        : initialSessionBundleBase64.Trim();
    private readonly string? _googleWorkspaceConfigJson = string.IsNullOrWhiteSpace(googleWorkspaceConfigJson)
        ? null
        : googleWorkspaceConfigJson.Trim();
    private readonly ILoggerFactory _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    private readonly ILogger<RunOrchestrator> _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<RunOrchestrator>();

    public async Task<RunOutcome> ExecuteRunAsync(
        StartTaskCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        string? cancelReason = null;
        var terminalReported = false;

        // Link CancellationRequestedToken up front so CancelTaskCommand aborts VerifyingProxy and PreparingWorkspace too.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _channelClient.CancellationRequestedToken);

        try
        {
            return await ExecuteWithEgressGuardAsync(
                command,
                async (cmd, proxyEnv, ct) =>
                {
                    if (_harnessFactory is null)
                    {
                        throw new InvalidOperationException("HarnessFactory must be configured to execute a run.");
                    }

                    var harness = _harnessFactory.Resolve(cmd.HarnessType);
                    if (harness is null)
                    {
                        terminalReported = true;
                        return await ReportFailureAsync(
                            RunLogSource.Runner,
                            "UNSUPPORTED_HARNESS",
                            $"Harness type '{cmd.HarnessType}' is not registered in this PodRunner.",
                            RunOutcome.Failed).ConfigureAwait(false);
                    }

                    var skipGit = cmd.Options is not null &&
                                  cmd.Options.TryGetValue("workspace.skipGit", out var skipRaw) &&
                                  string.Equals(skipRaw, "true", StringComparison.OrdinalIgnoreCase);

                    // Always transition VerifyingProxy -> PreparingWorkspace per ADR-002 state machine.
                    await _channelClient.SendStatusChangedAsync(
                        RunStatus.PreparingWorkspace,
                        skipGit
                            ? "Skipping git preparation; ensuring workspace directory."
                            : $"Preparing workspace for branch '{cmd.BranchName}'",
                        ct).ConfigureAwait(false);

                    if (!skipGit)
                    {
                        if (_workspacePreparer is null)
                        {
                            throw new InvalidOperationException("GitWorkspacePreparer must be configured unless workspace.skipGit=true.");
                        }

                        var prepResult = await _workspacePreparer.PrepareAsync(
                            new WorkspacePrepareRequest(
                                _workspaceDirectory,
                                cmd.RepositoryUrl,
                                cmd.BranchName,
                                proxyEnv),
                            (level, text, logCt) => _channelClient.SendLogAsync(level, RunLogSource.Git, text, logCt),
                            ct).ConfigureAwait(false);

                        if (!prepResult.Succeeded)
                        {
                            terminalReported = true;
                            return await ReportFailureAsync(
                                RunLogSource.Git,
                                prepResult.ErrorCode ?? "WORKSPACE_PREPARE_FAILED",
                                prepResult.ErrorMessage ?? "Failed to prepare git workspace.",
                                RunOutcome.Failed).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(_workspaceDirectory);
                    }

                    await _channelClient.SendStatusChangedAsync(
                        RunStatus.Running,
                        $"Starting {cmd.HarnessType} harness.",
                        ct).ConfigureAwait(false);

                    var userMessages = Channel.CreateUnbounded<UserMessageCommand>(new UnboundedChannelOptions
                    {
                        SingleReader = false,
                        SingleWriter = true
                    });
                    var userInputResponses = Channel.CreateUnbounded<UserInputResponseCommand>(new UnboundedChannelOptions
                    {
                        SingleReader = true,
                        SingleWriter = true
                    });

                    var authHandler = new RunnerInteractiveAuthHandler(
                        _channelClient,
                        _loggerFactory.CreateLogger<RunnerInteractiveAuthHandler>());
                    var eventSink = new RunnerHarnessEventSink(_channelClient);

                    using var pumpCts = new CancellationTokenSource();

                    var pumpTask = PumpCommandsAsync(
                        userMessages.Writer,
                        userInputResponses.Writer,
                        authHandler,
                        reason =>
                        {
                            cancelReason ??= reason;
                            runCts.Cancel();
                        },
                        pumpCts.Token);

                    HarnessResult result;
                    try
                    {
                        var homeDirectory = Environment.GetEnvironmentVariable("HOME");
                        if (string.IsNullOrWhiteSpace(homeDirectory))
                        {
                            homeDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        }

                        var harnessContext = new HarnessExecutionContext(
                            Command: cmd,
                            WorkspaceDirectory: _workspaceDirectory,
                            ProxyEnvironment: proxyEnv,
                            UserMessages: userMessages.Reader,
                            UserInputResponses: userInputResponses.Reader,
                            AuthHandler: authHandler,
                            Events: eventSink,
                            InitialSessionBundleBase64: _initialSessionBundleBase64,
                            HomeDirectory: homeDirectory,
                            GoogleWorkspaceConfigJson: _googleWorkspaceConfigJson);

                        result = await harness.RunAsync(harnessContext, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        await pumpCts.CancelAsync().ConfigureAwait(false);
                        userMessages.Writer.TryComplete();
                        userInputResponses.Writer.TryComplete();
                        try
                        {
                            await pumpTask.ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected when stopping the command pump after harness completion.
                        }
                    }

                    terminalReported = true;
                    using var reportCts = CreateGraceCts();

                    if (result.Outcome == RunOutcome.Cancelled &&
                        _channelClient.CurrentStatus != RunStatus.Starting &&
                        !_channelClient.CurrentStatus.IsTerminal())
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
                },
                runCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_channelClient.CancellationRequestedToken.IsCancellationRequested || cancelReason is not null)
        {
            var reason = cancelReason ?? _channelClient.CancellationReason ?? "Cancelled by ControlPlane.";
            _logger.LogInformation("Run {RunId} cancelled: {Reason}", command.RunId, reason);

            if (!terminalReported && !_channelClient.CurrentStatus.IsTerminal())
            {
                terminalReported = true;
                using var reportCts = CreateGraceCts();
                if (_channelClient.CurrentStatus != RunStatus.Starting)
                {
                    await _channelClient.SendStatusChangedAsync(
                        RunStatus.Cancelling,
                        reason,
                        reportCts.Token).ConfigureAwait(false);
                }

                await _channelClient.SendCompletedAsync(
                    RunOutcome.Cancelled,
                    summary: reason,
                    cancellationToken: reportCts.Token).ConfigureAwait(false);
            }

            return RunOutcome.Cancelled;
        }
        catch (TimeoutException ex)
        {
            _logger.LogWarning(ex, "Run {RunId} timed out", command.RunId);
            if (!terminalReported && !_channelClient.CurrentStatus.IsTerminal())
            {
                terminalReported = true;
                return await ReportFailureAsync(
                    RunLogSource.Harness,
                    "RUN_TIMEOUT",
                    ex.Message,
                    RunOutcome.TimedOut).ConfigureAwait(false);
            }

            return RunOutcome.TimedOut;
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
            if (!terminalReported && !_channelClient.CurrentStatus.IsTerminal())
            {
                terminalReported = true;
                return await ReportFailureAsync(
                    RunLogSource.Harness,
                    "HARNESS_EXCEPTION",
                    ex.Message,
                    RunOutcome.Failed).ConfigureAwait(false);
            }

            return RunOutcome.Failed;
        }
    }

    public async Task<RunOutcome> ExecuteWithEgressGuardAsync(
        StartTaskCommand command,
        Func<StartTaskCommand, IReadOnlyDictionary<string, string>, CancellationToken, Task<RunOutcome>> runHarness,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(runHarness);

        var profileLabel = string.IsNullOrWhiteSpace(command.ProxyProfile) ? "unknown" : command.ProxyProfile;

        await _channelClient.SendStatusChangedAsync(
            RunStatus.VerifyingProxy,
            $"Verifying proxy profile '{profileLabel}'",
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

            // Use an independent grace token so a concurrent CancelTaskCommand cannot interrupt
            // reporting ProxyCheckFailed and trigger a duplicate SendCompletedAsync(Cancelled).
            using var reportCts = CreateGraceCts();

            await _channelClient.SendLogAsync(
                RunLogLevel.Error,
                RunLogSource.EgressGuard,
                $"Egress Guard blocked run ({errorCode}): {errorMessage}",
                reportCts.Token).ConfigureAwait(false);

            await _channelClient.SendCompletedAsync(
                RunOutcome.ProxyCheckFailed,
                summary: errorMessage,
                errorCode: errorCode,
                errorMessage: errorMessage,
                cancellationToken: reportCts.Token).ConfigureAwait(false);

            return RunOutcome.ProxyCheckFailed;
        }

        var okMessage = guardResult.Skipped
            ? "Egress Guard skipped via explicit dev/mock option."
            : $"Egress Guard verified exit IP {guardResult.ObservedExitIp} via profile '{profileLabel}'.";

        await _channelClient.SendLogAsync(
            RunLogLevel.Info,
            RunLogSource.EgressGuard,
            okMessage,
            cancellationToken).ConfigureAwait(false);

        return await runHarness(command, guardResult.ProxyEnvironment, cancellationToken).ConfigureAwait(false);
    }

    private async Task PumpCommandsAsync(
        ChannelWriter<UserMessageCommand> userMessages,
        ChannelWriter<UserInputResponseCommand> userInputResponses,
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

                case UserInputResponseCommand inputResp:
                    userInputResponses.TryWrite(inputResp);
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

    private async Task<RunOutcome> ReportFailureAsync(
        RunLogSource source,
        string errorCode,
        string errorMessage,
        RunOutcome outcome)
    {
        using var reportCts = CreateGraceCts();

        await _channelClient.SendLogAsync(
            RunLogLevel.Error,
            source,
            $"Run failed ({errorCode}): {errorMessage}",
            reportCts.Token).ConfigureAwait(false);

        await _channelClient.SendCompletedAsync(
            outcome,
            summary: errorMessage,
            errorCode: errorCode,
            errorMessage: errorMessage,
            cancellationToken: reportCts.Token).ConfigureAwait(false);

        return outcome;
    }

    private static CancellationTokenSource CreateGraceCts() =>
        new(TimeSpan.FromSeconds(ProtocolConstants.CancelGracePeriodSeconds));

    private static string GetDefaultWorkspaceDirectory() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "agents-platform-workspace")
            : "/workspace";
}
