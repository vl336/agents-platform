using System.Threading.Channels;
using Shared.Protocol;

namespace PodRunner.Harness;

/// <summary>
/// Abstraction for an executable AI agent harness (Mock, Agy, Codex, etc.).
/// </summary>
public interface IAgentHarness
{
    HarnessType HarnessType { get; }

    Task<HarnessResult> RunAsync(
        HarnessExecutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves an <see cref="IAgentHarness"/> implementation by <see cref="HarnessType"/>.
/// </summary>
public interface IHarnessFactory
{
    IAgentHarness? Resolve(HarnessType harnessType);
}

/// <summary>
/// Abstraction for interactive OAuth/device-code authorization flows requested by a harness.
/// </summary>
public interface IInteractiveAuthHandler
{
    Task<string> RequestAuthCodeAsync(
        AuthPromptRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Event sink exposed to a harness for streaming logs, agent messages, and user-input prompts
/// without coupling the harness directly to SignalR transport or run-status transitions.
/// </summary>
public interface IHarnessEventSink
{
    Task LogAsync(
        RunLogLevel level,
        string text,
        CancellationToken cancellationToken = default);

    Task SendAgentMessageAsync(
        Guid messageId,
        string content,
        bool isFinal = false,
        CancellationToken cancellationToken = default);

    Task RequestUserInputAsync(
        Guid requestId,
        string question,
        IReadOnlyList<string>? options = null,
        CancellationToken cancellationToken = default);

    Task ReportSessionStateAsync(
        string sessionBundleBase64,
        CancellationToken cancellationToken = default);
}

public sealed record AuthPromptRequest(
    string AuthUrl,
    string? Instructions = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record HarnessExecutionContext(
    StartTaskCommand Command,
    string WorkspaceDirectory,
    IReadOnlyDictionary<string, string> ProxyEnvironment,
    ChannelReader<UserMessageCommand> UserMessages,
    ChannelReader<UserInputResponseCommand> UserInputResponses,
    IInteractiveAuthHandler AuthHandler,
    IHarnessEventSink Events,
    string? InitialSessionBundleBase64 = null,
    string? HomeDirectory = null,
    string? GoogleWorkspaceConfigJson = null);

public sealed record HarnessResult(
    RunOutcome Outcome,
    string? Summary = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTimeOffset? RetryAfter = null);

public sealed class HarnessRegistry : IHarnessFactory
{
    private readonly Dictionary<HarnessType, IAgentHarness> _harnesses;

    public HarnessRegistry(IEnumerable<IAgentHarness> harnesses)
    {
        ArgumentNullException.ThrowIfNull(harnesses);

        _harnesses = new Dictionary<HarnessType, IAgentHarness>();
        foreach (var harness in harnesses)
        {
            ArgumentNullException.ThrowIfNull(harness);
            _harnesses[harness.HarnessType] = harness;
        }
    }

    public IAgentHarness? Resolve(HarnessType harnessType) =>
        _harnesses.GetValueOrDefault(harnessType);
}
