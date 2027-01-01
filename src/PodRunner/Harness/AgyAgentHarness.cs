using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Harness;

public sealed record AgyHarnessOptions
{
    public string Executable { get; init; } = "agy";
    public TimeSpan ShutdownGracePeriod { get; init; } = TimeSpan.FromSeconds(5);
    public bool KeepSessionOpen { get; init; } = false;
}

/// <summary>
/// Production <see cref="IAgentHarness"/> implementation for the official Antigravity CLI (<c>agy</c>).
/// Authenticates via <see cref="IAgyAuthAdapter"/>, executes <c>agy --output-format stream-json --input-format stream-json</c>
/// inside the prepared git workspace, streams progress and assistant messages to ControlPlane,
/// forwards live user follow-up messages into stdin, handles graceful cancellation, and classifies
/// <c>401/403</c> (<see cref="ProtocolErrorCodes.NeedsReauth"/>) and <c>429</c> (<see cref="ProtocolErrorCodes.QuotaExceeded"/>).
/// </summary>
public sealed partial class AgyAgentHarness(
    IAgyAuthAdapter authAdapter,
    ILogger<AgyAgentHarness> logger,
    AgyHarnessOptions? options = null,
    TimeProvider? timeProvider = null) : IAgentHarness
{
    private static readonly HashSet<string> AllowedEfforts = new(
        ["none", "low", "medium", "high", "xhigh", "max"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedModes = new(
        ["accept-edits", "auto", "plan"],
        StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._:/-]{0,127}$", RegexOptions.Compiled)]
    private static partial Regex ValidModelRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._:-]{0,255}$", RegexOptions.Compiled)]
    private static partial Regex ValidSessionIdRegex();

    private readonly IAgyAuthAdapter _authAdapter = authAdapter ?? throw new ArgumentNullException(nameof(authAdapter));
    private readonly ILogger<AgyAgentHarness> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly AgyHarnessOptions _options = options ?? new AgyHarnessOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public HarnessType HarnessType => HarnessType.Agy;

    public async Task<HarnessResult> RunAsync(
        HarnessExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var homeDirectory = string.IsNullOrWhiteSpace(context.HomeDirectory)
            ? Environment.GetEnvironmentVariable("HOME")
              ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : context.HomeDirectory;

        // 1. Ensure agy is authenticated (checks local status or performs interactive URL -> code login).
        var authResult = await _authAdapter.EnsureAuthenticatedAsync(
            new AgyAuthContext(
                WorkspaceDirectory: context.WorkspaceDirectory,
                HomeDirectory: homeDirectory,
                ProxyEnvironment: context.ProxyEnvironment,
                AuthHandler: context.AuthHandler,
                Events: context.Events),
            cancellationToken).ConfigureAwait(false);

        if (!authResult.Succeeded)
        {
            DateTimeOffset? retryAfter = null;
            if (string.Equals(authResult.ErrorCode, ProtocolErrorCodes.QuotaExceeded, StringComparison.OrdinalIgnoreCase))
            {
                retryAfter = AgyAuthErrorClassifier.TryParseRetryAfter(authResult.ErrorMessage, _timeProvider.GetUtcNow());
            }

            return new HarnessResult(
                RunOutcome.Failed,
                Summary: authResult.ErrorMessage,
                ErrorCode: authResult.ErrorCode ?? ProtocolErrorCodes.NeedsReauth,
                ErrorMessage: authResult.ErrorMessage,
                RetryAfter: retryAfter);
        }

        // 2. Build non-interactive streaming agy command.
        var arguments = BuildArguments(context.Command.Options, context.Command.ResumeSessionId);
        var env = new Dictionary<string, string>(context.ProxyEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = homeDirectory,
            ["XDG_CONFIG_HOME"] = Path.Combine(homeDirectory, ".config"),
            ["XDG_DATA_HOME"] = Path.Combine(homeDirectory, ".local", "share"),
            ["XDG_CACHE_HOME"] = Path.Combine(homeDirectory, ".cache"),
            ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true",
            ["NO_COLOR"] = "1"
        };

        var startInfo = ChildProcessEnvironment.CreateStartInfo(
            _options.Executable,
            arguments,
            context.WorkspaceDirectory,
            env);
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        await context.Events.LogAsync(
            RunLogLevel.Info,
            $"Starting agy CLI in workspace '{context.WorkspaceDirectory}'.",
            cancellationToken).ConfigureAwait(false);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start '{_options.Executable}'.");
        }

        var stdinGate = new SemaphoreSlim(1, 1);
        var stdinClosed = false;
        var pendingTurns = 0;

        var stderrBuffer = new StringBuilder();
        var stderrLock = new Lock();

        string? lastFinalSummary = null;
        string? lastErrorMessage = null;
        var hasError = false;

        using var forwardCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? forwardTask = null;
        Task? stderrTask = null;

        try
        {
            // Send initial prompt as the first NDJSON user turn.
            await WriteTurnAsync(
                process,
                context.Command.Prompt,
                stdinGate,
                () => stdinClosed,
                () => Interlocked.Increment(ref pendingTurns),
                cancellationToken).ConfigureAwait(false);

            // Background task to forward any live follow-up user messages while stdin is open.
            forwardTask = ForwardUserMessagesAsync(
                process,
                context,
                stdinGate,
                () => stdinClosed,
                () => Interlocked.Increment(ref pendingTurns),
                forwardCts.Token);

            stderrTask = ReadStderrAsync(process.StandardError, context.Events, stderrBuffer, stderrLock, cancellationToken);

            var keepSessionOpen = _options.KeepSessionOpen ||
                                  string.Equals(Environment.GetEnvironmentVariable("KEEP_SESSION_OPEN"), "true", StringComparison.OrdinalIgnoreCase);

            var stdoutTask = ReadStdoutAsync(
                process,
                context,
                stdinGate,
                keepSessionOpen,
                () => stdinClosed,
                () => stdinClosed = true,
                () => Volatile.Read(ref pendingTurns),
                () => Interlocked.Increment(ref pendingTurns),
                () => Interlocked.Decrement(ref pendingTurns),
                summary => lastFinalSummary = summary,
                err =>
                {
                    hasError = true;
                    lastErrorMessage = err;
                },
                cancellationToken);

            await stdoutTask.ConfigureAwait(false);

            // Stop forwarding once stdout ends and ensure stdin is closed.
            await forwardCts.CancelAsync().ConfigureAwait(false);
            await CloseStdinSafeAsync(process, stdinGate, () => stdinClosed, () => stdinClosed = true).ConfigureAwait(false);

            await AwaitBackgroundTaskSafeAsync(forwardTask).ConfigureAwait(false);
            await AwaitBackgroundTaskSafeAsync(stderrTask).ConfigureAwait(false);
            forwardTask = null;
            stderrTask = null;

            using var exitGraceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exitGraceCts.CancelAfter(_options.ShutdownGracePeriod);
            try
            {
                await process.WaitForExitAsync(exitGraceCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("agy process did not exit within grace period after stdout closed; killing process.");
                TryKillProcess(process);
            }
        }
        finally
        {
            try { await forwardCts.CancelAsync().ConfigureAwait(false); } catch { }
            TryKillProcess(process);

            if (forwardTask is not null)
            {
                await AwaitBackgroundTaskSafeAsync(forwardTask).ConfigureAwait(false);
            }

            if (stderrTask is not null)
            {
                await AwaitBackgroundTaskSafeAsync(stderrTask).ConfigureAwait(false);
            }

            stdinGate.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();

        string stderrText;
        lock (stderrLock)
        {
            stderrText = stderrBuffer.ToString();
        }

        var exitCode = process.HasExited ? process.ExitCode : -1;
        if (exitCode != 0 || hasError)
        {
            var combinedError = string.IsNullOrWhiteSpace(lastErrorMessage)
                ? stderrText
                : string.IsNullOrWhiteSpace(stderrText)
                    ? lastErrorMessage
                    : $"{lastErrorMessage}\n{stderrText}";

            var errorKind = AgyAuthErrorClassifier.Classify(combinedError);
            var sanitized = AgyAuthErrorClassifier.SanitizeErrorMessage(
                combinedError,
                $"agy exited with code {exitCode}.");

            if (errorKind == AgyErrorKind.NeedsReauth)
            {
                return new HarnessResult(
                    RunOutcome.Failed,
                    Summary: sanitized,
                    ErrorCode: ProtocolErrorCodes.NeedsReauth,
                    ErrorMessage: sanitized);
            }

            if (errorKind == AgyErrorKind.QuotaExceeded)
            {
                var retryAfter = AgyAuthErrorClassifier.TryParseRetryAfter(combinedError, _timeProvider.GetUtcNow());
                return new HarnessResult(
                    RunOutcome.Failed,
                    Summary: sanitized,
                    ErrorCode: ProtocolErrorCodes.QuotaExceeded,
                    ErrorMessage: sanitized,
                    RetryAfter: retryAfter);
            }

            return new HarnessResult(
                RunOutcome.Failed,
                Summary: sanitized,
                ErrorCode: "AGY_EXECUTION_FAILED",
                ErrorMessage: sanitized);
        }

        return new HarnessResult(
            RunOutcome.Completed,
            Summary: string.IsNullOrWhiteSpace(lastFinalSummary) ? "Agy task completed." : lastFinalSummary);
    }

    internal static IReadOnlyList<string> BuildArguments(
        IReadOnlyDictionary<string, string>? options,
        string? resumeSessionId = null)
    {
        var args = new List<string>
        {
            "--output-format", "stream-json",
            "--input-format", "stream-json",
            "--dangerously-skip-permissions",
            "--no-server"
        };

        if (!string.IsNullOrWhiteSpace(resumeSessionId) &&
            ValidSessionIdRegex().IsMatch(resumeSessionId.Trim()))
        {
            args.Add("--resume");
            args.Add(resumeSessionId.Trim());
        }

        if (options is null)
        {
            return args;
        }

        if (options.TryGetValue("agy.model", out var model) &&
            !string.IsNullOrWhiteSpace(model) &&
            ValidModelRegex().IsMatch(model.Trim()))
        {
            args.Add("--model");
            args.Add(model.Trim());
        }

        if (options.TryGetValue("agy.effort", out var effort) &&
            !string.IsNullOrWhiteSpace(effort) &&
            AllowedEfforts.Contains(effort.Trim()))
        {
            args.Add("--effort");
            args.Add(effort.Trim().ToLowerInvariant());
        }

        if (options.TryGetValue("agy.mode", out var mode) &&
            !string.IsNullOrWhiteSpace(mode) &&
            AllowedModes.Contains(mode.Trim()))
        {
            args.Add("--mode");
            args.Add(mode.Trim().ToLowerInvariant());
        }

        return args;
    }

    private static async Task WriteTurnAsync(
        Process process,
        string prompt,
        SemaphoreSlim stdinGate,
        Func<bool> isClosed,
        Action incrementPending,
        CancellationToken cancellationToken)
    {
        await stdinGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (isClosed())
            {
                return;
            }

            var line = AgyStreamJsonParser.FormatUserTurnNdjson(prompt);
            await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            incrementPending();
        }
        finally
        {
            stdinGate.Release();
        }
    }

    private static async Task CloseStdinSafeAsync(
        Process process,
        SemaphoreSlim stdinGate,
        Func<bool> isClosed,
        Action markClosed)
    {
        await stdinGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (!isClosed())
            {
                markClosed();
                try
                {
                    process.StandardInput.Close();
                }
                catch
                {
                    // Already closed.
                }
            }
        }
        finally
        {
            stdinGate.Release();
        }
    }

    private async Task ForwardUserMessagesAsync(
        Process process,
        HarnessExecutionContext context,
        SemaphoreSlim stdinGate,
        Func<bool> isClosed,
        Action incrementPending,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await context.UserMessages.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                UserMessageCommand? forwarded = null;
                await stdinGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (isClosed())
                    {
                        break;
                    }

                    if (!context.UserMessages.TryRead(out var userMsg))
                    {
                        continue;
                    }

                    var line = AgyStreamJsonParser.FormatUserTurnNdjson(userMsg.Content);
                    await process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                    incrementPending();
                    forwarded = userMsg;
                }
                catch (IOException ex)
                {
                    _logger.LogDebug(ex, "agy stdin closed while forwarding follow-up user message.");
                    break;
                }
                finally
                {
                    stdinGate.Release();
                }

                if (forwarded is not null)
                {
                    await context.Events.LogAsync(
                        RunLogLevel.Info,
                        $"Forwarded follow-up user message {forwarded.MessageId} to agy.",
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when stopping forwarder.
        }
    }

    private async Task ReadStdoutAsync(
        Process process,
        HarnessExecutionContext context,
        SemaphoreSlim stdinGate,
        bool keepSessionOpen,
        Func<bool> isClosed,
        Action markClosed,
        Func<int> readPending,
        Func<int> incrementPending,
        Func<int> decrementPending,
        Action<string> setLastFinalSummary,
        Action<string> setError,
        CancellationToken cancellationToken)
    {
        var currentMessageId = Guid.NewGuid();
        var currentTurnText = new StringBuilder();
        var sawDeltaInTurn = false;
        var reportedSessionId = string.IsNullOrWhiteSpace(context.Command.ResumeSessionId)
            ? null
            : context.Command.ResumeSessionId.Trim();

        while (await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            var evt = AgyStreamJsonParser.ParseLine(line);
            if (evt is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(evt.SessionId) &&
                ValidSessionIdRegex().IsMatch(evt.SessionId) &&
                !string.Equals(evt.SessionId, reportedSessionId, StringComparison.Ordinal))
            {
                reportedSessionId = evt.SessionId;
                await context.Events.ReportSessionIdAsync(evt.SessionId, cancellationToken).ConfigureAwait(false);
            }

            switch (evt.Kind)
            {
                case AgyStreamEventKind.ProgressLog:
                case AgyStreamEventKind.Log:
                    if (!string.IsNullOrWhiteSpace(evt.Text))
                    {
                        await context.Events.LogAsync(
                            RunLogLevel.Info,
                            AgyAuthErrorClassifier.RedactSecrets(evt.Text),
                            cancellationToken).ConfigureAwait(false);
                    }
                    break;

                case AgyStreamEventKind.AssistantText:
                    if (!string.IsNullOrWhiteSpace(evt.ToolProgress))
                    {
                        await context.Events.LogAsync(
                            RunLogLevel.Info,
                            AgyAuthErrorClassifier.RedactSecrets(evt.ToolProgress),
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (!string.IsNullOrEmpty(evt.Text))
                    {
                        if (evt.IsDelta)
                        {
                            sawDeltaInTurn = true;
                            currentTurnText.Append(evt.Text);
                            await context.Events.SendAgentMessageAsync(
                                currentMessageId,
                                evt.Text,
                                isFinal: false,
                                cancellationToken).ConfigureAwait(false);
                        }
                        else if (!sawDeltaInTurn)
                        {
                            currentTurnText.Append(evt.Text);
                            await context.Events.SendAgentMessageAsync(
                                currentMessageId,
                                evt.Text,
                                isFinal: false,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                    break;

                case AgyStreamEventKind.Error:
                    var errText = evt.ErrorMessage ?? "agy reported an error.";
                    setError(errText);
                    await context.Events.LogAsync(
                        RunLogLevel.Error,
                        AgyAuthErrorClassifier.SanitizeErrorMessage(errText, "agy error"),
                        cancellationToken).ConfigureAwait(false);
                    break;

                case AgyStreamEventKind.TurnResult:
                    if (evt.IsError)
                    {
                        var turnErr = evt.ErrorMessage ?? "agy turn failed.";
                        setError(turnErr);
                        await context.Events.LogAsync(
                            RunLogLevel.Error,
                            AgyAuthErrorClassifier.SanitizeErrorMessage(turnErr, "agy turn failed"),
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var finalText = !string.IsNullOrWhiteSpace(evt.Text)
                            ? evt.Text
                            : currentTurnText.ToString();

                        if (!string.IsNullOrWhiteSpace(finalText))
                        {
                            setLastFinalSummary(finalText);
                            await context.Events.SendAgentMessageAsync(
                                currentMessageId,
                                finalText,
                                isFinal: true,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }

                    currentMessageId = Guid.NewGuid();
                    currentTurnText.Clear();
                    sawDeltaInTurn = false;

                    var remaining = decrementPending();
                    if (remaining <= 0)
                    {
                        if (keepSessionOpen && !evt.IsError)
                        {
                            await context.Events.LogAsync(
                                RunLogLevel.Info,
                                "Turn completed; keeping agy session open for follow-up messages.",
                                cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            // Re-check pendingTurns inside stdinGate before closing stdin so a concurrent
                            // follow-up write from ForwardUserMessagesAsync is never cut off.
                            await stdinGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                if (!isClosed() && readPending() <= 0)
                                {
                                    if (context.UserMessages.TryRead(out var queuedMsg))
                                    {
                                        try
                                        {
                                            var ndjson = AgyStreamJsonParser.FormatUserTurnNdjson(queuedMsg.Content);
                                            await process.StandardInput.WriteLineAsync(ndjson.AsMemory(), cancellationToken).ConfigureAwait(false);
                                            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                                            incrementPending();
                                        }
                                        catch (IOException)
                                        {
                                            // Child process already closed stdin / exited; let exit-code classification run.
                                            markClosed();
                                        }
                                    }
                                    else
                                    {
                                        markClosed();
                                        process.StandardInput.Close();
                                    }
                                }
                            }
                            finally
                            {
                                stdinGate.Release();
                            }
                        }
                    }
                    break;
            }
        }
    }

    private static async Task ReadStderrAsync(
        StreamReader stderr,
        IHarnessEventSink events,
        StringBuilder buffer,
        Lock bufferLock,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                lock (bufferLock)
                {
                    if (buffer.Length < 8192)
                    {
                        buffer.AppendLine(line);
                    }
                }

                await events.LogAsync(
                    RunLogLevel.Warning,
                    AgyAuthErrorClassifier.SanitizeErrorMessage(line, "[agy stderr]"),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation.
        }
        catch (IOException)
        {
            // Stream closed.
        }
    }

    private static async Task AwaitBackgroundTaskSafeAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown/cancellation.
        }
        catch (IOException)
        {
            // Expected when process terminates.
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
