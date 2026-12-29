using ControlPlane.Orchestration;
using ControlPlane.Services;
using Microsoft.Extensions.Options;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class GitHubSandboxTokenTests
{
    [Fact]
    public void SandboxTokenProvider_ResolvesLeastPrivilegeRepoScopedTokenOnly()
    {
        var options = new GitHubSandboxTokenOptions
        {
            AllowedRepositories = ["vl336/agents-platform", "vl336/fallback-repo"],
            RepositorySandboxTokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["vl336/agents-platform"] = "ghp_repo_specific_token"
            },
            DefaultSandboxToken = "ghp_allowed_fallback"
        };

        var provider = new GitHubSandboxTokenProvider(Options.Create(options));

        Assert.Equal("ghp_repo_specific_token", provider.ResolveTokenForRepository("https://github.com/vl336/agents-platform.git"));
        Assert.Equal("ghp_repo_specific_token", provider.ResolveTokenForRepository("https://github.com/VL336/AGENTS-PLATFORM"));
        Assert.Equal("ghp_allowed_fallback", provider.ResolveTokenForRepository("https://github.com/vl336/fallback-repo.git"));
        Assert.Null(provider.ResolveTokenForRepository("https://github.com/other/unlisted-repo.git"));
        Assert.Null(provider.ResolveTokenForRepository("https://gitlab.com/vl336/agents-platform.git"));
    }

    [Fact]
    public void KubernetesSandboxSpecBuilder_InjectsGhTokenViaSecret_OnlyWhenProvided()
    {
        var options = new SandboxOrchestrationOptions();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var request = new StartSandboxRequest(
            TaskId: taskId,
            RunId: runId,
            ExistingPvcName: null,
            ProxyProfile: "default",
            ProxyPort: 10801,
            HarnessType: HarnessType.Agy,
            AuthToken: "runner-jwt",
            SessionBundleBase64: null,
            GitHubToken: "ghp_scoped_pat");

        var secret = KubernetesSandboxSpecBuilder.BuildRunSecret(
            "agent-secret-gh",
            taskId,
            runId,
            "runner-jwt",
            options,
            null,
            request.GitHubToken);
        var pod = KubernetesSandboxSpecBuilder.BuildPod(
            "agent-run-gh",
            "agent-pvc-gh",
            "agent-secret-gh",
            request,
            options);

        Assert.Equal("ghp_scoped_pat", secret.StringData[ProtocolConstants.GitHubTokenEnvironmentVariable]);
        var ghEnv = Assert.Single(
            pod.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.GitHubTokenEnvironmentVariable);
        Assert.Equal("agent-secret-gh", ghEnv.ValueFrom.SecretKeyRef.Name);
        Assert.Equal(ProtocolConstants.GitHubTokenEnvironmentVariable, ghEnv.ValueFrom.SecretKeyRef.Key);
        Assert.True(ghEnv.ValueFrom.SecretKeyRef.Optional);

        var requestWithoutToken = request with { GitHubToken = null };
        var secretWithoutToken = KubernetesSandboxSpecBuilder.BuildRunSecret(
            "agent-secret-nogh",
            taskId,
            runId,
            "runner-jwt",
            options);
        var podWithoutToken = KubernetesSandboxSpecBuilder.BuildPod(
            "agent-run-nogh",
            "agent-pvc-gh",
            "agent-secret-nogh",
            requestWithoutToken,
            options);

        Assert.False(secretWithoutToken.StringData.ContainsKey(ProtocolConstants.GitHubTokenEnvironmentVariable));
        Assert.DoesNotContain(
            podWithoutToken.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.GitHubTokenEnvironmentVariable);
    }

    [Theory]
    [InlineData("error: gh auth failed with ghp_1234567890abcdefghijKLMN", "ghp_1234567890abcdefghijKLMN")]
    [InlineData("token github_pat_11ABCDEFG_0123456789abcdef rejected", "github_pat_11ABCDEFG_0123456789abcdef")]
    public void AgyAuthErrorClassifier_RedactSecrets_MasksGitHubTokens(string raw, string secret)
    {
        var redacted = AgyAuthErrorClassifier.RedactSecrets(raw);
        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }
}
