using System.Net;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace PodRunner.Client;

public sealed class RunnerChannelClient : IRunnerChannelClient
{
    private readonly RunnerChannelOptions _options;
    private readonly ILogger<RunnerChannelClient> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly HubConnection _connection;
    private readonly OutboundEventQueue _outboundQueue;
    private readonly InboundCommandDispatcher _inboundDispatcher;

    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly SemaphoreSlim _flushSignal = new(0, 1);

    private int _currentStatus = (int)RunStatus.Starting;
    private int _started;
    private int _flushScheduled;
    private volatile bool _stopReconnecting;
    private bool _disposed;

    private Task? _flushLoopTask;
    private Task? _heartbeatLoopTask;

    public RunnerChannelClient(
        RunnerChannelOptions options,
        ILogger<RunnerChannelClient> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _outboundQueue = new OutboundEventQueue(options.RunId, options.MaxPendingEvents, _timeProvider);
        _inboundDispatcher = new InboundCommandDispatcher(options.RunId, _logger, TryAckCommandAsync);

        var hubUri = options.BuildHubUri();
        var retryPolicy = new RunnerReconnectPolicy(
            options.ReconnectDelays,
            ctx => _stopReconnecting || IsAuthFailure(ctx.RetryReason));

        _connection = new HubConnectionBuilder()
            .WithUrl(hubUri, httpOptions =>
            {
                httpOptions.AccessTokenProvider = () => Task.FromResult<string?>(_options.AuthToken);
                // ADR-002 §1 / T2.2: ControlPlane SignalR traffic (HTTP + WebSocket) must always bypass HTTP_PROXY/HTTPS_PROXY.
                httpOptions.HttpMessageHandlerFactory = handler =>
                {
                    if (handler is HttpClientHandler httpClientHandler)
                    {
                        httpClientHandler.UseProxy = false;
                    }
                    else if (handler is SocketsHttpHandler socketsHandler)
                    {
                        socketsHandler.UseProxy = false;
                    }

                    return handler;
                };
                httpOptions.WebSocketConfiguration = ws => ws.Proxy = null;
                options.ConfigureHttpConnection?.Invoke(httpOptions);
            })
            .AddJsonProtocol(protocol => ProtocolJson.Configure(protocol.PayloadSerializerOptions))
            .WithAutomaticReconnect(retryPolicy)
            .Build();

        RegisterCommandHandlers();
        RegisterConnectionLifecycleHandlers();
    }

    public ChannelReader<IControlPlaneCommand> Commands => _inboundDispatcher.Commands;

    public CancellationToken CancellationRequestedToken => _inboundDispatcher.CancellationRequestedToken;

    public string? CancellationReason => _inboundDispatcher.CancellationReason;

    public RunStatus CurrentStatus => (RunStatus)Volatile.Read(ref _currentStatus);

    public bool IsConnected => _connection.State == HubConnectionState.Connected;

    public async Task ConnectAndReportReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            throw new InvalidOperationException("ConnectAndReportReadyAsync has already been called on this client.");
        }

        try
        {
            await _connection.StartAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Connected to ControlPlane hub for run {RunId} as pod {PodName}",
                _options.RunId,
                _options.PodName);

            _flushLoopTask = Task.Run(() => FlushLoopAsync(_lifecycleCts.Token), CancellationToken.None);
            _heartbeatLoopTask = Task.Run(() => HeartbeatLoopAsync(_lifecycleCts.Token), CancellationToken.None);

            var ackTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_outboundQueue.Enqueue(
                seq => new PodReadyEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _options.RunId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    PodName: _options.PodName,
                    RunnerVersion: _options.RunnerVersion,
                    ProtocolVersion: _options.ProtocolVersion),
                ackTcs))
            {
                SignalFlush();
            }

            var ack = await ackTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!ack.Accepted)
            {
                _stopReconnecting = true;
                throw new RunnerProtocolException(
                    ack.RejectCode ?? EventRejectCode.None,
                    ack.ErrorMessage ?? $"PodReadyEvent rejected with code {ack.RejectCode}.");
            }
        }
        catch
        {
            _stopReconnecting = true;
            await StopBackgroundLoopsAndConnectionAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SendStatusChangedAsync(
        RunStatus newStatus,
        string? message = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (newStatus.IsTerminal())
        {
            throw new ArgumentException(
                "Terminal statuses must be reported via SendCompletedAsync, not SendStatusChangedAsync.",
                nameof(newStatus));
        }

        // Update _currentStatus and assign sequence atomically under the outbound queue lock
        // so concurrent callers cannot produce out-of-order status transitions.
        if (_outboundQueue.Enqueue(
            seq =>
            {
                var previous = (RunStatus)Interlocked.Exchange(ref _currentStatus, (int)newStatus);
                return new RunStatusChangedEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _options.RunId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    Status: newStatus,
                    PreviousStatus: previous,
                    Message: message);
            }))
        {
            SignalFlush();
        }

        return Task.CompletedTask;
    }

    public Task SendLogAsync(
        RunLogLevel level,
        RunLogSource source,
        string text,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(text);

        if (_outboundQueue.EnqueueLog(level, source, text))
        {
            SignalFlush();
        }

        return Task.CompletedTask;
    }

    public Task SendAgentMessageAsync(
        Guid messageId,
        string content,
        bool isFinal = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(content);

        if (_outboundQueue.Enqueue(
            seq => new AgentMessageEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                MessageId: messageId,
                Content: content,
                IsFinal: isFinal)))
        {
            SignalFlush();
        }

        return Task.CompletedTask;
    }

    public Task RequestAuthAsync(
        Guid requestId,
        string authUrl,
        string? instructions = null,
        DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(authUrl);

        if (_outboundQueue.Enqueue(
            seq => new AuthRequiredEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                RequestId: requestId,
                AuthUrl: authUrl,
                Instructions: instructions,
                ExpiresAt: expiresAt)))
        {
            SignalFlush();
        }

        return Task.CompletedTask;
    }

    public Task SendHarnessSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var normalized = sessionId.Trim();
        if (_outboundQueue.Enqueue(
            seq => new HarnessSessionUpdatedEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                SessionId: normalized)))
        {
            SignalFlush();
        }

        return Task.CompletedTask;
    }

    public async Task SendCompletedAsync(
        RunOutcome outcome,
        string? summary = null,
        string? errorCode = null,
        string? errorMessage = null,
        DateTimeOffset? retryAfter = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var ackTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_outboundQueue.Enqueue(
            seq =>
            {
                Volatile.Write(ref _currentStatus, (int)outcome.ToRunStatus());
                return new RunCompletedEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _options.RunId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    Outcome: outcome,
                    Summary: summary,
                    ErrorCode: errorCode,
                    ErrorMessage: errorMessage,
                    RetryAfter: retryAfter);
            },
            ackTcs,
            isTerminal: true))
        {
            SignalFlush();
        }

        try
        {
            await ackTcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stopReconnecting = true;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        _stopReconnecting = true;
        await StopBackgroundLoopsAndConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopReconnecting = true;

        await StopBackgroundLoopsAndConnectionAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
        _inboundDispatcher.Dispose();
        _lifecycleCts.Dispose();
        _flushSignal.Dispose();
    }

    private void RegisterCommandHandlers()
    {
        _connection.On<StartTaskCommand>(
            nameof(IRunnerClient.StartTaskAsync),
            cmd => _inboundDispatcher.DispatchAsync(cmd));

        _connection.On<UserMessageCommand>(
            nameof(IRunnerClient.ReceiveUserMessageAsync),
            cmd => _inboundDispatcher.DispatchAsync(cmd));

        _connection.On<AuthCodeCommand>(
            nameof(IRunnerClient.ReceiveAuthCodeAsync),
            cmd => _inboundDispatcher.DispatchAsync(cmd));

        _connection.On<CancelTaskCommand>(
            nameof(IRunnerClient.CancelTaskAsync),
            cmd => _inboundDispatcher.DispatchAsync(cmd));
    }

    private void RegisterConnectionLifecycleHandlers()
    {
        _connection.Reconnecting += error =>
        {
            if (IsAuthFailure(error))
            {
                _stopReconnecting = true;
                _logger.LogWarning(error, "SignalR authentication failed for run {RunId}; stopping reconnects", _options.RunId);
            }
            else
            {
                _logger.LogWarning(error, "SignalR connection lost for run {RunId}; reconnecting...", _options.RunId);
            }

            return Task.CompletedTask;
        };

        _connection.Reconnected += connectionId =>
        {
            _logger.LogInformation(
                "SignalR connection restored for run {RunId} (connectionId={ConnectionId}); flushing pending events",
                _options.RunId,
                connectionId);
            SignalFlush();
            return Task.CompletedTask;
        };

        _connection.Closed += error =>
        {
            if (IsAuthFailure(error))
            {
                _stopReconnecting = true;
                if (_outboundQueue.IsTerminalSent)
                {
                    // ADR-002 §2: 401/403 after RunCompletedEvent means run is already finished.
                    _logger.LogInformation(
                        "SignalR connection closed with 401/403 after terminal event for run {RunId}; treating run as completed",
                        _options.RunId);
                    _outboundQueue.CompleteAllPendingWithAccepted(_outboundQueue.LastCommittedSequence);
                }
                else
                {
                    _logger.LogError(error, "SignalR connection closed due to authentication failure for run {RunId}", _options.RunId);
                    _outboundQueue.FailAllPending(new RunnerProtocolException(
                        EventRejectCode.Unauthorized,
                        "SignalR connection closed due to authentication failure."));
                }
            }
            else if (error is not null && !_stopReconnecting)
            {
                _logger.LogError(error, "SignalR connection closed unexpectedly for run {RunId}", _options.RunId);
                _outboundQueue.FailAllPending(error);
            }
            else
            {
                _logger.LogInformation("SignalR connection closed for run {RunId}", _options.RunId);
            }

            return Task.CompletedTask;
        };
    }

    private async Task TryAckCommandAsync(CommandAck ack)
    {
        try
        {
            if (_connection.State == HubConnectionState.Connected)
            {
                await _connection.InvokeAsync(
                    nameof(IControlPlaneHub.AckCommandAsync),
                    ack,
                    _lifecycleCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to send CommandAck for command {CommandId}; server will redeliver on reconnect",
                ack.CommandId);
        }
    }

    private void SignalFlush()
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _flushScheduled, 1) == 0)
        {
            try
            {
                _flushSignal.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore if disposing concurrently.
            }
        }
    }

    private async Task FlushLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _flushSignal.WaitAsync(ct).ConfigureAwait(false);
                Volatile.Write(ref _flushScheduled, 0);

                var consecutiveConnectedFailures = 0;
                while (!ct.IsCancellationRequested)
                {
                    var next = _outboundQueue.TryPeekNext();
                    if (next is null)
                    {
                        break;
                    }

                    if (_connection.State != HubConnectionState.Connected)
                    {
                        // Wait for Reconnected event to re-signal flush.
                        break;
                    }

                    EventAck ack;
                    try
                    {
                        ack = await InvokeEventAsync(next.Event, ct).ConfigureAwait(false);
                        consecutiveConnectedFailures = 0;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (IsAuthFailure(ex) && _outboundQueue.IsTerminalSent)
                    {
                        // ADR-002 §2: 401/403 after RunCompletedEvent means run is already finished.
                        _stopReconnecting = true;
                        _outboundQueue.CompleteAllPendingWithAccepted(next.Event.Sequence);
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to send event {EventType} (seq={Sequence}); will retry after reconnect",
                            next.Event.GetType().Name,
                            next.Event.Sequence);

                        if (_connection.State == HubConnectionState.Connected)
                        {
                            consecutiveConnectedFailures++;
                            if (consecutiveConnectedFailures >= 5)
                            {
                                _logger.LogError(
                                    ex,
                                    "Event {EventType} (seq={Sequence}) failed {Count} consecutive times on an active connection; aborting outbound flush.",
                                    next.Event.GetType().Name,
                                    next.Event.Sequence,
                                    consecutiveConnectedFailures);
                                _stopReconnecting = true;
                                _outboundQueue.FailAllPending(ex);
                                return;
                            }

                            var backoffMs = Math.Min(2000, 100 * (1 << (consecutiveConnectedFailures - 1)));
                            await Task.Delay(TimeSpan.FromMilliseconds(backoffMs), _timeProvider, ct).ConfigureAwait(false);
                            continue;
                        }

                        break;
                    }

                    var ackOutcome = HandleEventAck(next, ack);
                    if (ackOutcome == AckHandleOutcome.StopLoop)
                    {
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            _outboundQueue.MarkExited();
        }
    }

    private enum AckHandleOutcome
    {
        Continue,
        StopLoop
    }

    private AckHandleOutcome HandleEventAck(PendingEvent sent, EventAck ack)
    {
        if (ack.Accepted)
        {
            var committedUpTo = Math.Max(sent.Event.Sequence, ack.LastCommittedSequence);
            _outboundQueue.RemoveCommittedUpTo(committedUpTo, ack);

            if (sent.Event is RunCompletedEvent)
            {
                _stopReconnecting = true;
            }

            return AckHandleOutcome.Continue;
        }

        switch (ack.RejectCode)
        {
            case EventRejectCode.SequenceGap:
                _logger.LogWarning(
                    "Server reported SequenceGap for seq={Sequence} (lastCommitted={LastCommitted}); checking outbound buffer",
                    sent.Event.Sequence,
                    ack.LastCommittedSequence);

                // If the missing sequence is no longer in our buffer, retrying would spin in a tight loop.
                if (!_outboundQueue.TryRewindForSequenceGap(ack, out var firstRemainingSeq))
                {
                    _stopReconnecting = true;
                    _outboundQueue.FailAllPending(new RunnerProtocolException(
                        EventRejectCode.SequenceGap,
                        ack.ErrorMessage ?? $"Unrecoverable sequence gap: server expected {ack.LastCommittedSequence + 1}, earliest buffered is {firstRemainingSeq?.ToString() ?? "none"}."));
                    return AckHandleOutcome.StopLoop;
                }

                return AckHandleOutcome.Continue;

            case EventRejectCode.ProtocolVersionMismatch:
                _stopReconnecting = true;
                _outboundQueue.FailAllPending(new RunnerProtocolException(
                    EventRejectCode.ProtocolVersionMismatch,
                    ack.ErrorMessage ?? "Protocol version mismatch."));
                return AckHandleOutcome.StopLoop;

            case EventRejectCode.RunAlreadyTerminal:
                _stopReconnecting = true;
                if (_outboundQueue.IsTerminalSent)
                {
                    _outboundQueue.CompleteAllPendingWithAccepted(sent.Event.Sequence);
                }
                else
                {
                    _outboundQueue.FailAllPending(new RunnerProtocolException(
                        EventRejectCode.RunAlreadyTerminal,
                        ack.ErrorMessage ?? "Run is already terminal on ControlPlane."));
                }

                return AckHandleOutcome.StopLoop;

            case EventRejectCode.Unauthorized:
                _stopReconnecting = true;
                if (_outboundQueue.IsTerminalSent)
                {
                    _outboundQueue.CompleteAllPendingWithAccepted(sent.Event.Sequence);
                }
                else
                {
                    _outboundQueue.FailAllPending(new RunnerProtocolException(
                        EventRejectCode.Unauthorized,
                        ack.ErrorMessage ?? "Unauthorized."));
                }

                return AckHandleOutcome.StopLoop;

            default:
                _logger.LogError(
                    "Event {EventType} (seq={Sequence}) rejected with {RejectCode}: {Error}",
                    sent.Event.GetType().Name,
                    sent.Event.Sequence,
                    ack.RejectCode,
                    ack.ErrorMessage);
                _outboundQueue.FailSinglePendingAndResequence(
                    sent,
                    ack.LastCommittedSequence,
                    new RunnerProtocolException(
                        ack.RejectCode ?? EventRejectCode.None,
                        ack.ErrorMessage ?? $"Event rejected with {ack.RejectCode}."));
                return AckHandleOutcome.Continue;
        }
    }

    private Task<EventAck> InvokeEventAsync(IRunnerEvent evt, CancellationToken ct) => evt switch
    {
        PodReadyEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportPodReadyAsync), e, ct),
        RunStatusChangedEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportStatusChangedAsync), e, ct),
        RunLogEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportLogAsync), e, ct),
        AgentMessageEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportAgentMessageAsync), e, ct),
        AuthRequiredEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.RequestAuthAsync), e, ct),
        HarnessSessionUpdatedEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportHarnessSessionAsync), e, ct),
        RunCompletedEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportCompletedAsync), e, ct),
        _ => throw new NotSupportedException($"Unsupported runner event type: {evt.GetType().Name}")
    };

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.HeartbeatInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_stopReconnecting || _connection.State != HubConnectionState.Connected)
                {
                    continue;
                }

                var msg = new HeartbeatMessage(
                    RunId: _options.RunId,
                    Status: CurrentStatus,
                    LastSequence: _outboundQueue.NextSequence,
                    Timestamp: _timeProvider.GetUtcNow());

                try
                {
                    var ack = await _connection.InvokeAsync<HeartbeatAck>(
                        nameof(IControlPlaneHub.HeartbeatAsync),
                        msg,
                        ct).ConfigureAwait(false);

                    if (ack.CancelRequested)
                    {
                        _logger.LogInformation("ControlPlane requested cancellation via heartbeat for run {RunId}", _options.RunId);
                        _inboundDispatcher.SignalCancelRequested();
                    }

                    // Reconcile any lost EventAcks via HeartbeatAck.LastCommittedSequence
                    _outboundQueue.ReconcileCommittedSequence(ack.LastCommittedSequence);

                    if (_outboundQueue.HasUncommitted)
                    {
                        SignalFlush();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (IsAuthFailure(ex) && _outboundQueue.IsTerminalSent)
                {
                    _stopReconnecting = true;
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Heartbeat failed for run {RunId}", _options.RunId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task StopBackgroundLoopsAndConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_lifecycleCts.IsCancellationRequested)
            {
                await _lifecycleCts.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
        }

        if (_flushLoopTask is not null)
        {
            try
            {
                await _flushLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Already logged inside loop.
            }
        }

        if (_heartbeatLoopTask is not null)
        {
            try
            {
                await _heartbeatLoopTask.ConfigureAwait(false);
            }
            catch
            {
                // Already logged inside loop.
            }
        }

        if (_connection.State != HubConnectionState.Disconnected)
        {
            try
            {
                await _connection.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error while stopping SignalR connection for run {RunId}", _options.RunId);
            }
        }
    }

    internal static bool IsAuthFailure(Exception? ex)
    {
        if (ex is null)
        {
            return false;
        }

        if (ex is AggregateException agg)
        {
            foreach (var inner in agg.Flatten().InnerExceptions)
            {
                if (IsAuthFailure(inner))
                {
                    return true;
                }
            }

            return false;
        }

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
            {
                return true;
            }
        }

        return false;
    }
}
