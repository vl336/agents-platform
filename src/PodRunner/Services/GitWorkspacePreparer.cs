using System.Diagnostics;
using System.Text;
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
/// Runs all git commands via <see cref="ChildProcessEnvironment"/> with the validated proxy
/// environment so git traffic goes through sing-box and never sees RUNNER_AUTH_TOKEN.
/// </summary>
public sealed class GitWorkspacePreparer(
    ILogger<GitWorkspacePreparer> logger,
    TimeSpan? commandTimeout = null) : IGitWorkspacePreparer
{
    private readonly ILogger<GitWorkspacePreparer> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TimeSpan _commandTimeout = commandTimeout ?? TimeSpan.FromMinutes(5);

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
        if (repoUrl.StartsWith('-'))
        {
            return WorkspacePrepareResult.Fail("REPOSITORY_URL_INVALID", "RepositoryUrl must not start with '-'.");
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
                logAsync,
                cancellationToken).ConfigureAwait(false);
        }

        return await UpdateAndCheckoutAsync(
            workspaceDir,
            repoUrl,
            safeRepoUrl,
            branchName,
            gitEnv,
            logAsync,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkspacePrepareResult> CloneAndCheckoutAsync(
        string workspaceDir,
        string repoUrl,
        string safeRepoUrl,
        string branchName,
        IReadOnlyDictionary<string, string> gitEnv,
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
            var clone = await RunGitAsync(
                workspaceDir,
                ["clone", "--", repoUrl, "."],
                gitEnv,
                repoUrl,
                safeRepoUrl,
                logAsync,
                cancellationToken).ConfigureAwait(false);

            if (clone.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_CLONE_FAILED",
                    $"git clone failed (exit {clone.ExitCode}): {clone.Summary}");
            }
        }
        else
        {
            // PVC root contains ext4 'lost+found': initialize in place and fetch origin.
            var init = await RunGitAsync(workspaceDir, ["init"], gitEnv, repoUrl, safeRepoUrl, logAsync, cancellationToken).ConfigureAwait(false);
            if (init.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail("GIT_INIT_FAILED", $"git init failed (exit {init.ExitCode}): {init.Summary}");
            }

            var remoteAdd = await RunGitAsync(workspaceDir, ["remote", "add", "origin", "--", repoUrl], gitEnv, repoUrl, safeRepoUrl, logAsync, cancellationToken).ConfigureAwait(false);
            if (remoteAdd.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail("GIT_REMOTE_FAILED", $"git remote add origin failed (exit {remoteAdd.ExitCode}): {remoteAdd.Summary}");
            }

            var fetch = await RunGitAsync(workspaceDir, ["fetch", "--prune", "origin"], gitEnv, repoUrl, safeRepoUrl, logAsync, cancellationToken).ConfigureAwait(false);
            if (fetch.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail("GIT_FETCH_FAILED", $"git fetch origin failed (exit {fetch.ExitCode}): {fetch.Summary}");
            }
        }

        var checkoutResult = await EnsureBranchCheckedOutAsync(
            workspaceDir,
            branchName,
            pullIfRemoteExists: false,
            gitEnv,
            repoUrl,
            safeRepoUrl,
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
            ["remote", "get-url", "origin"],
            gitEnv,
            repoUrl,
            safeRepoUrl,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        if (remoteUrl.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_REMOTE_INVALID",
                $"Failed to read origin remote URL (exit {remoteUrl.ExitCode}): {remoteUrl.Summary}");
        }

        var existingOrigin = remoteUrl.StandardOutput.Trim();
        if (!AreEquivalentRepoUrls(existingOrigin, repoUrl))
        {
            return WorkspacePrepareResult.Fail(
                "WORKSPACE_REPO_MISMATCH",
                $"Workspace origin '{SanitizeUrl(existingOrigin)}' does not match requested repository '{safeRepoUrl}'.");
        }

        var status = await RunGitAsync(
            workspaceDir,
            ["status", "--short", "--branch"],
            gitEnv,
            repoUrl,
            safeRepoUrl,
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
            ["fetch", "--prune", "origin"],
            gitEnv,
            repoUrl,
            safeRepoUrl,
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
            pullIfRemoteExists: true,
            gitEnv,
            repoUrl,
            safeRepoUrl,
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
        bool pullIfRemoteExists,
        IReadOnlyDictionary<string, string> gitEnv,
        string repoUrl,
        string safeRepoUrl,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        var hasLocalBranch = await RefExistsAsync(workspaceDir, $"refs/heads/{branchName}", gitEnv, repoUrl, safeRepoUrl, cancellationToken)
            .ConfigureAwait(false);
        var hasRemoteBranch = await RefExistsAsync(workspaceDir, $"refs/remotes/origin/{branchName}", gitEnv, repoUrl, safeRepoUrl, cancellationToken)
            .ConfigureAwait(false);

        if (hasLocalBranch)
        {
            var checkout = await RunGitAsync(
                workspaceDir,
                ["checkout", branchName],
                gitEnv,
                repoUrl,
                safeRepoUrl,
                logAsync,
                cancellationToken).ConfigureAwait(false);

            if (checkout.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_CHECKOUT_FAILED",
                    $"git checkout '{branchName}' failed (exit {checkout.ExitCode}): {checkout.Summary}");
            }

            if (pullIfRemoteExists && hasRemoteBranch)
            {
                var pull = await RunGitAsync(
                    workspaceDir,
                    ["pull", "--ff-only", "origin", branchName],
                    gitEnv,
                    repoUrl,
                    safeRepoUrl,
                    logAsync,
                    cancellationToken).ConfigureAwait(false);

                if (pull.ExitCode != 0)
                {
                    return WorkspacePrepareResult.Fail(
                        "GIT_PULL_FAILED",
                        $"git pull --ff-only origin '{branchName}' failed (exit {pull.ExitCode}): {pull.Summary}");
                }
            }

            return WorkspacePrepareResult.Ok(wasCloned: false);
        }

        if (hasRemoteBranch)
        {
            var checkoutTrack = await RunGitAsync(
                workspaceDir,
                ["checkout", "-B", branchName, "--track", $"origin/{branchName}"],
                gitEnv,
                repoUrl,
                safeRepoUrl,
                logAsync,
                cancellationToken).ConfigureAwait(false);

            if (checkoutTrack.ExitCode != 0)
            {
                return WorkspacePrepareResult.Fail(
                    "GIT_CHECKOUT_FAILED",
                    $"git checkout -B '{branchName}' --track 'origin/{branchName}' failed (exit {checkoutTrack.ExitCode}): {checkoutTrack.Summary}");
            }

            return WorkspacePrepareResult.Ok(wasCloned: false);
        }

        // Branch does not exist yet locally or on origin: create a new local branch.
        // If HEAD is unborn (e.g. git init + fetch on a PVC with lost+found), base it on origin's default branch.
        var hasHead = await RefExistsAsync(workspaceDir, "HEAD", gitEnv, repoUrl, safeRepoUrl, cancellationToken)
            .ConfigureAwait(false);

        List<string> createArgs = ["checkout", "-b", branchName];
        if (!hasHead)
        {
            var startPoint = await ResolveDefaultOriginRefAsync(workspaceDir, gitEnv, repoUrl, safeRepoUrl, cancellationToken)
                .ConfigureAwait(false);
            if (startPoint is not null)
            {
                createArgs.Add("--no-track");
                createArgs.Add(startPoint);
            }
        }

        var createBranch = await RunGitAsync(
            workspaceDir,
            createArgs,
            gitEnv,
            repoUrl,
            safeRepoUrl,
            logAsync,
            cancellationToken).ConfigureAwait(false);

        if (createBranch.ExitCode != 0)
        {
            return WorkspacePrepareResult.Fail(
                "GIT_CHECKOUT_FAILED",
                $"git checkout -b '{branchName}' failed (exit {createBranch.ExitCode}): {createBranch.Summary}");
        }

        return WorkspacePrepareResult.Ok(wasCloned: false);
    }

    private async Task<string?> ResolveDefaultOriginRefAsync(
        string workspaceDir,
        IReadOnlyDictionary<string, string> gitEnv,
        string repoUrl,
        string safeRepoUrl,
        CancellationToken cancellationToken)
    {
        if (await RefExistsAsync(workspaceDir, "refs/remotes/origin/HEAD", gitEnv, repoUrl, safeRepoUrl, cancellationToken).ConfigureAwait(false))
        {
            return "origin/HEAD";
        }

        // Ask git to resolve remote HEAD automatically (creates refs/remotes/origin/HEAD when supported).
        await RunGitAsync(
            workspaceDir,
            ["remote", "set-head", "origin", "--auto"],
            gitEnv,
            repoUrl,
            safeRepoUrl,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        if (await RefExistsAsync(workspaceDir, "refs/remotes/origin/HEAD", gitEnv, repoUrl, safeRepoUrl, cancellationToken).ConfigureAwait(false))
        {
            return "origin/HEAD";
        }

        foreach (var candidate in new[] { "main", "master" })
        {
            if (await RefExistsAsync(workspaceDir, $"refs/remotes/origin/{candidate}", gitEnv, repoUrl, safeRepoUrl, cancellationToken).ConfigureAwait(false))
            {
                return $"origin/{candidate}";
            }
        }

        var refs = await RunGitAsync(
            workspaceDir,
            ["for-each-ref", "--format=%(refname:short)", "refs/remotes/origin"],
            gitEnv,
            repoUrl,
            safeRepoUrl,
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
        string repoUrl,
        string safeRepoUrl,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            workspaceDir,
            ["rev-parse", "--verify", "--quiet", refName],
            gitEnv,
            repoUrl,
            safeRepoUrl,
            logAsync: null,
            cancellationToken).ConfigureAwait(false);

        return result.ExitCode == 0;
    }

    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> gitEnv,
        string rawRepoUrl,
        string safeRepoUrl,
        Func<RunLogLevel, string, CancellationToken, Task>? logAsync,
        CancellationToken cancellationToken)
    {
        var startInfo = ChildProcessEnvironment.CreateStartInfo(
            "git",
            arguments,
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
            rawRepoUrl,
            safeRepoUrl,
            logAsync,
            linkedCts.Token);

        var stderrTask = ReadStreamAsync(
            process.StandardError,
            stderrBuilder,
            RunLogLevel.Info,
            rawRepoUrl,
            safeRepoUrl,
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
            if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new GitCommandResult(-1, stdoutBuilder.ToString(), $"git command timed out after {_commandTimeout.TotalSeconds:0}s.");
            }

            throw;
        }

        return new GitCommandResult(process.ExitCode, stdoutBuilder.ToString(), stderrBuilder.ToString());
    }

    private static async Task ReadStreamAsync(
        StreamReader reader,
        StringBuilder buffer,
        RunLogLevel level,
        string rawRepoUrl,
        string safeRepoUrl,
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

            var sanitized = SanitizeLine(line, rawRepoUrl, safeRepoUrl);
            buffer.AppendLine(sanitized);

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
        return env;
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

    private static bool IsValidBranchName(string branchName)
    {
        if (string.IsNullOrWhiteSpace(branchName) ||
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

        return url;
    }

    private static string SanitizeLine(string line, string rawRepoUrl, string safeRepoUrl) =>
        !string.Equals(rawRepoUrl, safeRepoUrl, StringComparison.Ordinal)
            ? line.Replace(rawRepoUrl, safeRepoUrl, StringComparison.Ordinal)
            : line;

    private static bool AreEquivalentRepoUrls(string left, string right)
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
                return builder.Uri.AbsoluteUri.TrimEnd('/');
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
