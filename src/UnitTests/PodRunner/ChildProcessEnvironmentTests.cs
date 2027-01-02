using System.Diagnostics;
using PodRunner.Security;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class ChildProcessEnvironmentTests
{
    [Fact]
    public void Build_OnlyIncludesAllowlistedVariablesAndStripsRunnerToken()
    {
        var parentEnv = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/agent",
            [ProtocolConstants.GitHubTokenEnvironmentVariable] = "ghp_test_token",
            [ProtocolConstants.TokenEnvironmentVariable] = "super-secret-runner-token",
            ["POSTGRES_PASSWORD"] = "db-secret",
            ["CONTROL_PLANE_URL"] = "http://control-plane.platform-control.svc:8080"
        };

        var result = ChildProcessEnvironment.Build(
            parentEnvironment: parentEnv,
            extraVariables: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "http://sing-box.proxy-system.svc:10801"
            });

        Assert.Equal("/usr/bin", result["PATH"]);
        Assert.Equal("/home/agent", result["HOME"]);
        Assert.Equal("ghp_test_token", result[ProtocolConstants.GitHubTokenEnvironmentVariable]);
        Assert.Equal("http://sing-box.proxy-system.svc:10801", result["HTTP_PROXY"]);
        Assert.False(result.ContainsKey(ProtocolConstants.TokenEnvironmentVariable));
        Assert.False(result.ContainsKey("POSTGRES_PASSWORD"));
        Assert.False(result.ContainsKey("CONTROL_PLANE_URL"));
    }

    [Fact]
    public void Build_WhenRunnerTokenPassedInExtraVariables_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            ChildProcessEnvironment.Build(
                parentEnvironment: new Dictionary<string, string?>(),
                extraVariables: new Dictionary<string, string>
                {
                    [ProtocolConstants.TokenEnvironmentVariable] = "leaked-token"
                }));
    }

    [Fact]
    public void Build_WhenRunnerTokenPassedInAdditionalAllowedKeys_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            ChildProcessEnvironment.Build(
                parentEnvironment: new Dictionary<string, string?>(),
                additionalAllowedKeys: [ProtocolConstants.TokenEnvironmentVariable]));
    }

    [Fact]
    public void Build_CaseInsensitiveAndTrimmedForbiddenKeys_AreBlocked()
    {
        var parentEnv = new Dictionary<string, string?>
        {
            ["runner_auth_token"] = "lower-secret",
            [" RUNNER_AUTH_TOKEN "] = "spaced-secret",
            ["PATH"] = "/usr/bin"
        };

        var result = ChildProcessEnvironment.Build(parentEnvironment: parentEnv);
        Assert.Single(result);
        Assert.Equal("/usr/bin", result["PATH"]);

        Assert.Throws<ArgumentException>(() =>
            ChildProcessEnvironment.Build(
                parentEnvironment: new Dictionary<string, string?>(),
                extraVariables: new Dictionary<string, string> { [" runner_auth_token "] = "leaked" }));

        Assert.Throws<ArgumentException>(() =>
            ChildProcessEnvironment.Build(
                parentEnvironment: new Dictionary<string, string?>(),
                additionalAllowedKeys: ["Runner_Auth_Token"]));
    }

    [Fact]
    public async Task CreateStartInfo_RealChildProcess_DoesNotSeeRunnerAuthTokenInEnvironment()
    {
        var sentinelSecret = "test-secret-token-" + Guid.NewGuid().ToString("N");
        var sentinelGhToken = "ghp_test_child_" + Guid.NewGuid().ToString("N");
        var previousToken = Environment.GetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable);
        var previousGhToken = Environment.GetEnvironmentVariable(ProtocolConstants.GitHubTokenEnvironmentVariable);
        var previousUnrelated = Environment.GetEnvironmentVariable("PODRUNNER_UNRELATED_SECRET");

        try
        {
            Environment.SetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable, sentinelSecret);
            Environment.SetEnvironmentVariable(ProtocolConstants.GitHubTokenEnvironmentVariable, sentinelGhToken);
            Environment.SetEnvironmentVariable("PODRUNNER_UNRELATED_SECRET", "must-not-leak");

            var startInfo = OperatingSystem.IsWindows()
                ? ChildProcessEnvironment.CreateStartInfo(
                    fileName: "cmd.exe",
                    arguments: ["/c", "set"],
                    extraVariables: new Dictionary<string, string> { ["ALLOWED_CUSTOM_VAR"] = "visible-value" })
                : ChildProcessEnvironment.CreateStartInfo(
                    fileName: "/usr/bin/env",
                    extraVariables: new Dictionary<string, string> { ["ALLOWED_CUSTOM_VAR"] = "visible-value" });

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);

            var stdout = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.Equal(0, process.ExitCode);
            Assert.Contains("ALLOWED_CUSTOM_VAR=visible-value", stdout, StringComparison.Ordinal);
            Assert.Contains($"{ProtocolConstants.GitHubTokenEnvironmentVariable}={sentinelGhToken}", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(ProtocolConstants.TokenEnvironmentVariable, stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sentinelSecret, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("PODRUNNER_UNRELATED_SECRET", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("must-not-leak", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProtocolConstants.TokenEnvironmentVariable, previousToken);
            Environment.SetEnvironmentVariable(ProtocolConstants.GitHubTokenEnvironmentVariable, previousGhToken);
            Environment.SetEnvironmentVariable("PODRUNNER_UNRELATED_SECRET", previousUnrelated);
        }
    }
}
