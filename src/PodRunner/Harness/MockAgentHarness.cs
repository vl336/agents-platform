using System.Globalization;
using System.Text;
using Shared.Protocol;

namespace PodRunner.Harness;

/// <summary>
/// Deterministic mock harness for end-to-end testing of PodRunner and ControlPlane without a real CLI agent.
/// Reads and appends to a file in the PVC workspace, streams step-by-step logs, responds to live
/// <see cref="UserMessageCommand"/> messages, respects cancellation, and optionally triggers an
/// interactive authorization flow via <see cref="IInteractiveAuthHandler"/>.
/// </summary>
public sealed class MockAgentHarness : IAgentHarness
{
    public const string DefaultTargetFile = "mock-agent-log.txt";
    public const string DefaultAuthUrl = "https://auth.mock.local/device?code=MOCK-TEST-CODE";

    public HarnessType HarnessType => HarnessType.Mock;

    public async Task<HarnessResult> RunAsync(
        HarnessExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = context.Command.Options;
        var targetFileRelative = GetStringOption(options, "mock.targetFile", DefaultTargetFile);
        var stepCount = Math.Clamp(GetIntOption(options, "mock.steps", 3), 1, 50);
        var stepDelayMs = Math.Clamp(GetIntOption(options, "mock.stepDelayMs", 25), 0, 10_000);
        var waitForUserMessages = Math.Clamp(GetIntOption(options, "mock.waitForUserMessages", 0), 0, 20);
        var requireAuth = GetBoolOption(options, "mock.requireAuth", false);
        var authUrl = GetStringOption(options, "mock.authUrl", DefaultAuthUrl);
        var expectedAuthCode = GetOptionalStringOption(options, "mock.expectedAuthCode");
        var authTimeoutSeconds = GetIntOption(options, "mock.authTimeoutSeconds", 0);
        var shouldFail = GetBoolOption(options, "mock.fail", false);

        var targetPath = ResolveWorkspaceFilePath(context.WorkspaceDirectory, targetFileRelative);
        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        await context.Events.LogAsync(
            RunLogLevel.Info,
            $"Mock harness started for task {context.Command.TaskId} in '{context.WorkspaceDirectory}'.",
            cancellationToken).ConfigureAwait(false);

        var existingContent = File.Exists(targetPath)
            ? await File.ReadAllTextAsync(targetPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false)
            : string.Empty;

        await context.Events.LogAsync(
            RunLogLevel.Info,
            $"Read '{targetFileRelative}' ({existingContent.Length} chars existing).",
            cancellationToken).ConfigureAwait(false);

        var handledMessages = 0;

        if (requireAuth)
        {
            await context.Events.LogAsync(
                RunLogLevel.Info,
                "Mock harness requires interactive authorization before continuing.",
                cancellationToken).ConfigureAwait(false);

            DateTimeOffset? expiresAt = authTimeoutSeconds > 0
                ? DateTimeOffset.UtcNow.AddSeconds(authTimeoutSeconds)
                : null;

            var code = await context.AuthHandler.RequestAuthCodeAsync(
                new AuthPromptRequest(
                    AuthUrl: authUrl,
                    Instructions: "Open the mock authorization URL and submit the verification code.",
                    ExpiresAt: expiresAt),
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(code))
            {
                return new HarnessResult(
                    RunOutcome.Failed,
                    Summary: "Authorization code was empty.",
                    ErrorCode: "AUTH_CODE_EMPTY",
                    ErrorMessage: "Received an empty authorization code.");
            }

            if (expectedAuthCode is not null && !string.Equals(code, expectedAuthCode, StringComparison.Ordinal))
            {
                return new HarnessResult(
                    RunOutcome.Failed,
                    Summary: "Authorization code did not match expected value.",
                    ErrorCode: "AUTH_CODE_INVALID",
                    ErrorMessage: "Submitted authorization code was rejected by mock harness.");
            }

            await context.Events.LogAsync(
                RunLogLevel.Info,
                "Interactive authorization verified successfully.",
                cancellationToken).ConfigureAwait(false);
        }

        var entryHeader = $"[{DateTimeOffset.UtcNow:O}] Run {context.Command.RunId}: {context.Command.Prompt}{Environment.NewLine}";
        await File.AppendAllTextAsync(targetPath, entryHeader, Encoding.UTF8, cancellationToken).ConfigureAwait(false);

        for (var step = 1; step <= stepCount; step++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await context.Events.LogAsync(
                RunLogLevel.Info,
                $"Mock step {step}/{stepCount}: processing prompt.",
                cancellationToken).ConfigureAwait(false);

            await File.AppendAllTextAsync(
                targetPath,
                $"  step {step}/{stepCount} completed{Environment.NewLine}",
                Encoding.UTF8,
                cancellationToken).ConfigureAwait(false);

            handledMessages += await DrainPendingUserMessagesAsync(context, targetPath, cancellationToken)
                .ConfigureAwait(false);

            if (stepDelayMs > 0)
            {
                await Task.Delay(stepDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        while (handledMessages < waitForUserMessages)
        {
            var message = await context.UserMessages.ReadAsync(cancellationToken).ConfigureAwait(false);
            await HandleUserMessageAsync(context, targetPath, message, cancellationToken).ConfigureAwait(false);
            handledMessages++;
        }

        // Drain any remaining buffered user messages before finishing.
        handledMessages += await DrainPendingUserMessagesAsync(context, targetPath, cancellationToken)
            .ConfigureAwait(false);

        if (shouldFail)
        {
            await context.Events.LogAsync(
                RunLogLevel.Error,
                "Mock harness configured to fail via mock.fail=true.",
                cancellationToken).ConfigureAwait(false);

            return new HarnessResult(
                RunOutcome.Failed,
                Summary: "Mock harness simulated failure.",
                ErrorCode: "MOCK_FAILURE",
                ErrorMessage: "Simulated failure requested via mock.fail option.");
        }

        var summary = $"Mock harness completed {stepCount} steps and handled {handledMessages} user message(s) in '{targetFileRelative}'.";

        await context.Events.SendAgentMessageAsync(
            Guid.NewGuid(),
            summary,
            isFinal: true,
            cancellationToken).ConfigureAwait(false);

        await context.Events.LogAsync(
            RunLogLevel.Info,
            summary,
            cancellationToken).ConfigureAwait(false);

        return new HarnessResult(RunOutcome.Completed, Summary: summary);
    }

    private static async Task<int> DrainPendingUserMessagesAsync(
        HarnessExecutionContext context,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var count = 0;
        while (context.UserMessages.TryRead(out var userMessage))
        {
            await HandleUserMessageAsync(context, targetPath, userMessage, cancellationToken).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    private static async Task HandleUserMessageAsync(
        HarnessExecutionContext context,
        string targetPath,
        UserMessageCommand message,
        CancellationToken cancellationToken)
    {
        await context.Events.LogAsync(
            RunLogLevel.Info,
            $"Received live user message ({message.MessageId}): {message.Content}",
            cancellationToken).ConfigureAwait(false);

        await File.AppendAllTextAsync(
            targetPath,
            $"  user-message ({message.MessageId}): {message.Content}{Environment.NewLine}",
            Encoding.UTF8,
            cancellationToken).ConfigureAwait(false);

        await context.Events.SendAgentMessageAsync(
            Guid.NewGuid(),
            $"Ack: {message.Content}",
            isFinal: false,
            cancellationToken).ConfigureAwait(false);
    }

    private static string ResolveWorkspaceFilePath(string workspaceDirectory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException($"Mock target file '{relativePath}' must be a relative path inside the workspace.");
        }

        var fullWorkspace = Path.GetFullPath(workspaceDirectory);
        var normalizedWorkspace = fullWorkspace.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullWorkspace, relativePath));

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combined.StartsWith(normalizedWorkspace, comparison))
        {
            throw new InvalidOperationException($"Mock target file '{relativePath}' escapes workspace directory.");
        }

        return combined;
    }

    private static string GetStringOption(IReadOnlyDictionary<string, string>? options, string key, string defaultValue) =>
        options is not null && options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : defaultValue;

    private static string? GetOptionalStringOption(IReadOnlyDictionary<string, string>? options, string key) =>
        options is not null && options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static int GetIntOption(IReadOnlyDictionary<string, string>? options, string key, int defaultValue) =>
        options is not null &&
        options.TryGetValue(key, out var raw) &&
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : defaultValue;

    private static bool GetBoolOption(IReadOnlyDictionary<string, string>? options, string key, bool defaultValue) =>
        options is not null &&
        options.TryGetValue(key, out var raw) &&
        bool.TryParse(raw, out var parsed)
            ? parsed
            : defaultValue;
}
