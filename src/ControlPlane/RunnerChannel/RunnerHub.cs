using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

/// <summary>
/// SignalR hub at <see cref="ProtocolConstants.RunnerHubPath"/> handling bidirectional
/// communication between ControlPlane and PodRunner per ADR-002.
/// </summary>
[Authorize(AuthenticationSchemes = RunnerAuthenticationDefaults.Scheme)]
public sealed class RunnerHub(
    RunnerConnectionRegistry connectionRegistry,
    RunnerEventProcessor eventProcessor,
    IRunnerTokenService tokenService,
    ILogger<RunnerHub> logger) : Hub<IRunnerClient>, IControlPlaneHub
{
    public override async Task OnConnectedAsync()
    {
        if (!RunnerBearerAuthenticationHandler.TryExtractClaims(Context.User, out var claims) ||
            claims is null ||
            !tokenService.IsSessionAllowed(claims))
        {
            Context.Abort();
            return;
        }

        var lifetimeFeature = Context.Features.Get<IConnectionLifetimeFeature>();
        var abortCallback = lifetimeFeature is not null
            ? (Action)lifetimeFeature.Abort
            : Context.Abort;

        connectionRegistry.RegisterConnection(claims.RunId, Context.ConnectionId, abortCallback);
        logger.LogInformation(
            "PodRunner connected: RunId={RunId}, Pod={PodName}, ConnectionId={ConnectionId}",
            claims.RunId,
            claims.PodName,
            Context.ConnectionId);

        await base.OnConnectedAsync().ConfigureAwait(false);

        // Replay any unacknowledged commands queued while the runner was disconnected.
        await connectionRegistry.ReplayPendingCommandsAsync(claims.RunId, Context.ConnectionAborted).ConfigureAwait(false);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (RunnerBearerAuthenticationHandler.TryExtractClaims(Context.User, out var claims) && claims is not null)
        {
            connectionRegistry.UnregisterConnection(claims.RunId, Context.ConnectionId);
            logger.LogInformation(
                exception,
                "PodRunner disconnected: RunId={RunId}, ConnectionId={ConnectionId}",
                claims.RunId,
                Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }

    public Task<EventAck> ReportPodReadyAsync(PodReadyEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> ReportStatusChangedAsync(RunStatusChangedEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> ReportLogAsync(RunLogEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> ReportAgentMessageAsync(AgentMessageEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> RequestAuthAsync(AuthRequiredEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> RequestUserInputAsync(UserInputRequiredEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> ReportSessionStateAsync(SessionStateUpdatedEvent evt) =>
        HandleEventAsync(evt);

    public Task<EventAck> ReportCompletedAsync(RunCompletedEvent evt) =>
        HandleEventAsync(evt);

    public Task AckCommandAsync(CommandAck ack)
    {
        if (!RunnerBearerAuthenticationHandler.TryExtractClaims(Context.User, out var claims) ||
            claims is null ||
            !tokenService.IsSessionAllowed(claims))
        {
            Context.Abort();
            throw new HubException("Unauthorized runner connection.");
        }

        if (ack.RunId != claims.RunId)
        {
            logger.LogWarning(
                "SECURITY: Runner token sub={TokenRunId} sent CommandAck for RunId={PayloadRunId}",
                claims.RunId,
                ack.RunId);
            throw new HubException("Unauthorized CommandAck RunId.");
        }

        if (!ack.Accepted)
        {
            logger.LogWarning(
                "Runner rejected command {CommandId} for run {RunId}: {ErrorMessage}",
                ack.CommandId,
                claims.RunId,
                ack.ErrorMessage);
        }

        connectionRegistry.AcknowledgeCommand(claims.RunId, ack.CommandId);
        return Task.CompletedTask;
    }

    public Task<HeartbeatAck> HeartbeatAsync(HeartbeatMessage message)
    {
        if (!RunnerBearerAuthenticationHandler.TryExtractClaims(Context.User, out var claims) ||
            claims is null ||
            !tokenService.IsSessionAllowed(claims))
        {
            Context.Abort();
            throw new HubException("Unauthorized runner connection.");
        }

        return eventProcessor.ProcessHeartbeatAsync(claims, message, Context.ConnectionAborted);
    }

    private Task<EventAck> HandleEventAsync(IRunnerEvent evt)
    {
        if (!RunnerBearerAuthenticationHandler.TryExtractClaims(Context.User, out var claims) || claims is null)
        {
            Context.Abort();
            return Task.FromResult(new EventAck(
                evt.EventId,
                evt.Sequence,
                Accepted: false,
                Duplicate: false,
                LastCommittedSequence: 0,
                EventRejectCode.Unauthorized,
                "Missing runner claims."));
        }

        if (!tokenService.IsSessionAllowed(claims))
        {
            Context.Abort();
            return Task.FromResult(new EventAck(
                evt.EventId,
                evt.Sequence,
                Accepted: false,
                Duplicate: false,
                LastCommittedSequence: 0,
                EventRejectCode.Unauthorized,
                "Runner token is expired or revoked."));
        }

        return eventProcessor.ProcessEventAsync(claims, evt, Context.ConnectionAborted);
    }
}
