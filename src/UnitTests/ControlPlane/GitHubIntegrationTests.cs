using System.Text;
using ControlPlane.Integrations.GitHub;
using ControlPlane.Orchestration;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class GitHubIntegrationTests
{
    [Fact]
    public void SignatureValidator_AcceptsValidHmacSha256_AndRejectsInvalidOrMissing()
    {
        const string secret = "super-secret-webhook-key";
        var payload = Encoding.UTF8.GetBytes("""{"action":"created"}""");
        var validHeader = GitHubWebhookSignatureValidator.ComputeHeader(payload, secret);

        Assert.True(GitHubWebhookSignatureValidator.Verify(payload, validHeader, secret));
        Assert.False(GitHubWebhookSignatureValidator.Verify(payload, validHeader, "wrong-secret"));
        Assert.False(GitHubWebhookSignatureValidator.Verify(payload, "sha256=" + new string('0', 64), secret));
        Assert.False(GitHubWebhookSignatureValidator.Verify(payload, "sha1=abc", secret));
        Assert.False(GitHubWebhookSignatureValidator.Verify(payload, null, secret));
        Assert.False(GitHubWebhookSignatureValidator.Verify(payload, validHeader, null));
    }

    [Theory]
    [InlineData("@agent please fix tests", "@agent", true, "please fix tests")]
    [InlineData("Hey @AGENT: refactor module", "@agent", true, "refactor module")]
    [InlineData("(@agent) run check", "@agent", true, ") run check")]
    [InlineData("@agent", "@agent", true, "@agent")]
    [InlineData("hello @agent_other do not trigger", "@agent", false, "")]
    [InlineData("plain comment without mention", "@agent", false, "")]
    public void WebhookHandler_TryMatchMention_MatchesWordBoundaryOnly(
        string body,
        string mention,
        bool expectedMatch,
        string expectedPrompt)
    {
        var matched = GitHubWebhookHandler.TryMatchMention(body, mention, out var prompt);
        Assert.Equal(expectedMatch, matched);
        if (expectedMatch)
        {
            Assert.Equal(expectedPrompt, prompt);
        }
    }

    [Fact]
    public void SandboxTokenProvider_ResolvesLeastPrivilegeRepoScopedTokenOnly()
    {
        var options = new GitHubIntegrationOptions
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
}
