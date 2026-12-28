namespace Shared.Protocol;

/// <summary>
/// Commands invoked by Control Plane on a connected PodRunner client.
/// </summary>
public interface IRunnerClient
{
    Task StartTaskAsync(StartTaskCommand command);
    Task ReceiveUserMessageAsync(UserMessageCommand command);
    Task ReceiveUserInputResponseAsync(UserInputResponseCommand command);
    Task ReceiveAuthCodeAsync(AuthCodeCommand command);
    Task CancelTaskAsync(CancelTaskCommand command);
}

/// <summary>
/// Events, command acknowledgements, and heartbeats sent by PodRunner to the Control Plane SignalR hub.
/// </summary>
public interface IControlPlaneHub
{
    Task<EventAck> ReportPodReadyAsync(PodReadyEvent evt);
    Task<EventAck> ReportStatusChangedAsync(RunStatusChangedEvent evt);
    Task<EventAck> ReportLogAsync(RunLogEvent evt);
    Task<EventAck> ReportAgentMessageAsync(AgentMessageEvent evt);
    Task<EventAck> RequestAuthAsync(AuthRequiredEvent evt);
    Task<EventAck> RequestUserInputAsync(UserInputRequiredEvent evt);
    Task<EventAck> ReportSessionStateAsync(SessionStateUpdatedEvent evt);
    Task<EventAck> ReportCompletedAsync(RunCompletedEvent evt);
    Task AckCommandAsync(CommandAck ack);
    Task<HeartbeatAck> HeartbeatAsync(HeartbeatMessage message);
}
