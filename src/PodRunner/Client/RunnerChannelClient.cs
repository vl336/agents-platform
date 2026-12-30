using System.Collections.Concurrent;
using System.Net;
using System.Text;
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

    private readonly Channel<IControlPlaneCommand> _commandsChannel =
        Channel.CreateUnbounded<IControlPlaneCommand>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false
        });

    private readonly ConcurrentDictionary<Guid, byte> _processedCommandIds = new();
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly CancellationTokenSource _cancelRequestedCts = new();

    private readonly Lock _outboundLock = new();
    private readonly LinkedList<PendingEvent> _pendingEvents = new();
    private readonly SemaphoreSlim _flushSignal = new(0, 1);

    private string _currentToken;
    private bool _tokenRotatedSinceConnect;
    private string? _cancellationReason;
    private long _nextSequence;
    private long _lastCommittedSequence;
    private int _droppedLogCount;
    private int _currentStatus = (int)RunStatus.Starting;
    private int _started;
    private int _flushScheduled;
    private bool _flushLoopExited;
    private Exception? _fatalError;
    private volatile bool _stopReconnecting;
    private volatile bool _terminalSent;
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
        _currentToken = options.AuthToken;

        var hubUri = options.BuildHubUri();
        var retryPolicy = new RunnerReconnectPolicy(
            options.ReconnectDelays,
            ctx => _stopReconnecting || IsAuthFailure(ctx.RetryReason));

        _connection = new HubConnectionBuilder()
            .WithUrl(hubUri, httpOptions =>
            {
                httpOptions.AccessTokenProvider = () =>
                {
                    Volatile.Write(ref _tokenRotatedSinceConnect, false);
                    return Task.FromResult<string?>(Volatile.Read(ref _currentToken));
                };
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

    public ChannelReader<IControlPlaneCommand> Commands => _commandsChannel.Reader;

    public CancellationToken CancellationRequestedToken => _cancelRequestedCts.Token;

    public string? CancellationReason => Volatile.Read(ref _cancellationReason);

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
            EnqueueEventLocked(
                seq => new PodReadyEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _options.RunId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    PodName: _options.PodName,
                    RunnerVersion: _options.RunnerVersion,
                    ProtocolVersion: _options.ProtocolVersion),
                ackTcs);

            SignalFlush();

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

        // Update _currentStatus and assign _nextSequence atomically under _outboundLock
        // so concurrent callers cannot produce out-of-order status transitions.
        EnqueueEventLocked(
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
            },
            ackTcs: null);

        SignalFlush();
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

        var chunks = LogChunker.Split(text, ProtocolConstants.MaxLogChunkBytes);
        var enqueuedAny = false;

        lock (_outboundLock)
        {
            if (_flushLoopExited)
            {
                return Task.CompletedTask;
            }

            foreach (var chunk in chunks)
            {
                // ADR-002 §5: drop RunLogEvent BEFORE assigning Sequence on buffer overflow.
                // Reserve one slot if a truncation marker needs to be emitted first.
                var requiredSlots = _droppedLogCount > 0 ? 2 : 1;
                if (_pendingEvents.Count + requiredSlots > _options.MaxPendingEvents)
                {
                    _droppedLogCount++;
                    continue;
                }

                FlushDroppedLogsMarkerUnsafe();

                var seq = ++_nextSequence;
                var evt = new RunLogEvent(
                    EventId: Guid.NewGuid(),
                    RunId: _options.RunId,
                    Sequence: seq,
                    Timestamp: _timeProvider.GetUtcNow(),
                    Level: level,
                    Source: source,
                    Text: chunk);

                _pendingEvents.AddLast(new PendingEvent(evt, null));
                enqueuedAny = true;
            }
        }

        if (enqueuedAny)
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

        EnqueueEventLocked(
            seq => new AgentMessageEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                MessageId: messageId,
                Content: content,
                IsFinal: isFinal),
            ackTcs: null);

        SignalFlush();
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

        EnqueueEventLocked(
            seq => new AuthRequiredEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                RequestId: requestId,
                AuthUrl: authUrl,
                Instructions: instructions,
                ExpiresAt: expiresAt),
            ackTcs: null);

        SignalFlush();
        return Task.CompletedTask;
    }

    public Task RequestUserInputAsync(
        Guid requestId,
        string question,
        IReadOnlyList<string>? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        EnqueueEventLocked(
            seq => new UserInputRequiredEvent(
                EventId: Guid.NewGuid(),
                RunId: _options.RunId,
                Sequence: seq,
                Timestamp: _timeProvider.GetUtcNow(),
                RequestId: requestId,
                Question: question,
                Options: options),
            ackTcs: null);

        SignalFlush();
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

        _terminalSent = true;

        var ackTcs = new TaskCompletionSource<EventAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueEventLocked(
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
            ackTcs);

        SignalFlush();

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
        _commandsChannel.Writer.TryComplete();

        await _connection.DisposeAsync().ConfigureAwait(false);
        _lifecycleCts.Dispose();
        _cancelRequestedCts.Dispose();
        _flushSignal.Dispose();
    }

    private void RegisterCommandHandlers()
    {
        _connection.On<StartTaskCommand>(
            nameof(IRunnerClient.StartTaskAsync),
            cmd => HandleCommandAsync(cmd));

        _connection.On<UserMessageCommand>(
            nameof(IRunnerClient.ReceiveUserMessageAsync),
            cmd => HandleCommandAsync(cmd));

        _connection.On<UserInputResponseCommand>(
            nameof(IRunnerClient.ReceiveUserInputResponseAsync),
            cmd => HandleCommandAsync(cmd));

        _connection.On<AuthCodeCommand>(
            nameof(IRunnerClient.ReceiveAuthCodeAsync),
            cmd => HandleCommandAsync(cmd));

        _connection.On<CancelTaskCommand>(
            nameof(IRunnerClient.CancelTaskAsync),
            cmd => HandleCommandAsync(cmd));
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
                if (_terminalSent)
                {
                    // ADR-002 §2: 401/403 after RunCompletedEvent means run is already finished.
                    _logger.LogInformation(
                        "SignalR connection closed with 401/403 after terminal event for run {RunId}; treating run as completed",
                        _options.RunId);
                    CompleteAllPendingWithAccepted(Interlocked.Read(ref _lastCommittedSequence));
                }
                else
                {
                    _logger.LogError(error, "SignalR connection closed due to authentication failure for run {RunId}", _options.RunId);
                    FailAllPending(new RunnerProtocolException(
                        EventRejectCode.Unauthorized,
                        "SignalR connection closed due to authentication failure."));
                }
            }
            else if (error is not null && !_stopReconnecting)
            {
                _logger.LogError(error, "SignalR connection closed unexpectedly for run {RunId}", _options.RunId);
                FailAllPending(error);
            }
            else
            {
                _logger.LogInformation("SignalR connection closed for run {RunId}", _options.RunId);
            }

            return Task.CompletedTask;
        };
    }

    private async Task HandleCommandAsync(IControlPlaneCommand command)
    {
        if (command.RunId != _options.RunId)
        {
            _logger.LogWarning(
                "Ignoring command {CommandId} with mismatched RunId {CommandRunId} (expected {ExpectedRunId})",
                command.CommandId,
                command.RunId,
                _options.RunId);

            await TryAckCommandAsync(new CommandAck(
                command.CommandId,
                _options.RunId,
                Accepted: false,
                Duplicate: false,
                ErrorMessage: "RunId mismatch.")).ConfigureAwait(false);
            return;
        }

        var isNew = _processedCommandIds.TryAdd(command.CommandId, 0);
        if (!isNew)
        {
            _logger.LogDebug(
                "Duplicate command {CommandType} ({CommandId}) ignored; sending duplicate ack",
                command.GetType().Name,
                command.CommandId);

            await TryAckCommandAsync(new CommandAck(
                command.CommandId,
                _options.RunId,
                Accepted: true,
                Duplicate: true)).ConfigureAwait(false);
            return;
        }

        // ADR-002 §2: never log AuthCodeCommand.Code
        if (command is AuthCodeCommand authCmd)
        {
            _logger.LogInformation(
                "Received AuthCodeCommand {CommandId} for request {RequestId}",
                authCmd.CommandId,
                authCmd.RequestId);
        }
        else
        {
            _logger.LogInformation(
                "Received command {CommandType} ({CommandId}) for run {RunId}",
                command.GetType().Name,
                command.CommandId,
                _options.RunId);
        }

        if (command is CancelTaskCommand cancelCmd)
        {
            Interlocked.CompareExchange(ref _cancellationReason, cancelCmd.Reason, null);
        }

        // Write to channel BEFORE cancelling token so readers observe the command without racing.
        _commandsChannel.Writer.TryWrite(command);

        if (command is CancelTaskCommand)
        {
            TrySignalCancelRequested();
        }

        await TryAckCommandAsync(new CommandAck(
            command.CommandId,
            _options.RunId,
            Accepted: true,
            Duplicate: false)).ConfigureAwait(false);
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

    private void EnqueueEventLocked(
        Func<long, IRunnerEvent> eventFactory,
        TaskCompletionSource<EventAck>? ackTcs)
    {
        Exception? alreadyExitedError = null;
        var alreadyExited = false;
        long committedSeq = 0;

        lock (_outboundLock)
        {
            if (_flushLoopExited)
            {
                alreadyExited = true;
                alreadyExitedError = _fatalError;
                committedSeq = _lastCommittedSequence;
            }
            else
            {
                FlushDroppedLogsMarkerUnsafe();
                var seq = ++_nextSequence;
                var evt = eventFactory(seq);
                _pendingEvents.AddLast(new PendingEvent(evt, ackTcs));
            }
        }

        if (alreadyExited && ackTcs is not null)
        {
            if (alreadyExitedError is not null)
            {
                ackTcs.TrySetException(alreadyExitedError);
            }
            else if (_terminalSent)
            {
                ackTcs.TrySetResult(new EventAck(Guid.Empty, committedSeq, Accepted: true, Duplicate: false, committedSeq));
            }
            else
            {
                ackTcs.TrySetException(new InvalidOperationException("Runner channel is not active."));
            }
        }
    }

    private void FlushDroppedLogsMarkerUnsafe()
    {
        if (_droppedLogCount <= 0)
        {
            return;
        }

        var dropped = _droppedLogCount;
        _droppedLogCount = 0;

        var seq = ++_nextSequence;
        var marker = new RunLogEvent(
            EventId: Guid.NewGuid(),
            RunId: _options.RunId,
            Sequence: seq,
            Timestamp: _timeProvider.GetUtcNow(),
            Level: RunLogLevel.Warning,
            Source: RunLogSource.Runner,
            Text: $"[truncated {dropped} log chunk(s) due to outbound buffer overflow]");

        _pendingEvents.AddLast(new PendingEvent(marker, null));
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
                    PendingEvent? next;
                    lock (_outboundLock)
                    {
                        if (_pendingEvents.Count == 0 && _droppedLogCount > 0)
                        {
                            FlushDroppedLogsMarkerUnsafe();
                        }

                        next = _pendingEvents.First?.Value;
                    }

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
                    catch (Exception ex) when (IsAuthFailure(ex) && _terminalSent)
                    {
                        // ADR-002 §2: 401/403 after RunCompletedEvent means run is already finished.
                        _stopReconnecting = true;
                        CompleteAllPendingWithAccepted(next.Event.Sequence);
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
                                FailAllPending(ex);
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

                    if (ackOutcome == AckHandleOutcome.WaitForReconnect)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), _timeProvider, ct).ConfigureAwait(false);
                        break;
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
            List<TaskCompletionSource<EventAck>>? remaining = null;
            Exception? fatal;
            long lastCommitted;

            lock (_outboundLock)
            {
                _flushLoopExited = true;
                fatal = _fatalError;
                lastCommitted = _lastCommittedSequence;

                while (_pendingEvents.First is not null)
                {
                    var item = _pendingEvents.First.Value;
                    _pendingEvents.RemoveFirst();
                    if (item.AckTcs is not null)
                    {
                        remaining ??= [];
                        remaining.Add(item.AckTcs);
                    }
                }
            }

            if (remaining is not null)
            {
                var exitEx = fatal ?? new OperationCanceledException("Runner channel stopped before event was acknowledged.");
                var syntheticAck = new EventAck(Guid.Empty, lastCommitted, Accepted: true, Duplicate: false, lastCommitted);

                foreach (var tcs in remaining)
                {
                    if (fatal is null && _terminalSent)
                    {
                        tcs.TrySetResult(syntheticAck);
                    }
                    else
                    {
                        tcs.TrySetException(exitEx);
                    }
                }
            }
        }
    }

    private enum AckHandleOutcome
    {
        Continue,
        WaitForReconnect,
        StopLoop
    }

    private AckHandleOutcome HandleEventAck(PendingEvent sent, EventAck ack)
    {
        if (ack.Accepted)
        {
            var committedUpTo = Math.Max(sent.Event.Sequence, ack.LastCommittedSequence);
            RemoveCommittedUpTo(committedUpTo, ack);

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
                RemoveCommittedUpTo(ack.LastCommittedSequence, ack);

                long? firstRemainingSeq;
                lock (_outboundLock)
                {
                    firstRemainingSeq = _pendingEvents.First?.Value.Event.Sequence;
                }

                // If the missing sequence is no longer in our buffer, retrying would spin in a tight loop.
                if (firstRemainingSeq is null || firstRemainingSeq.Value > ack.LastCommittedSequence + 1)
                {
                    _stopReconnecting = true;
                    FailAllPending(new RunnerProtocolException(
                        EventRejectCode.SequenceGap,
                        ack.ErrorMessage ?? $"Unrecoverable sequence gap: server expected {ack.LastCommittedSequence + 1}, earliest buffered is {firstRemainingSeq?.ToString() ?? "none"}."));
                    return AckHandleOutcome.StopLoop;
                }

                return AckHandleOutcome.Continue;

            case EventRejectCode.ProtocolVersionMismatch:
                _stopReconnecting = true;
                FailAllPending(new RunnerProtocolException(
                    EventRejectCode.ProtocolVersionMismatch,
                    ack.ErrorMessage ?? "Protocol version mismatch."));
                return AckHandleOutcome.StopLoop;

            case EventRejectCode.RunAlreadyTerminal:
                _stopReconnecting = true;
                if (_terminalSent)
                {
                    CompleteAllPendingWithAccepted(sent.Event.Sequence);
                }
                else
                {
                    FailAllPending(new RunnerProtocolException(
                        EventRejectCode.RunAlreadyTerminal,
                        ack.ErrorMessage ?? "Run is already terminal on ControlPlane."));
                }

                return AckHandleOutcome.StopLoop;

            case EventRejectCode.Unauthorized:
                if (Volatile.Read(ref _tokenRotatedSinceConnect) && !_terminalSent)
                {
                    // Connection was still authenticated with the pre-rotation token; keep the event buffered
                    // and wait for SignalR automatic reconnect with the rotated _currentToken.
                    _logger.LogInformation(
                        "Event {EventType} (seq={Sequence}) rejected with Unauthorized after token rotation; waiting for reconnect with rotated token.",
                        sent.Event.GetType().Name,
                        sent.Event.Sequence);
                    return AckHandleOutcome.WaitForReconnect;
                }

                _stopReconnecting = true;
                if (_terminalSent)
                {
                    CompleteAllPendingWithAccepted(sent.Event.Sequence);
                }
                else
                {
                    FailAllPending(new RunnerProtocolException(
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
                FailSinglePendingAndResequence(
                    sent,
                    ack.LastCommittedSequence,
                    new RunnerProtocolException(
                        ack.RejectCode ?? EventRejectCode.None,
                        ack.ErrorMessage ?? $"Event rejected with {ack.RejectCode}."));
                return AckHandleOutcome.Continue;
        }
    }

    private void RemoveCommittedUpTo(long sequence, EventAck ack)
    {
        List<TaskCompletionSource<EventAck>>? toComplete = null;

        lock (_outboundLock)
        {
            if (sequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = sequence;
            }

            while (_pendingEvents.First is not null && _pendingEvents.First.Value.Event.Sequence <= sequence)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toComplete ??= [];
                    toComplete.Add(item.AckTcs);
                }
            }
        }

        if (toComplete is not null)
        {
            foreach (var tcs in toComplete)
            {
                tcs.TrySetResult(ack);
            }
        }
    }

    private void CompleteAllPendingWithAccepted(long lastSequence)
    {
        var syntheticAck = new EventAck(Guid.Empty, lastSequence, Accepted: true, Duplicate: false, lastSequence);
        RemoveCommittedUpTo(long.MaxValue, syntheticAck);
    }

    private void FailSinglePendingAndResequence(PendingEvent sent, long lastCommittedSequence, Exception ex)
    {
        lock (_outboundLock)
        {
            if (lastCommittedSequence > _lastCommittedSequence)
            {
                _lastCommittedSequence = lastCommittedSequence;
            }

            var node = _pendingEvents.First;
            while (node is not null)
            {
                if (ReferenceEquals(node.Value, sent))
                {
                    _pendingEvents.Remove(node);
                    break;
                }

                node = node.Next;
            }

            // Re-sequence remaining buffered events contiguously after _lastCommittedSequence
            // so a single non-fatal rejection (e.g. InvalidTransition / PayloadTooLarge) does not
            // cause a permanent SequenceGap on subsequent events.
            var nextSeq = _lastCommittedSequence;
            for (var current = _pendingEvents.First; current is not null; current = current.Next)
            {
                nextSeq++;
                if (current.Value.Event.Sequence != nextSeq)
                {
                    current.Value = current.Value with { Event = WithSequence(current.Value.Event, nextSeq) };
                }
            }

            _nextSequence = nextSeq;
        }

        sent.AckTcs?.TrySetException(ex);
    }

    private static IRunnerEvent WithSequence(IRunnerEvent evt, long sequence) => evt switch
    {
        PodReadyEvent e => e with { Sequence = sequence },
        RunStatusChangedEvent e => e with { Sequence = sequence },
        RunLogEvent e => e with { Sequence = sequence },
        AgentMessageEvent e => e with { Sequence = sequence },
        AuthRequiredEvent e => e with { Sequence = sequence },
        UserInputRequiredEvent e => e with { Sequence = sequence },
        RunCompletedEvent e => e with { Sequence = sequence },
        _ => throw new NotSupportedException($"Unsupported runner event type: {evt.GetType().Name}")
    };

    private void FailAllPending(Exception ex)
    {
        List<TaskCompletionSource<EventAck>>? toFail = null;

        lock (_outboundLock)
        {
            _fatalError ??= ex;
            while (_pendingEvents.First is not null)
            {
                var item = _pendingEvents.First.Value;
                _pendingEvents.RemoveFirst();
                if (item.AckTcs is not null)
                {
                    toFail ??= [];
                    toFail.Add(item.AckTcs);
                }
            }
        }

        if (toFail is not null)
        {
            foreach (var tcs in toFail)
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private Task<EventAck> InvokeEventAsync(IRunnerEvent evt, CancellationToken ct) => evt switch
    {
        PodReadyEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportPodReadyAsync), e, ct),
        RunStatusChangedEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportStatusChangedAsync), e, ct),
        RunLogEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportLogAsync), e, ct),
        AgentMessageEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.ReportAgentMessageAsync), e, ct),
        AuthRequiredEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.RequestAuthAsync), e, ct),
        UserInputRequiredEvent e => _connection.InvokeAsync<EventAck>(nameof(IControlPlaneHub.RequestUserInputAsync), e, ct),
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

                long lastSeq;
                lock (_outboundLock)
                {
                    lastSeq = _nextSequence;
                }

                var msg = new HeartbeatMessage(
                    RunId: _options.RunId,
                    Status: CurrentStatus,
                    LastSequence: lastSeq,
                    Timestamp: _timeProvider.GetUtcNow());

                try
                {
                    var ack = await _connection.InvokeAsync<HeartbeatAck>(
                        nameof(IControlPlaneHub.HeartbeatAsync),
                        msg,
                        ct).ConfigureAwait(false);

                    var shouldReconnectForToken = false;
                    if (!string.IsNullOrWhiteSpace(ack.RefreshedToken))
                    {
                        var previous = Interlocked.Exchange(ref _currentToken, ack.RefreshedToken);
                        if (!string.Equals(previous, ack.RefreshedToken, StringComparison.Ordinal))
                        {
                            Volatile.Write(ref _tokenRotatedSinceConnect, true);
                            shouldReconnectForToken = true;
                        }

                        _logger.LogInformation("Rotated runner authentication token for run {RunId}", _options.RunId);
                    }

                    if (ack.CancelRequested)
                    {
                        _logger.LogInformation("ControlPlane requested cancellation via heartbeat for run {RunId}", _options.RunId);
                        TrySignalCancelRequested();
                    }

                    // Reconcile any lost EventAcks via HeartbeatAck.LastCommittedSequence
                    if (ack.LastCommittedSequence > Interlocked.Read(ref _lastCommittedSequence))
                    {
                        var syntheticAck = new EventAck(
                            Guid.Empty,
                            ack.LastCommittedSequence,
                            Accepted: true,
                            Duplicate: false,
                            ack.LastCommittedSequence);
                        RemoveCommittedUpTo(ack.LastCommittedSequence, syntheticAck);
                    }

                    if (shouldReconnectForToken && !_stopReconnecting && !_terminalSent)
                    {
                        await ReconnectWithRotatedTokenAsync(ct).ConfigureAwait(false);
                    }

                    bool hasUncommitted;
                    lock (_outboundLock)
                    {
                        hasUncommitted = _pendingEvents.Count > 0 || _droppedLogCount > 0;
                    }

                    if (hasUncommitted)
                    {
                        SignalFlush();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (IsAuthFailure(ex) && _terminalSent)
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

    private async Task ReconnectWithRotatedTokenAsync(CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (_stopReconnecting || _terminalSent || ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                _logger.LogInformation(
                    "Reconnecting SignalR hub for run {RunId} with rotated token (attempt {Attempt}/3)",
                    _options.RunId,
                    attempt);

                await _connection.StopAsync(ct).ConfigureAwait(false);
                await _connection.StartAsync(ct).ConfigureAwait(false);
                SignalFlush();
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (attempt < 3)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to reconnect SignalR hub with rotated token for run {RunId} (attempt {Attempt}/3); retrying...",
                    _options.RunId,
                    attempt);
                await Task.Delay(TimeSpan.FromSeconds(attempt), _timeProvider, ct).ConfigureAwait(false);
            }
        }
    }

    private void TrySignalCancelRequested()
    {
        try
        {
            if (!_cancelRequestedCts.IsCancellationRequested)
            {
                _cancelRequestedCts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Ignore if already disposed.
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

    private sealed record PendingEvent(IRunnerEvent Event, TaskCompletionSource<EventAck>? AckTcs);
}
