using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using PodRunner.Harness;
using PodRunner.Hosting;
using PodRunner.Security;
using PodRunner.Services;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class PodRunnerHostedServiceTests
{
    private static PodRunnerConfiguration CreateConfig() => new(
        new RunnerChannelOptions
        {
            ControlPlaneUrl = new Uri("http://control-plane:8080"),
            RunId = Guid.NewGuid(),
            PodName = "pod-test",
            AuthToken = "secret-token"
        },
        new EgressGuardOptions(),
        new PodRunnerRuntimeOptions(new Uri("http://control-plane:8080"), null, null));

    [Fact]
    public async Task AddPodRunner_ResolvesExpectedServicesAndHarnesses()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPodRunner(CreateConfig());

        await using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IRunnerChannelClient>());
        Assert.NotNull(provider.GetRequiredService<IEgressGuard>());
        Assert.NotNull(provider.GetRequiredService<IGitWorkspacePreparer>());
        Assert.NotNull(provider.GetRequiredService<IAgyAuthAdapter>());
        Assert.NotNull(provider.GetRequiredService<IHarnessEventSink>());
        Assert.NotNull(provider.GetRequiredService<RunOrchestrator>());
        Assert.NotNull(provider.GetRequiredService<PodRunnerExitCode>());

        var harnessFactory = provider.GetRequiredService<IHarnessFactory>();
        Assert.NotNull(harnessFactory.Resolve(HarnessType.Mock));
        Assert.NotNull(harnessFactory.Resolve(HarnessType.Agy));

        var concreteAuth = provider.GetRequiredService<RunnerInteractiveAuthHandler>();
        var ifaceAuth = provider.GetRequiredService<IInteractiveAuthHandler>();
        Assert.Same(concreteAuth, ifaceAuth);
    }

    [Fact]
    public async Task HostedService_WhenCancelCommandArrivesBeforeStart_SetsExitCodeZeroAndStopsHost()
    {
        var config = CreateConfig();
        var client = new StubChannelClient();
        client.CommandWriter.TryWrite(new CancelTaskCommand(
            Guid.NewGuid(),
            config.Channel.RunId,
            "Cancelled before start",
            DateTimeOffset.UtcNow));

        var lifetime = new FakeHostApplicationLifetime();
        var exitCode = new PodRunnerExitCode { Value = 99 };
        var orchestrator = new RunOrchestrator(
            client,
            new StubEgressGuard(),
            null,
            config.Runtime.ControlPlaneUrl);

        var service = new PodRunnerHostedService(
            client,
            orchestrator,
            config.Channel,
            exitCode,
            lifetime,
            NullLogger<PodRunnerHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        Assert.Equal(0, exitCode.Value);
        Assert.True(lifetime.StopCalled);
        Assert.Equal(RunOutcome.Cancelled, Assert.Single(client.Completions));
    }

    [Fact]
    public async Task HostedService_WhenCancelReportTimesOut_SetsExitCodeOne()
    {
        var config = CreateConfig();
        var client = new StubChannelClient
        {
            ThrowOnComplete = new OperationCanceledException("timeout")
        };
        client.CommandWriter.TryWrite(new CancelTaskCommand(
            Guid.NewGuid(),
            config.Channel.RunId,
            "Cancelled",
            DateTimeOffset.UtcNow));

        var lifetime = new FakeHostApplicationLifetime();
        var exitCode = new PodRunnerExitCode();
        var orchestrator = new RunOrchestrator(client, new StubEgressGuard(), null, config.Runtime.ControlPlaneUrl);

        var service = new PodRunnerHostedService(
            client,
            orchestrator,
            config.Channel,
            exitCode,
            lifetime,
            NullLogger<PodRunnerHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        Assert.Equal(1, exitCode.Value);
        Assert.True(lifetime.StopCalled);
    }

    [Fact]
    public async Task HostedService_WhenStoppingTokenCancelled_SetsExitCodeZero()
    {
        var config = CreateConfig();
        var client = new StubChannelClient();
        var lifetime = new FakeHostApplicationLifetime();
        var exitCode = new PodRunnerExitCode { Value = 99 };
        var orchestrator = new RunOrchestrator(client, new StubEgressGuard(), null, config.Runtime.ControlPlaneUrl);

        var service = new PodRunnerHostedService(
            client,
            orchestrator,
            config.Channel,
            exitCode,
            lifetime,
            NullLogger<PodRunnerHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(0, exitCode.Value);
        Assert.True(lifetime.StopCalled);
    }

    [Fact]
    public async Task HostedService_WhenProtocolErrorThrown_SetsExitCodeOne()
    {
        var config = CreateConfig();
        var client = new StubChannelClient
        {
            ThrowOnConnect = new RunnerProtocolException(EventRejectCode.Unauthorized, "Unauthorized")
        };
        var lifetime = new FakeHostApplicationLifetime();
        var exitCode = new PodRunnerExitCode();
        var orchestrator = new RunOrchestrator(client, new StubEgressGuard(), null, config.Runtime.ControlPlaneUrl);

        var service = new PodRunnerHostedService(
            client,
            orchestrator,
            config.Channel,
            exitCode,
            lifetime,
            NullLogger<PodRunnerHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!;

        Assert.Equal(1, exitCode.Value);
        Assert.True(lifetime.StopCalled);
    }

    private sealed class StubChannelClient : IRunnerChannelClient
    {
        private readonly Channel<IControlPlaneCommand> _commands = Channel.CreateUnbounded<IControlPlaneCommand>();
        public ChannelWriter<IControlPlaneCommand> CommandWriter => _commands.Writer;
        public List<RunOutcome> Completions { get; } = [];
        public Exception? ThrowOnConnect { get; init; }
        public Exception? ThrowOnComplete { get; init; }

        public ChannelReader<IControlPlaneCommand> Commands => _commands.Reader;
        public CancellationToken CancellationRequestedToken => CancellationToken.None;
        public string? CancellationReason => null;
        public RunStatus CurrentStatus { get; private set; } = RunStatus.Starting;
        public bool IsConnected => true;

        public Task ConnectAndReportReadyAsync(CancellationToken cancellationToken = default) =>
            ThrowOnConnect is not null ? Task.FromException(ThrowOnConnect) : Task.CompletedTask;

        public Task SendStatusChangedAsync(RunStatus newStatus, string? message = null, CancellationToken cancellationToken = default)
        {
            CurrentStatus = newStatus;
            return Task.CompletedTask;
        }

        public Task SendLogAsync(RunLogLevel level, RunLogSource source, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendAgentMessageAsync(Guid messageId, string content, bool isFinal = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequestAuthAsync(Guid requestId, string authUrl, string? instructions = null, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendHarnessSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendCompletedAsync(RunOutcome outcome, string? summary = null, string? errorCode = null, string? errorMessage = null, DateTimeOffset? retryAfter = null, CancellationToken cancellationToken = default)
        {
            if (ThrowOnComplete is not null)
            {
                throw ThrowOnComplete;
            }

            CurrentStatus = outcome.ToRunStatus();
            Completions.Add(outcome);
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubEgressGuard : IEgressGuard
    {
        public Task<EgressGuardResult> VerifyAsync(Uri? proxyUri, Uri controlPlaneUrl, StartTaskCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new EgressGuardResult(true, true, null, new Dictionary<string, string>()));
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        public bool StopCalled { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => StopCalled = true;
    }
}
