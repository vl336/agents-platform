namespace Shared.Protocol;

public interface IControlPlaneCommand
{
    Guid CommandId { get; }
    Guid RunId { get; }
}

public sealed record CommandAck(
    Guid CommandId,
    Guid RunId,
    bool Accepted,
    bool Duplicate,
    string? ErrorMessage = null);

public sealed record StartTaskCommand(
    Guid CommandId,
    Guid RunId,
    Guid TaskId,
    string RepositoryUrl,
    string BranchName,
    string Prompt,
    HarnessType HarnessType,
    string ProxyProfile,
    DateTimeOffset IssuedAt,
    string? ExpectedExitIp = null,
    string? ExpectedExitCidr = null,
    IReadOnlyDictionary<string, string>? Options = null) : IControlPlaneCommand;

public sealed record UserMessageCommand(
    Guid CommandId,
    Guid RunId,
    Guid MessageId,
    string Content,
    DateTimeOffset SentAt) : IControlPlaneCommand;

public sealed record UserInputResponseCommand(
    Guid CommandId,
    Guid RunId,
    Guid RequestId,
    string Answer,
    DateTimeOffset RespondedAt) : IControlPlaneCommand;

public sealed record AuthCodeCommand(
    Guid CommandId,
    Guid RunId,
    Guid RequestId,
    string Code,
    DateTimeOffset SubmittedAt) : IControlPlaneCommand
{
    public override string ToString() =>
        $"AuthCodeCommand {{ CommandId = {CommandId}, RunId = {RunId}, RequestId = {RequestId}, Code = [REDACTED], SubmittedAt = {SubmittedAt:O} }}";
}

public sealed record CancelTaskCommand(
    Guid CommandId,
    Guid RunId,
    string Reason,
    DateTimeOffset RequestedAt) : IControlPlaneCommand;
