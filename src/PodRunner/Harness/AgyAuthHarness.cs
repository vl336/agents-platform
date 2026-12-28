using Shared.Protocol;

namespace PodRunner.Harness;

/// <summary>
/// Bootstrap <see cref="HarnessType.Agy"/> harness for T4.2 that executes the full
/// <see cref="IAgyAuthAdapter"/> authentication and session persistence lifecycle.
/// Full non-interactive prompt execution and streaming is wired in T4.3.
/// </summary>
public sealed class AgyAuthHarness(IAgyAuthAdapter authAdapter) : IAgentHarness
{
    private readonly IAgyAuthAdapter _authAdapter = authAdapter ?? throw new ArgumentNullException(nameof(authAdapter));

    public HarnessType HarnessType => HarnessType.Agy;

    public async Task<HarnessResult> RunAsync(
        HarnessExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var homeDirectory = string.IsNullOrWhiteSpace(context.HomeDirectory)
            ? Environment.GetEnvironmentVariable("HOME")
              ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : context.HomeDirectory;

        var authResult = await _authAdapter.EnsureAuthenticatedAsync(
            new AgyAuthContext(
                WorkspaceDirectory: context.WorkspaceDirectory,
                HomeDirectory: homeDirectory,
                ProxyEnvironment: context.ProxyEnvironment,
                AuthHandler: context.AuthHandler,
                Events: context.Events,
                InitialSessionBundleBase64: context.InitialSessionBundleBase64),
            cancellationToken).ConfigureAwait(false);

        if (!authResult.Succeeded)
        {
            return new HarnessResult(
                RunOutcome.Failed,
                Summary: authResult.ErrorMessage,
                ErrorCode: authResult.ErrorCode ?? ProtocolErrorCodes.NeedsReauth,
                ErrorMessage: authResult.ErrorMessage);
        }

        var summary = authResult.ReusedExistingSession
            ? "Agy CLI authenticated via stored session."
            : "Agy CLI authenticated via interactive login and session was saved.";

        await context.Events.SendAgentMessageAsync(
            Guid.NewGuid(),
            summary,
            isFinal: true,
            cancellationToken).ConfigureAwait(false);

        return new HarnessResult(RunOutcome.Completed, Summary: summary);
    }
}
