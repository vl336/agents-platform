using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Harness;

public sealed record AgyAuthOptions
{
    public string Executable { get; init; } = "agy";
    public TimeSpan StatusTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan LoginPromptTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan LoginCompletionTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan AuthCodeExpiry { get; init; } = TimeSpan.FromMinutes(10);
}

public sealed record AgyAuthContext(
    string WorkspaceDirectory,
    string HomeDirectory,
    IReadOnlyDictionary<string, string> ProxyEnvironment,
    IInteractiveAuthHandler AuthHandler,
    IHarnessEventSink Events,
    string? InitialSessionBundleBase64 = null);

public sealed record AgyAuthResult(
    bool Succeeded,
    bool ReusedExistingSession,
    bool SessionUpdated,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? CapturedSessionBundleBase64 = null)
{
    public static AgyAuthResult Ok(
        bool reusedExistingSession,
        bool sessionUpdated = false,
        string? capturedSessionBundleBase64 = null) =>
        new(true, reusedExistingSession, sessionUpdated, CapturedSessionBundleBase64: capturedSessionBundleBase64);

    public static AgyAuthResult NeedsReauth(string errorMessage) =>
        new(false, false, false, ProtocolErrorCodes.NeedsReauth, errorMessage);

    public static AgyAuthResult Failure(string errorCode, string errorMessage) =>
        new(false, false, false, errorCode, errorMessage);
}

public interface IAgyAuthAdapter
{
    Task<AgyAuthResult> EnsureAuthenticatedAsync(
        AgyAuthContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages Antigravity CLI (<c>agy</c>) session restoration, interactive browser-less login
/// (<c>agy login --no-browser</c> URL -> code via <see cref="IInteractiveAuthHandler"/>),
/// session capture back to ControlPlane, and zero-retry fail-fast <see cref="ProtocolErrorCodes.NeedsReauth"/>
/// on invalid/expired credentials.
/// </summary>
public sealed partial class AgyAuthAdapter(
    ILogger<AgyAuthAdapter> logger,
    AgyAuthOptions? options = null,
    TimeProvider? timeProvider = null) : IAgyAuthAdapter
{
    private readonly ILogger<AgyAuthAdapter> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly AgyAuthOptions _options = options ?? new AgyAuthOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    [GeneratedRegex(@"https://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HttpsUrlRegex();

    public async Task<AgyAuthResult> EnsureAuthenticatedAsync(
        AgyAuthContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.HomeDirectory);

        Directory.CreateDirectory(context.HomeDirectory);

        var hadInitialSession = !string.IsNullOrWhiteSpace(context.InitialSessionBundleBase64);
        if (hadInitialSession)
        {
            try
            {
                var restored = AgySessionStore.RestoreBundle(context.HomeDirectory, context.InitialSessionBundleBase64!);
                _logger.LogInformation("Restored {FileCount} agy session file(s) into runner home directory.", restored);
            }
            catch (Exception ex) when (ex is InvalidDataException or FormatException)
            {
                _logger.LogWarning(ex, "Stored agy session bundle is invalid; failing fast with NEEDS_REAUTH.");
                return AgyAuthResult.NeedsReauth("Stored harness session bundle is invalid or corrupted.");
            }
        }

        // Step 1: Check whether agy already has a valid session.
        var statusCheck = await RunStatusCheckAsync(context, cancellationToken).ConfigureAwait(false);
        if (statusCheck.ExitCode == 0)
        {
            await context.Events.LogAsync(
                RunLogLevel.Info,
                hadInitialSession
                    ? "Reused stored agy session without interactive login."
                    : "Existing agy session is already active.",
                cancellationToken).ConfigureAwait(false);
            return AgyAuthResult.Ok(reusedExistingSession: true);
        }

        // Step 2: If a stored session was injected and failed status check, DO NOT retry or loop —
        // classify transient/quota errors separately so only auth failures mark the profile NeedsReauth.
        if (hadInitialSession)
        {
            var reason = AgyAuthErrorClassifier.SanitizeErrorMessage(
                statusCheck.CombinedOutput,
                "Stored agy session is expired or invalid.");

            if (statusCheck.ExitCode == -1)
            {
                _logger.LogWarning("Timed out running 'agy login --status'; failing run without marking profile NeedsReauth.");
                return AgyAuthResult.Failure("AUTH_STATUS_TIMEOUT", reason);
            }

            var errorKind = AgyAuthErrorClassifier.Classify(statusCheck.CombinedOutput);
            if (errorKind == AgyErrorKind.QuotaExceeded)
            {
                _logger.LogWarning("agy login --status hit quota limit (429); returning QUOTA_EXCEEDED.");
                return AgyAuthResult.Failure(ProtocolErrorCodes.QuotaExceeded, reason);
            }

            _logger.LogWarning("Stored agy session failed status check (exit={ExitCode}); returning NEEDS_REAUTH with 0 retries.", statusCheck.ExitCode);
            return AgyAuthResult.NeedsReauth(reason);
        }

        // Step 3: No stored session — run interactive `agy login --no-browser` once (0 retries).
        return await RunInteractiveLoginAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessOutput> RunStatusCheckAsync(
        AgyAuthContext context,
        CancellationToken cancellationToken)
    {
        var startInfo = BuildAgyStartInfo(context, "login", "--status");
        startInfo.RedirectStandardInput = true;
        using var process = StartProcess(startInfo);

        try
        {
            process.StandardInput.Close();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.StatusTimeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                return new ProcessOutput(process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcess(process);
                return new ProcessOutput(-1, string.Empty, "Timed out waiting for 'agy login --status'.");
            }
            finally
            {
                TryKillProcess(process);
                await ObserveTasksSafeAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            }
        }
        finally
        {
            TryKillProcess(process);
        }
    }

    private async Task<AgyAuthResult> RunInteractiveLoginAsync(
        AgyAuthContext context,
        CancellationToken cancellationToken)
    {
        await context.Events.LogAsync(
            RunLogLevel.Info,
            "No active agy session found; starting interactive login (agy login --no-browser).",
            cancellationToken).ConfigureAwait(false);

        var startInfo = BuildAgyStartInfo(context, "login", "--no-browser");
        startInfo.RedirectStandardInput = true;

        using var process = StartProcess(startInfo);
        try
        {
            var authUrlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var outputBuffer = new StringBuilder();
            var bufferLock = new Lock();

            var stdoutTask = ReadStreamForAuthUrlAsync(process.StandardOutput, authUrlTcs, outputBuffer, bufferLock, cancellationToken);
            var stderrTask = ReadStreamForAuthUrlAsync(process.StandardError, authUrlTcs, outputBuffer, bufferLock, cancellationToken);

            try
            {
                string authUrl;
                using (var promptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    promptCts.CancelAfter(_options.LoginPromptTimeout);

                    var waitExitTask = process.WaitForExitAsync(promptCts.Token);
                    var completed = await Task.WhenAny(authUrlTcs.Task, waitExitTask).ConfigureAwait(false);

                    if (authUrlTcs.Task.IsCompletedSuccessfully)
                    {
                        authUrl = await authUrlTcs.Task.ConfigureAwait(false);
                        _ = waitExitTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                    else if (promptCts.IsCancellationRequested)
                    {
                        TryKillProcess(process);
                        _ = waitExitTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        cancellationToken.ThrowIfCancellationRequested();
                        return AgyAuthResult.NeedsReauth("Timed out waiting for agy login to emit an authorization URL.");
                    }
                    else
                    {
                        // Process exited before emitting an authorization URL.
                        await waitExitTask.ConfigureAwait(false);
                        await AwaitStreamsBoundedAsync(stdoutTask, stderrTask, cancellationToken).ConfigureAwait(false);
                        var combined = SnapshotOutput(outputBuffer, bufferLock);
                        var reason = AgyAuthErrorClassifier.SanitizeErrorMessage(
                            combined,
                            $"agy login exited with code {process.ExitCode} before providing an authorization URL.");
                        return AgyAuthResult.NeedsReauth(reason);
                    }
                }

                // Request authorization code from ControlPlane operator.
                var expiresAt = _timeProvider.GetUtcNow() + _options.AuthCodeExpiry;
                var authCode = await context.AuthHandler.RequestAuthCodeAsync(
                    new AuthPromptRequest(
                        AuthUrl: authUrl,
                        Instructions: "Open the authorization URL, complete Google sign-in, and submit the authorization code (or callback URL).",
                        ExpiresAt: expiresAt),
                    cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(authCode))
                {
                    return AgyAuthResult.NeedsReauth("Received empty authorization code.");
                }

                // Write authorization code to agy stdin (NEVER log authCode).
                try
                {
                    await process.StandardInput.WriteLineAsync(authCode.Trim().AsMemory(), cancellationToken).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Failed to write authorization code to agy stdin.");
                    return AgyAuthResult.NeedsReauth("agy login process closed before accepting the authorization code.");
                }

                try
                {
                    using var completionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    completionCts.CancelAfter(_options.LoginCompletionTimeout);
                    await process.WaitForExitAsync(completionCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return AgyAuthResult.NeedsReauth("Timed out waiting for agy login to finish after submitting code.");
                }

                await AwaitStreamsBoundedAsync(stdoutTask, stderrTask, cancellationToken).ConfigureAwait(false);

                if (process.ExitCode != 0)
                {
                    var combined = SnapshotOutput(outputBuffer, bufferLock);
                    var reason = AgyAuthErrorClassifier.SanitizeErrorMessage(
                        combined,
                        $"agy login failed with exit code {process.ExitCode}.");
                    _logger.LogWarning("agy login failed (exit={ExitCode}); returning NEEDS_REAUTH with 0 retries.", process.ExitCode);
                    return AgyAuthResult.NeedsReauth(reason);
                }
            }
            finally
            {
                TryKillProcess(process);
                await ObserveTasksSafeAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            }

            // Capture the freshly persisted session files and ship them back to ControlPlane.
            var sessionBundle = AgySessionStore.CaptureBundle(context.HomeDirectory);
            if (!string.IsNullOrWhiteSpace(sessionBundle))
            {
                await context.Events.ReportSessionStateAsync(sessionBundle, cancellationToken).ConfigureAwait(false);
                await context.Events.LogAsync(
                    RunLogLevel.Info,
                    "agy authorization succeeded and session state was saved to ControlPlane.",
                    cancellationToken).ConfigureAwait(false);
                return AgyAuthResult.Ok(
                    reusedExistingSession: false,
                    sessionUpdated: true,
                    capturedSessionBundleBase64: sessionBundle);
            }

            await context.Events.LogAsync(
                RunLogLevel.Warning,
                "agy authorization succeeded, but no session files were found under runner home directory.",
                cancellationToken).ConfigureAwait(false);
            return AgyAuthResult.Ok(reusedExistingSession: false, sessionUpdated: false);
        }
        finally
        {
            TryKillProcess(process);
        }
    }

    private ProcessStartInfo BuildAgyStartInfo(AgyAuthContext context, params string[] arguments)
    {
        var env = new Dictionary<string, string>(context.ProxyEnvironment, StringComparer.Ordinal)
        {
            ["HOME"] = context.HomeDirectory,
            ["XDG_CONFIG_HOME"] = Path.Combine(context.HomeDirectory, ".config"),
            ["XDG_DATA_HOME"] = Path.Combine(context.HomeDirectory, ".local", "share"),
            ["XDG_CACHE_HOME"] = Path.Combine(context.HomeDirectory, ".cache"),
            ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true",
            ["NO_COLOR"] = "1"
        };

        var startInfo = ChildProcessEnvironment.CreateStartInfo(
            _options.Executable,
            arguments,
            context.WorkspaceDirectory,
            env);
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        return startInfo;
    }

    private static Process StartProcess(ProcessStartInfo startInfo)
    {
        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start '{startInfo.FileName}'.");
        }

        return process;
    }

    private static async Task ReadStreamForAuthUrlAsync(
        StreamReader reader,
        TaskCompletionSource<string> authUrlTcs,
        StringBuilder outputBuffer,
        Lock bufferLock,
        CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                lock (bufferLock)
                {
                    if (outputBuffer.Length < 8192)
                    {
                        outputBuffer.AppendLine(line);
                    }
                }

                if (!authUrlTcs.Task.IsCompleted)
                {
                    var cleanLine = AnsiEscapeRegex().Replace(line, string.Empty);
                    var match = HttpsUrlRegex().Match(cleanLine);
                    if (match.Success)
                    {
                        var url = match.Value.TrimEnd('.', ',', ';', ')', ']', '\u001b');
                        authUrlTcs.TrySetResult(url);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Process aborted or cancelled.
        }
        catch (IOException)
        {
            // Stream closed on process termination.
        }
    }

    private static string SnapshotOutput(StringBuilder outputBuffer, Lock bufferLock)
    {
        lock (bufferLock)
        {
            return outputBuffer.ToString();
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled)]
    private static partial Regex AnsiEscapeRegex();

    private static async Task AwaitStreamsBoundedAsync(Task stdoutTask, Task stderrTask, CancellationToken cancellationToken)
    {
        try
        {
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromSeconds(5));
            await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(drainCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Grandchild process may have inherited stdio pipes; do not hang indefinitely.
        }
        catch
        {
            // Best-effort drain.
        }
    }

    private static async Task ObserveTasksSafeAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            foreach (var task in tasks)
            {
                _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private sealed record ProcessOutput(int ExitCode, string Stdout, string Stderr)
    {
        public string CombinedOutput => string.IsNullOrWhiteSpace(Stderr)
            ? Stdout
            : string.IsNullOrWhiteSpace(Stdout)
                ? Stderr
                : $"{Stdout}\n{Stderr}";
    }
}
