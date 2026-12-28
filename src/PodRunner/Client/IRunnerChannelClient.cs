using System.Threading.Channels;
using Shared.Protocol;

namespace PodRunner.Client;

public interface IRunnerChannelClient : IAsyncDisposable
{
    ChannelReader<IControlPlaneCommand> Commands { get; }

    CancellationToken CancellationRequestedToken { get; }

    string? CancellationReason { get; }

    RunStatus CurrentStatus { get; }

    bool IsConnected { get; }

    Task ConnectAndReportReadyAsync(CancellationToken cancellationToken = default);

    Task SendStatusChangedAsync(
        RunStatus newStatus,
        string? message = null,
        CancellationToken cancellationToken = default);

    Task SendLogAsync(
        RunLogLevel level,
        RunLogSource source,
        string text,
        CancellationToken cancellationToken = default);

    Task SendAgentMessageAsync(
        Guid messageId,
        string content,
        bool isFinal = false,
        CancellationToken cancellationToken = default);

    Task RequestAuthAsync(
        Guid requestId,
        string authUrl,
        string? instructions = null,
        DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default);

    Task RequestUserInputAsync(
        Guid requestId,
        string question,
        IReadOnlyList<string>? options = null,
        CancellationToken cancellationToken = default);

    Task SendSessionStateAsync(
        string sessionBundleBase64,
        CancellationToken cancellationToken = default);

    Task SendCompletedAsync(
        RunOutcome outcome,
        string? summary = null,
        string? errorCode = null,
        string? errorMessage = null,
        DateTimeOffset? retryAfter = null,
        CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);
}

public sealed class RunnerProtocolException(EventRejectCode rejectCode, string message) : Exception(message)
{
    public EventRejectCode RejectCode { get; } = rejectCode;
}
