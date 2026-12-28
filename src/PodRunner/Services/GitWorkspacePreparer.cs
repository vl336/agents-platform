using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PodRunner.Security;
using Shared.Protocol;

namespace PodRunner.Services;

public sealed record WorkspacePrepareRequest(
    string WorkspaceDirectory,
    string RepositoryUrl,
    string BranchName,
    IReadOnlyDictionary<string, string> ProxyEnvironment);

public sealed record WorkspacePrepareResult(
    bool Succeeded,
    bool WasCloned,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    public static WorkspacePrepareResult Ok(bool wasCloned) =>
        new(Succeeded: true, WasCloned: wasCloned);

    public static WorkspacePrepareResult Fail(string errorCode, string errorMessage) =>
        new(Succeeded: false, WasCloned: false, ErrorCode: errorCode, ErrorMessage: errorMessage);
}

public interface IGitWorkspacePreparer
{
    Task<WorkspacePrepareResult> PrepareAsync(
        WorkspacePrepareRequest request,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Prepares the git repository inside the pod's PVC workspace before launching a harness.
/// Enforces HTTP(S) transport and runs all git commands via <see cref="ChildProcessEnvironment"/>
/// with the validated proxy environment so git traffic always goes through sing-box and never
/// sees RUNNER_AUTH_TOKEN.
/// </summary>
public sealed partial class GitWorkspacePreparer(
    ILogger<GitWorkspacePreparer> logger,
    TimeSpan? commandTimeout = null) : IGitWorkspacePreparer
{
    private const int MaxCapturedChars = 64 * 1024;
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger<GitWorkspacePreparer> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeSpan _commandTimeout = commandTimeout ?? TimeSpan.FromMinutes(5);

    [GeneratedRegex(@"://[^/@\s]+@", RegexOptions.Compiled)]
    private static partial Regex UrlCredentialsRegex();

    public async Task<WorkspacePrepareResult> PrepareAsync(
        WorkspacePrepareRequest request,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.WorkspaceDirectory))
        {
            return WorkspacePrepareResult.Fail("WORKSPACE_INVALID", "Workspace directory is required.");
        }

        if (string.IsNullOrWhiteSpace(request.RepositoryUrl))
        {
            return WorkspacePrepareResult.Fail("REPOSITORY_URL_INVALID", "RepositoryUrl is required.");
        }

        var repoUrl = request.RepositoryUrl.Trim();
        if (repoUrl.StartsWith('-') ||
            !Uri.TryCreate(repoUrl, UriKind.Absolute, out var parsedRepoUri) ||
            (!string.Equals(parsedRepoUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parsedRepoUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return WorkspacePrepareResult.Fail(
                "REPOSITORY_URL_INVALID",
                "RepositoryUrl must be an absolute http:// or https:// URL so all git traffic routes through the HTTP proxy.");
        }

        if (string.IsNullOrWhiteSpace(request.BranchName))
        {
            return WorkspacePrepareResult.Fail("BRANCH_NAME_INVALID", "BranchName is required.");
        }

        var branchName = request.BranchName.Trim();
        if (!IsValidBranchName(branchName))
        {
            return WorkspacePrepareResult.Fail(
                "BRANCH_NAME_INVALID",
                $"BranchName '{branchName}' is not a valid git branch name.");
        }

        var workspaceDir = Path.GetFullPath(request.WorkspaceDirectory);
        var safeRepoUrl = SanitizeUrl(repoUrl);
        var gitEnv = BuildGitEnvironment(request.ProxyEnvironment);
        var secretTokens = CollectSensitiveTokens(repoUrl, gitEnv);
        var proxyConfigArgs = BuildGitConfigArgs(parsedRepoUri, gitEnv);

        Directory.CreateDirectory(workspaceDir);

        var dotGitPath = Path.Combine(workspaceDir, ".git");
        var isExistingRepo = Directory.Exists(dotGitPath) || File.Exists(dotGitPath);

        if (!isExistingRepo)
        {
            return await CloneAndCheckoutAsync(
                workspaceDir,
                repoUrl,
                safeRepoUrl,
                branchName,
                gitEnv,
                proxyConfigArgs,
                secretTokens,
                logAsync,
                cancellationToken).ConfigureAwait(false);
        }

        return await UpdateAndCheckoutAsync(
            workspaceDir,
            repoUrl,
            safeRepoUrl,
            branchName,
            gitEnv,
            proxyConfigArgs,
            secretTokens,
            logAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkspacePrepareResult> CloneAndCheckoutAsync(
        string workspaceDir,
        string repoUrl,
        string safeRepoUrl,
        string branchName,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> secretTokens,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        var entries = Directory.GetFileSystemEntries(workspaceDir);
        var nonSystemEntries = entries
            .Where(e => !string.Equals(Path.GetFileName(e), "lost+found", StringComparison.Ordinal))
            .ToArray();

        if (nonSystemEntries.Length > 0)
        {
            return WorkspacePrepareResult.Fail(
                "WORKSPACE_NOT_EMPTY",
                $"Workspace directory '{workspaceDir}' is not empty and does not contain a git repository.");
        }

        await EmitLogAsync(
            logAsync,
            RunLogLevel.Info,
            $"Cloning repository '{safeRepoUrl}' into '{workspaceDir}'.",
            cancellationToken).ConfigureAwait(false);

        if (entries.Length == 0)
        {
            try
            {
                var clone = await RunGitAsync(
                    workspaceDir,
                    proxyConfigArgs,
                    ["clone", "--", repoUrl, "."],
                    gitEnv,
                    secretTokens,
                    logAsync,
                    cancellationToken).ConfigureAwait(false);

                if (clone.ExitCode != 0)
                {
                    TryDeleteDotGit(workspaceDir);
                    return WorkspacePrepareResult.Fail(
                        "GIT_CLONE_FAILED",
                        $"git clone failed (exit {clone.ExitCode}): {clone.Summary}");
                }
            }
            catch
            {
                TryDeleteDotGit(workspaceDir);
                throw;
            }
        }
        else
        {
            // PVC root contains ext4 'lost+found': initialize in place and fetch origin.
            // Clean up .git if any step fails before origin is fetched so retries do not see a broken repo.
            var init = await RunGitAsync(workspaceDir, proxyConfigArgs, ["init"], gitEnv, secretTokens, logAsync, cancellationToken).ConfigureAwait(false);
            if (init.ExitCode != 0)
            {
                TryDeleteDotGit(workspaceDir);
                return WorkspacePrepareResult.Fail("GIT_INIT_FAILED", $"git init failed (exit {init.ExitCode}): {init.Summary}");
            }

            try
            {
                var remoteAdd = await RunGitAsync(workspaceDir, proxyConfigArgs, ["remote", "add", "origin", "--", repoUrl], gitEnv, secretTokens, logAsync, cancellationToken).ConfigureAwait(false);
                if (remoteAdd.ExitCode != 0)
                {
                    TryDeleteDotGit(workspaceDir);
                    return WorkspacePrepareResult.Fail("GIT_REMOTE_FAILED", $"git remote add origin failed (exit {remoteAdd.ExitCode}): {remoteAdd.Summary}");
                }

                var fetch = await RunGitAsync(workspaceDir, proxyConfigArgs, ["fetch", "--prune", "origin"], gitEnv, secretTokens, logAsync, cancellationToken).ConfigureAwait(false);
                if (fetch.ExitCode != 0)
                {
                    TryDeleteDotGit(workspaceDir);
                    return WorkspacePrepareResult.Fail("GIT_FETCH_FAILED", $"git fetch origin failed (exit {fetch.ExitCode}): {fetch.Summary}");
                }
            }
            catch
            {
                TryDeleteDotGit(workspaceDir);
                throw;
            }
        }

        var checkoutResult = await EnsureBranchCheckedOutAsync(
            workspaceDir,
            branchName,
            fastForwardFromOrigin: false,
            gitEnv,
            proxyConfigArgs,
            secretTokens,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (!checkoutResult.Succeeded)
        {
            return checkoutResult;
        }

        await EmitLogAsync(
            logAsync,
            RunLogLevel.Info,
            $"Repository cloned and checked out on branch '{branchName}'.",
            cancellationToken).ConfigureAwait(false);

        return WorkspacePrepareResult.Ok(wasCloned: true);
    }

    private async Task<WorkspacePrepareResult> UpdateAndCheckoutAsync(
        string workspaceDir,
        string repoUrl,
        string safeRepoUrl,
        string branchName,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> secretTokens,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        await EmitLogAsync(
            logAsync,
            RunLogLevel.Info,
            $"Existing git repository detected in '{workspaceDir}'; verifying state and fetching updates.",
            cancellationToken).ConfigureAwait(false);

        var remoteUrl = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["remote", "get-url", "origin"],
            gitEnv,
            secretTokens,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        if (remoteUrl.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_REMOTE_INVALID",
                $"Failed to read origin remote URL (exit {remoteUrl.ExitCode}): {remoteUrl.Summary}");
        }

        var existingOrigin = remoteUrl.StandardOutput.Trim();
        var extendedSecrets = AppendSensitiveTokens(secretTokens, existingOrigin);

        if (!AreEquivalentRepoUrls(existingOrigin, repoUrl))
        {
            return WorkspacePrepareResult.Fail(
                "WORKSPACE_REPO_MISMATCH",
                $"Workspace origin '{SanitizeUrl(existingOrigin)}' does not match requested repository '{safeRepoUrl}'.");
        }

        if (!string.Equals(existingOrigin, repoUrl, StringComparison.Ordinal))
        {
            // Refresh origin URL when credentials rotated or .git suffix normalized.
            var setUrl = await RunGitAsync(
                workspaceDir,
                proxyConfigArgs,
                ["remote", "set-url", "origin", "--", repoUrl],
                gitEnv,
                extendedSecrets,
                logAsync: null,
                cancellationToken).ConfigureAwait(false);

            if (setUrl.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_REMOTE_FAILED",
                    $"Failed to update origin remote URL (exit {setUrl.ExitCode}): {setUrl.Summary}");
            }
        }

        var status = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["status", "--short", "--branch"],
            gitEnv,
            extendedSecrets,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (status.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_STATUS_FAILED",
                $"git status failed (exit {status.ExitCode}): {status.Summary}");
        }

        var fetch = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["fetch", "--prune", "origin"],
            gitEnv,
            extendedSecrets,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (fetch.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_FETCH_FAILED",
                $"git fetch origin failed (exit {fetch.ExitCode}): {fetch.Summary}");
        }

        var checkoutResult = await EnsureBranchCheckedOutAsync(
            workspaceDir,
            branchName,
            fastForwardFromOrigin: true,
            gitEnv,
            proxyConfigArgs,
            extendedSecrets,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (!checkoutResult.Succeeded)
        {
            return checkoutResult;
        }

        await EmitLogAsync(
            logAsync,
            RunLogLevel.Info,
            $"Workspace updated and ready on branch '{branchName}'.",
            cancellationToken).ConfigureAwait(false);

        return WorkspacePrepareResult.Ok(wasCloned: false);
    }

    private async Task<WorkspacePrepareResult> EnsureBranchCheckedOutAsync(
        string workspaceDir,
        string branchName,
        bool fastForwardFromOrigin,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> secretTokens,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        var hasLocalBranch = await RefExistsAsync(workspaceDir, $"refs/heads/{branchName}", gitEnv, proxyConfigArgs, secretTokens, cancellationToken)
            .ConfigureAwait(false);
        var hasRemoteBranch = await RefExistsAsync(workspaceDir, $"refs/remotes/origin/{branchName}", gitEnv, proxyConfigArgs, secretTokens, cancellationToken)
            .ConfigureAwait(false);

        if (hasLocalBranch)
        {
            var switchCmd = await RunGitAsync(
                workspaceDir,
                proxyConfigArgs,
                ["switch", branchName],
                gitEnv,
                secretTokens,
                logAsync,
                cancellationToken).ConfigureAwait(false);

            if (switchCmd.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_CHECKOUT_FAILED",
                    $"git switch '{branchName}' failed (exit {switchCmd.ExitCode}): {switchCmd.Summary}");
            }

            if (fastForwardFromOrigin && hasRemoteBranch)
            {
                // Use the already-fetched remote ref instead of issuing a second network round-trip.
                var merge = await RunGitAsync(
                    workspaceDir,
                    proxyConfigArgs,
                    ["merge", "--ff-only", $"refs/remotes/origin/{branchName}"],
                    gitEnv,
                    secretTokens,
                    logAsync,
                    cancellationToken).ConfigureAwait(false);

                if (merge.ExitCode != 0)
                {
                    return WorkspacePrepareResult.Fail(
                        "GIT_PULL_FAILED",
                        $"git merge --ff-only 'origin/{branchName}' failed (exit {merge.ExitCode}): {merge.Summary}");
                }
            }

            return WorkspacePrepareResult.Ok(wasCloned: false);
        }

        if (hasRemoteBranch)
        {
            var switchTrack = await RunGitAsync(
                workspaceDir,
                proxyConfigArgs,
                ["switch", "-C", branchName, "--track", $"origin/{branchName}"],
                gitEnv,
                secretTokens,
                logAsync,
                cancellationToken).ConfigureAwait(false);

            if (switchTrack.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_CHECKOUT_FAILED",
                    $"git switch -C '{branchName}' --track 'origin/{branchName}' failed (exit {switchTrack.ExitCode}): {switchTrack.Summary}");
            }

            return WorkspacePrepareResult.Ok(wasCloned: false);
        }

        // Branch does not exist yet locally or on origin: create a new local branch.
        // If HEAD is unborn (e.g. git init + fetch on a PVC with lost+found), base it on origin's default branch.
        var hasHead = await RefExistsAsync(workspaceDir, "HEAD", gitEnv, proxyConfigArgs, secretTokens, cancellationToken)
            .ConfigureAwait(false);

        List<string> createArgs = ["switch", "-c", branchName];
        if (!hasHead)
        {
            var startPoint = await ResolveDefaultOriginRefAsync(workspaceDir, gitEnv, proxyConfigArgs, secretTokens, cancellationToken)
                .ConfigureAwait(false);
            if (startPoint is not null)
            {
                createArgs.Add("--no-track");
                createArgs.Add(startPoint);
            }
        }

        var createBranch = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            createArgs,
            gitEnv,
            secretTokens,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (createBranch.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_CHECKOUT_FAILED",
                $"git switch -c '{branchName}' failed (exit {createBranch.ExitCode}): {createBranch.Summary}");
        }

        return WorkspacePrepareResult.Ok(wasCloned: false);
    }

    private async Task<string?> ResolveDefaultOriginRefAsync(
        string workspaceDir,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> secretTokens,
        CancellationToken cancellationToken)
    {
        if (await RefExistsAsync(workspaceDir, "refs/remotes/origin/HEAD", gitEnv, proxyConfigArgs, secretTokens, cancellationToken).ConfigureAwait(false))
        {
            return "origin/HEAD";
        }

        await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["remote", "set-head", "origin", "--auto"],
            gitEnv,
            secretTokens,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        if (await RefExistsAsync(workspaceDir, "refs/remotes/origin/HEAD", gitEnv, proxyConfigArgs, secretTokens, cancellationToken).ConfigureAwait(false))
        {
            return "origin/HEAD";
        }

        foreach (var candidate in new[] { "main", "master" })
        {
            if (await RefExistsAsync(workspaceDir, $"refs/remotes/origin/{candidate}", gitEnv, proxyConfigArgs, secretTokens, cancellationToken).ConfigureAwait(false))
            {
                return $"origin/{candidate}";
            }
        }

        var refs = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["for-each-ref", "--format=%(refname:short)", "refs/remotes/origin"],
            gitEnv,
            secretTokens,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        if (refs.ExitCode == 0)
        {
            var firstRef = refs.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(r => !string.Equals(r, "origin/HEAD", StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(firstRef))
            {
                return firstRef;
            }
        }

        return null;
    }

    private async Task<bool> RefExistsAsync(
        string workspaceDir,
        string refName,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> secretTokens,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            workspaceDir,
            proxyConfigArgs,
            ["rev-parse", "--verify", "--quiet", refName],
            gitEnv,
            secretTokens,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        return result.ExitCode == 0;
    }

    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> proxyConfigArgs,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> gitEnv,
        IReadOnlyList<string> secretTokens,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        var fullArgs = proxyConfigArgs.Count > 0
            ? [.. proxyConfigArgs, .. arguments]
            : arguments;

        var startInfo = ChildProcessEnvironment.CreateStartInfo(
            "git",
            fullArgs,
            workingDirectory,
            extraVariables: gitEnv);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return new GitCommandResult(-1, string.Empty, "Failed to start git process.");
        }

        process.StandardInput.Close();

        using var timeoutCts = new CancellationTokenSource(_commandTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        var stdoutTask = ReadStreamAsync(
            process.StandardOutput,
            stdoutBuilder,
            RunLogLevel.Info,
            secretTokens,
            logAsync,
            linkedCts.Token);

        var stderrTask = ReadStreamAsync(
            process.StandardError,
            stderrBuilder,
            RunLogLevel.Info,
            secretTokens,
            logAsync,
            linkedCts.Token);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(process);
            await AwaitTerminatedProcessAsync(process, stdoutTask, stderrTask).ConfigureAwait(false);

            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new GitCommandResult(-1, stdoutBuilder.ToString(), $"git command timed out after {_commandTimeout.TotalSeconds:0}s.");
            }

            throw;
        }

        return new GitCommandResult(process.ExitCode, stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

    private static async Task AwaitTerminatedProcessAsync(
        Process process,
        Task stdoutTask,
        Task stderrTask)
    {
        try
        {
            using var killWaitCts = new CancellationTokenSource(KillWaitTimeout);
            await process.WaitForExitAsync(killWaitCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort wait after kill.
        }

        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation/timeout.
        }
        catch (IOException)
        {
            // Pipe closed when process was killed.
        }
    }

    private static async Task ReadStreamAsync(
        StreamReader reader,
        StringBuilder buffer,
        RunLogLevel level,
        IReadOnlyList<string> secretTokens,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            var sanitized = SanitizeLine(line, secretTokens);
            if (buffer.Length < MaxCapturedChars)
            {
                var remaining = MaxCapturedChars - buffer.Length;
                if (sanitized.Length + Environment.NewLine.Length <= remaining)
                {
                    buffer.AppendLine(sanitized);
                }
                else
                {
                    buffer.Append(sanitized.AsSpan(0, Math.Max(0, remaining)));
                }
            }

            if (logAsync is not null && !string.IsNullOrWhiteSpace(sanitized))
            {
                await logAsync(level, sanitized, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to kill git process during cancellation/timeout.");
        }
    }

    private void TryDeleteDotGit(string workspaceDir)
    {
        var dotGitPath = Path.Combine(workspaceDir, ".git");
        if (!Directory.Exists(dotGitPath))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dotGitPath, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(dotGitPath, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up partial .git directory in '{WorkspaceDir}'.", workspaceDir);
        }
    }

    private static Dictionary<string, string> BuildGitEnvironment(IReadOnlyDictionary<string, string> proxyEnvironment)
    {
        var env = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (proxyEnvironment is not null)
        {
            foreach (var (key, value) in proxyEnvironment)
            {
                env[key] = value;
            }
        }

        env["GIT_TERMINAL_PROMPT"] = "0";
        // Restrict git (and any submodules/redirects) to HTTP(S) so traffic cannot bypass sing-box via ssh/git/file.
        env["GIT_ALLOW_PROTOCOL"] = "http:https";
        return env;
    }

    private static IReadOnlyList<string> BuildGitConfigArgs(
        Uri repoUri,
        IReadOnlyDictionary<string, string> gitEnv)
    {
        var args = new List<string>();

        // Pass -c http.proxy=<proxy> explicitly so a tampered .git/config on a reused PVC cannot disable proxy.
        if ((gitEnv.TryGetValue("HTTPS_PROXY", out var proxy) || gitEnv.TryGetValue("HTTP_PROXY", out proxy)) &&
            !string.IsNullOrWhiteSpace(proxy))
        {
            args.Add("-c");
            args.Add($"http.proxy={proxy}");
        }

        // When GH_TOKEN is injected for a GitHub repository, wire gh as an ephemeral credential helper
        // without persisting any token in .git/config or passing it on the command line.
        var ghToken = Environment.GetEnvironmentVariable(ProtocolConstants.GitHubTokenEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(ghToken) &&
            (string.Equals(repoUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(repoUri.Host, "www.github.com", StringComparison.OrdinalIgnoreCase)) &&
            IsExecutableOnPath("gh"))
        {
            var host = repoUri.Host.ToLowerInvariant();
            args.Add("-c");
            args.Add("credential.helper=");
            args.Add("-c");
            args.Add($"credential.https://{host}.helper=");
            args.Add("-c");
            args.Add($"credential.https://{host}.helper=!gh auth git-credential");
        }

        return args;
    }

    private static bool IsExecutableOnPath(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", string.Empty }
            : new[] { string.Empty };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                if (File.Exists(Path.Combine(dir, name + ext)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task EmitLogAsync(
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        RunLogLevel level,
        string message,
        CancellationToken cancellationToken)
    {
        if (logAsync is not null)
        {
            await logAsync(level, message, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool IsValidBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
            branchName == "@" ||
            branchName.StartsWith('-') ||
            branchName.StartsWith('/') ||
            branchName.EndsWith('/') ||
            branchName.EndsWith('.') ||
            branchName.Contains("..", StringComparison.Ordinal) ||
            branchName.Contains("//", StringComparison.Ordinal) ||
            branchName.Contains("@{", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var ch in branchName)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                return false;
            }
        }

        foreach (var segment in branchName.Split('/'))
        {
            if (segment.Length == 0 ||
                segment.StartsWith('.') ||
                segment.EndsWith(".lock", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static string SanitizeUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = "***",
                Password = string.Empty
            };
            return builder.Uri.AbsoluteUri;
        }

        return UrlCredentialsRegex().Replace(url, "://***@");
    }

    private static List<string> CollectSensitiveTokens(string repoUrl, IReadOnlyDictionary<string, string> gitEnv)
    {
        var tokens = new List<string>();
        AddUriSecrets(tokens, repoUrl);

        foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
        {
            if (gitEnv.TryGetValue(key, out var proxyVal))
            {
                AddUriSecrets(tokens, proxyVal);
            }
        }

        var ghToken = Environment.GetEnvironmentVariable(ProtocolConstants.GitHubTokenEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(ghToken))
        {
            tokens.Add(ghToken.Trim());
        }

        return tokens;
    }

    private static IReadOnlyList<string> AppendSensitiveTokens(IReadOnlyList<string> existing, string additionalUrl)
    {
        var list = new List<string>(existing);
        AddUriSecrets(list, additionalUrl);
        return list;
    }

    private static void AddUriSecrets(List<string> tokens, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.UserInfo))
        {
            return;
        }

        tokens.Add(uri.UserInfo);
        var unescapedUserInfo = Uri.UnescapeDataString(uri.UserInfo);
        if (!string.Equals(unescapedUserInfo, uri.UserInfo, StringComparison.Ordinal))
        {
            tokens.Add(unescapedUserInfo);
        }

        var colonIndex = uri.UserInfo.IndexOf(':');
        if (colonIndex >= 0 && colonIndex + 1 < uri.UserInfo.Length)
        {
            var rawPassword = uri.UserInfo[(colonIndex + 1)..];
            if (rawPassword.Length >= 3)
            {
                tokens.Add(rawPassword);
                var unescapedPassword = Uri.UnescapeDataString(rawPassword);
                if (!string.Equals(unescapedPassword, rawPassword, StringComparison.Ordinal))
                {
                    tokens.Add(unescapedPassword);
                }
            }
        }
    }

    internal static string SanitizeLine(string line, IReadOnlyList<string> secretTokens)
    {
        var sanitized = UrlCredentialsRegex().Replace(line, "://***@");

        foreach (var token in secretTokens)
        {
            if (!string.IsNullOrEmpty(token))
            {
                sanitized = sanitized.Replace(token, "***", StringComparison.Ordinal);
            }
        }

        return sanitized;
    }

    internal static bool AreEquivalentRepoUrls(string left, string right)
    {
        static string Normalize(string value)
        {
            var trimmed = value.Trim().TrimEnd('/');
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                var builder = new UriBuilder(uri)
                {
                    UserName = string.Empty,
                    Password = string.Empty
                };

                var normalized = builder.Uri.AbsoluteUri.TrimEnd('/');
                if (normalized.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                {
                    normalized = normalized[..^4];
                }

                return normalized;
            }

            if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^4];
            }

            return trimmed;
        }

        return string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);
    }

    private sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string Summary
        {
            get
            {
                var combined = string.IsNullOrWhiteSpace(StandardError) ? StandardOutput : StandardError;
                var trimmed = combined.Trim();
                return trimmed.Length > 500 ? trimmed[..500] + "..." : trimmed;
            }
        }
    }
}
