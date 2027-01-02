using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace ControlPlane.RunnerChannel;

/// <summary>
/// Dispatches individual <see cref="IControlPlaneCommand"/> messages to a connected runner over SignalR.
/// </summary>
internal sealed class RunnerCommandSender(
    IHubContext<RunnerHub, IRunnerClient> hubContext,
    ILogger logger)
{
    public async Task TrySendAsync(string connectionId, IControlPlaneCommand command)
    {
        try
        {
            var client = hubContext.Clients.Client(connectionId);
            switch (command)
            {
                case StartTaskCommand start:
                    await client.StartTaskAsync(start).ConfigureAwait(false);
                    break;
                case UserMessageCommand msg:
                    await client.ReceiveUserMessageAsync(msg).ConfigureAwait(false);
                    break;
                case AuthCodeCommand auth:
                    // Never log auth.Code (ADR-002 §2).
                    await client.ReceiveAuthCodeAsync(auth).ConfigureAwait(false);
                    break;
                case CancelTaskCommand cancel:
                    await client.CancelTaskAsync(cancel).ConfigureAwait(false);
                    break;
                default:
                    logger.LogWarning("Unsupported command type {CommandType}", command.GetType().Name);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Command remains queued and will be replayed on reconnect.
            logger.LogWarning(
                ex,
                "Failed to deliver {CommandType} ({CommandId}) to connection {ConnectionId}; will replay on reconnect.",
                command.GetType().Name,
                command.CommandId,
                connectionId);
        }
    }
}
