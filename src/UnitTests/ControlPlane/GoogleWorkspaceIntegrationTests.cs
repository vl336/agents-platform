using ControlPlane.Orchestration;
using PodRunner.Integrations;
using PodRunner.Security;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class GoogleWorkspaceIntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"gdocs-unit-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void ChildProcessEnvironment_BlocksRawGoogleWorkspaceConfig()
    {
        var parentEnv = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            [ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable] = """{"accessToken":"secret"}"""
        };

        var built = ChildProcessEnvironment.Build(parentEnv);
        Assert.False(built.ContainsKey(ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable));

        Assert.Throws<ArgumentException>(() =>
            ChildProcessEnvironment.Build(
                parentEnv,
                extraVariables: new Dictionary<string, string>
                {
                    [ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable] = "leak"
                }));
    }

    [Fact]
    public void KubernetesSandboxSpecBuilder_InjectsGoogleWorkspaceConfigViaSecret_OnlyWhenProvided()
    {
        var options = new SandboxOrchestrationOptions();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        const string configJson = """{"accessToken":"ya29.ephemeral"}""";

        var reqWithGoogle = new StartSandboxRequest(
            TaskId: taskId,
            RunId: runId,
            ExistingPvcName: null,
            ProxyProfile: "default",
            ProxyPort: 10801,
            HarnessType: HarnessType.Agy,
            AuthToken: "runner-jwt",
            GoogleWorkspaceConfigJson: configJson);

        var secret = KubernetesSandboxSpecBuilder.BuildRunSecret(
            "agent-secret-gws",
            taskId,
            runId,
            "runner-jwt",
            options,
            googleWorkspaceConfigJson: configJson);
        var pod = KubernetesSandboxSpecBuilder.BuildPod(
            "agent-run-gws",
            "agent-pvc-gws",
            "agent-secret-gws",
            reqWithGoogle,
            options);

        Assert.Equal(configJson, secret.StringData[ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable]);
        var envVar = Assert.Single(
            pod.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable);
        Assert.Equal("agent-secret-gws", envVar.ValueFrom.SecretKeyRef.Name);
        Assert.True(envVar.ValueFrom.SecretKeyRef.Optional);

        var reqWithoutGoogle = reqWithGoogle with { GoogleWorkspaceConfigJson = null };
        var secretNoGoogle = KubernetesSandboxSpecBuilder.BuildRunSecret("agent-secret-nogws", taskId, runId, "runner-jwt", options);
        var podNoGoogle = KubernetesSandboxSpecBuilder.BuildPod("agent-run-nogws", "agent-pvc-gws", "agent-secret-nogws", reqWithoutGoogle, options);

        Assert.False(secretNoGoogle.StringData.ContainsKey(ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable));
        Assert.DoesNotContain(
            podNoGoogle.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.GoogleWorkspaceConfigEnvironmentVariable);
    }

    [Fact]
    public void GoogleWorkspacePodRuntime_WritesMcpSettingsFileWhenMcpCommandConfigured()
    {
        var config = new GoogleWorkspacePodConfig(
            AccessToken: "ya29.test-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            DocsApiBaseUrl: "https://docs.googleapis.com",
            DriveApiBaseUrl: "https://www.googleapis.com/drive/v3",
            McpServerCommand: "npx",
            McpServerArgs: ["-y", "@modelcontextprotocol/server-gdrive"]);

        var home = Directory.CreateDirectory(Path.Combine(_tempRoot, "home")).FullName;
        var path = GoogleWorkspacePodRuntime.WriteMcpSettingsFile(home, config);

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        var content = File.ReadAllText(path!);
        Assert.Contains("google-workspace", content, StringComparison.Ordinal);
        Assert.Contains("ya29.test-token", content, StringComparison.Ordinal);
        Assert.Contains("@modelcontextprotocol/server-gdrive", content, StringComparison.Ordinal);

        // Regression check for critic CRITICAL #1: AgySessionStore MUST NEVER capture Google Workspace MCP settings/tokens!
        var capturedAgyBundle = global::PodRunner.Harness.AgySessionStore.CaptureBundle(home);
        Assert.Null(capturedAgyBundle);
        Assert.DoesNotContain("ya29.test-token", config.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../etc/passwd")]
    [InlineData("bad id with spaces")]
    [InlineData("ab")]
    public async Task GoogleDocsClient_RejectsInvalidDocumentIds(string invalidDocId)
    {
        var config = new GoogleWorkspacePodConfig(
            AccessToken: "ya29.test-token",
            ExpiresAt: DateTimeOffset.UtcNow.AddHours(1),
            DocsApiBaseUrl: "http://127.0.0.1:1",
            DriveApiBaseUrl: "http://127.0.0.1:1");

        using var client = new GoogleDocsClient(config);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetDocumentAsync(invalidDocId));
        await Assert.ThrowsAsync<ArgumentException>(() => client.AppendTextAsync(invalidDocId, "hello"));
    }
}
