using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Client;
using PodRunner.Services;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class RunnerCancellationReporterTests
{
    [Fact]
    public async Task ReportCancelledAsync_WhenStarting_SkipsCancellingStatus()
    {
        var client = new FakeRunnerChannelClient(RunStatus.Starting);

        var ok = await RunnerCancellationReporter.ReportCancelledAsync(
            client,
            "Stopped early",
            NullLogger.Instance);

        Assert.True(ok);
        Assert.Empty(client.StatusChanges);
        var completed = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Cancelled, completed.Outcome);
        Assert.Equal("Stopped early", completed.Summary);
    }

    [Fact]
    public async Task ReportCancelledAsync_WhenRunning_SendsCancellingThenCompleted()
    {
        var client = new FakeRunnerChannelClient(RunStatus.Running);

        var ok = await RunnerCancellationReporter.ReportCancelledAsync(
            client,
            "User cancelled",
            NullLogger.Instance);

        Assert.True(ok);
        var status = Assert.Single(client.StatusChanges);
        Assert.Equal(RunStatus.Cancelling, status.Status);
        Assert.Equal("User cancelled", status.Message);
        var completed = Assert.Single(client.Completions);
        Assert.Equal(RunOutcome.Cancelled, completed.Outcome);
        Assert.Equal("User cancelled", completed.Summary);
    }

    [Fact]
    public async Task ReportCancelledAsync_WhenAlreadyTerminal_DoesNotSendAnything()
    {
        var client = new FakeRunnerChannelClient(RunStatus.Completed);

        var ok = await RunnerCancellationReporter.ReportCancelledAsync(
            client,
            "Late cancel",
            NullLogger.Instance);

        Assert.True(ok);
        Assert.Empty(client.StatusChanges);
        Assert.Empty(client.Completions);
    }

    [Fact]
    public async Task ReportCancelledAsync_WhenCompletedThrowsOperationCanceled_ReturnsFalse()
    {
        var client = new FakeRunnerChannelClient(RunStatus.Running)
        {
            ThrowOnComplete = new OperationCanceledException("timed out")
        };

        var ok = await RunnerCancellationReporter.ReportCancelledAsync(
            client,
            "Timeout cancel",
            NullLogger.Instance,
            gracePeriod: TimeSpan.FromMilliseconds(50));

        Assert.False(ok);
    }

    private sealed class FakeRunnerChannelClient(RunStatus initialStatus) : IRunnerChannelClient
    {
        private readonly Channel<IControlPlaneCommand> _commands = Channel.CreateUnbounded<IControlPlaneCommand>();
        public List<(RunStatus Status, string? Message)> StatusChanges { get; } = [];
        public List<(RunOutcome Outcome, string? Summary)> Completions { get; } = [];
        public Exception? ThrowOnComplete { get; init; }

        public ChannelReader<IControlPlaneCommand> Commands => _commands.Reader;
        public CancellationToken CancellationRequestedToken => CancellationToken.None;
        public string? CancellationReason => null;
        public RunStatus CurrentStatus { get; private set; } = initialStatus;
        public bool IsConnected => true;

        public Task ConnectAndReportReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SendStatusChangedAsync(RunStatus newStatus, string? message = null, CancellationToken cancellationToken = default)
        {
            CurrentStatus = newStatus;
            StatusChanges.Add((newStatus, message));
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
            Completions.Add((outcome, summary));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
