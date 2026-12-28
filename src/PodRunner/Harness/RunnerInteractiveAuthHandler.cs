using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PodRunner.Client;
using Shared.Protocol;

namespace PodRunner.Harness;

/// <summary>
/// Coordinates interactive authorization requests over <see cref="IRunnerChannelClient"/>.
/// Transitions run status to <see cref="RunStatus.WaitingForAuth"/> while awaiting
/// <see cref="AuthCodeCommand"/> and restores <see cref="RunStatus.Running"/> once received.
/// Auth codes are never logged.
/// </summary>
public sealed class RunnerInteractiveAuthHandler(
    IRunnerChannelClient channelClient,
    ILogger<RunnerInteractiveAuthHandler> logger) : IInteractiveAuthHandler
{
    private readonly IRunnerChannelClient _channelClient =
        channelClient ?? throw new ArgumentNullException(nameof(channelClient));
    private readonly ILogger<RunnerInteractiveAuthHandler> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<string>> _pendingRequests = new();

    public async Task<string> RequestAuthCodeAsync(
        AuthPromptRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AuthUrl);

        var requestId = Guid.NewGuid();
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = tcs;

        using var timeoutCts = CreateExpiryCts(request.ExpiresAt);
        using var linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            await _channelClient.SendStatusChangedAsync(
                RunStatus.WaitingForAuth,
                "Waiting for interactive authorization code.",
                linkedCts.Token).ConfigureAwait(false);

            await _channelClient.RequestAuthAsync(
                requestId,
                request.AuthUrl,
                request.Instructions,
                request.ExpiresAt,
                linkedCts.Token).ConfigureAwait(false);

            _logger.LogInformation("Requested interactive auth (RequestId={RequestId})", requestId);

            string code;
            try
            {
                code = await tcs.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Interactive authorization request {requestId} expired before a code was received.");
            }

            await _channelClient.SendStatusChangedAsync(
                RunStatus.Running,
                "Interactive authorization code received; resuming execution.",
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Received interactive auth code for RequestId={RequestId}", requestId);
            return code;
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }
    }

    public bool TrySubmitAuthCode(AuthCodeCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!_pendingRequests.TryRemove(command.RequestId, out var tcs))
        {
            _logger.LogWarning(
                "Ignoring AuthCodeCommand {CommandId} for unknown or already completed RequestId={RequestId}",
                command.CommandId,
                command.RequestId);
            return false;
        }

        // Never log command.Code.
        return tcs.TrySetResult(command.Code);
    }

    private static CancellationTokenSource? CreateExpiryCts(DateTimeOffset? expiresAt)
    {
        if (expiresAt is null)
        {
            return null;
        }

        var remaining = expiresAt.Value - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            var expired = new CancellationTokenSource();
            expired.Cancel();
            return expired;
        }

        return new CancellationTokenSource(remaining);
    }
}

/// <summary>
/// Adapts <see cref="IRunnerChannelClient"/> to <see cref="IHarnessEventSink"/>.
/// </summary>
public sealed class RunnerHarnessEventSink(IRunnerChannelClient channelClient) : IHarnessEventSink
{
    private readonly IRunnerChannelClient _channelClient =
        channelClient ?? throw new ArgumentNullException(nameof(channelClient));

    public Task LogAsync(
        RunLogLevel level,
        string text,
        CancellationToken cancellationToken = default) =>
        _channelClient.SendLogAsync(level, RunLogSource.Harness, text, cancellationToken);

    public Task SendAgentMessageAsync(
        Guid messageId,
        string content,
        bool isFinal = false,
        CancellationToken cancellationToken = default) =>
        _channelClient.SendAgentMessageAsync(messageId, content, isFinal, cancellationToken);

    public Task RequestUserInputAsync(
        Guid requestId,
        string question,
        IReadOnlyList<string>? options = null,
        CancellationToken cancellationToken = default) =>
        _channelClient.RequestUserInputAsync(requestId, question, options, cancellationToken);

    public Task ReportSessionStateAsync(
        string sessionBundleBase64,
        CancellationToken cancellationToken = default) =>
        _channelClient.SendSessionStateAsync(sessionBundleBase64, cancellationToken);
}
