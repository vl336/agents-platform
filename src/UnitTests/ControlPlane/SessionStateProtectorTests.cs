using System.Security.Cryptography;
using ControlPlane.Orchestration;
using ControlPlane.RunnerChannel;
using ControlPlane.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace UnitTests.ControlPlane;

public sealed class SessionStateProtectorTests
{
    private const string ValidKey = "unit-test-session-encryption-key-32-bytes-minimum!";

    [Fact]
    public void EncryptDecrypt_RoundTrip_ProducesDifferentCiphertextsPerCall()
    {
        var protector = CreateProtector(ValidKey, Environments.Production);
        const string plaintext = "H4sIAAAAAAAA/session-bundle-secret-payload";

        var c1 = protector.Encrypt(plaintext);
        var c2 = protector.Encrypt(plaintext);

        Assert.StartsWith("v1:", c1, StringComparison.Ordinal);
        Assert.NotEqual(c1, c2);
        Assert.DoesNotContain(plaintext, c1, StringComparison.Ordinal);
        Assert.Equal(plaintext, protector.Decrypt(c1));
        Assert.Equal(plaintext, protector.Decrypt(c2));
    }

    [Fact]
    public void Decrypt_TamperedCiphertext_ThrowsCryptographicException()
    {
        var protector = CreateProtector(ValidKey, Environments.Production);
        var ciphertext = protector.Encrypt("secret-token-data");

        var raw = Convert.FromBase64String(ciphertext["v1:".Length..]);
        raw[^1] ^= 0xFF;
        var tampered = "v1:" + Convert.ToBase64String(raw);

        Assert.ThrowsAny<CryptographicException>(() => protector.Decrypt(tampered));
    }

    [Fact]
    public void Constructor_InProductionWithoutKey_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CreateProtector(null, Environments.Production));
        Assert.Contains("SESSION_ENCRYPTION_KEY", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructor_WithShortKey_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CreateProtector("too-short-key", Environments.Development));
        Assert.Contains("32", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void KubernetesSandboxSpecBuilder_IncludesSessionBundleInSecretAndPodEnv_OnlyWhenProvided()
    {
        var options = new SandboxOrchestrationOptions();
        var taskId = Guid.NewGuid();
        var runId = Guid.NewGuid();

        var requestWithSession = new StartSandboxRequest(
            TaskId: taskId,
            RunId: runId,
            ExistingPvcName: null,
            ProxyProfile: "default",
            ProxyPort: 1080,
            HarnessType: HarnessType.Agy,
            AuthToken: "jwt-token",
            SessionBundleBase64: "encoded-session-bundle");

        var secretWithSession = KubernetesSandboxSpecBuilder.BuildRunSecret(
            "agent-secret-test",
            taskId,
            runId,
            "jwt-token",
            options,
            requestWithSession.SessionBundleBase64);
        var podWithSession = KubernetesSandboxSpecBuilder.BuildPod(
            "agent-run-test",
            "agent-pvc-test",
            "agent-secret-test",
            requestWithSession,
            options);

        Assert.Equal("encoded-session-bundle", secretWithSession.StringData[ProtocolConstants.SessionBundleEnvironmentVariable]);
        var sessionEnv = Assert.Single(
            podWithSession.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.SessionBundleEnvironmentVariable);
        Assert.Equal("agent-secret-test", sessionEnv.ValueFrom.SecretKeyRef.Name);
        Assert.Equal(ProtocolConstants.SessionBundleEnvironmentVariable, sessionEnv.ValueFrom.SecretKeyRef.Key);
        Assert.True(sessionEnv.ValueFrom.SecretKeyRef.Optional);

        var requestWithoutSession = requestWithSession with { SessionBundleBase64 = null };
        var secretWithoutSession = KubernetesSandboxSpecBuilder.BuildRunSecret(
            "agent-secret-test2",
            taskId,
            runId,
            "jwt-token",
            options,
            null);
        var podWithoutSession = KubernetesSandboxSpecBuilder.BuildPod(
            "agent-run-test2",
            "agent-pvc-test",
            "agent-secret-test2",
            requestWithoutSession,
            options);

        Assert.False(secretWithoutSession.StringData.ContainsKey(ProtocolConstants.SessionBundleEnvironmentVariable));
        Assert.DoesNotContain(
            podWithoutSession.Spec.Containers[0].Env,
            e => e.Name == ProtocolConstants.SessionBundleEnvironmentVariable);
    }

    private static AesGcmSessionStateProtector CreateProtector(string? key, string environmentName)
    {
        var dict = new Dictionary<string, string?>();
        if (key is not null)
        {
            dict["SESSION_ENCRYPTION_KEY"] = key;
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();

        return new AesGcmSessionStateProtector(
            config,
            Options.Create(new RunnerAuthOptions()),
            NullLogger<AesGcmSessionStateProtector>.Instance,
            new StubHostEnvironment(environmentName));
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "ControlPlane";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
