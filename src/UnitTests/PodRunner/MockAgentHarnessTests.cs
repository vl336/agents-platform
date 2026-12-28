using System.Threading.Channels;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class MockAgentHarnessTests : IDisposable
{
    private readonly string _workspaceDir;

    public MockAgentHarnessTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), $"mock-harness-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            Directory.Delete(_workspaceDir, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_NormalRun_ReadsAppendsWorkspaceFileAndStreamsLogs()
    {
        var filePath = Path.Combine(_workspaceDir, MockAgentHarness.DefaultTargetFile);
        await File.WriteAllTextAsync(filePath, "existing-line\n");

        var sink = new RecordingEventSink();
        var harness = new MockAgentHarness();
        var context = CreateContext(
            new Dictionary<string, string>
            {
                ["mock.steps"] = "2",
                ["mock.stepDelayMs"] = "0"
            },
            sink);

        var result = await harness.RunAsync(context);

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Contains(sink.Logs, l => l.Text.Contains("Mock step 1/2"));
        Assert.Contains(sink.Logs, l => l.Text.Contains("Mock step 2/2"));
        Assert.Contains(sink.AgentMessages, m => m.IsFinal);

        var content = await File.ReadAllTextAsync(filePath);
        Assert.Contains("existing-line", content);
        Assert.Contains("step 1/2 completed", content);
        Assert.Contains("step 2/2 completed", content);
    }

    [Fact]
    public async Task RunAsync_LiveUserMessages_AppendsAndAcknowledges()
    {
        var sink = new RecordingEventSink();
        var userMessages = Channel.CreateUnbounded<UserMessageCommand>();
        var runId = Guid.NewGuid();

        await userMessages.Writer.WriteAsync(new UserMessageCommand(
            Guid.NewGuid(),
            runId,
            Guid.NewGuid(),
            "Please add unit tests",
            DateTimeOffset.UtcNow));

        var harness = new MockAgentHarness();
        var context = CreateContext(
            new Dictionary<string, string>
            {
                ["mock.steps"] = "1",
                ["mock.stepDelayMs"] = "0",
                ["mock.waitForUserMessages"] = "1"
            },
            sink,
            userMessages: userMessages.Reader);

        var result = await harness.RunAsync(context);

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Contains(sink.AgentMessages, m => !m.IsFinal && m.Content.Contains("Please add unit tests"));

        var content = await File.ReadAllTextAsync(Path.Combine(_workspaceDir, MockAgentHarness.DefaultTargetFile));
        Assert.Contains("Please add unit tests", content);
    }

    [Fact]
    public async Task RunAsync_InteractiveAuth_ValidatesCodeAndDoesNotLogCode()
    {
        var sink = new RecordingEventSink();
        var authHandler = new StubAuthHandler("SUPER-SECRET-CODE");
        var harness = new MockAgentHarness();
        var context = CreateContext(
            new Dictionary<string, string>
            {
                ["mock.steps"] = "1",
                ["mock.stepDelayMs"] = "0",
                ["mock.requireAuth"] = "true",
                ["mock.expectedAuthCode"] = "SUPER-SECRET-CODE"
            },
            sink,
            authHandler: authHandler);

        var result = await harness.RunAsync(context);

        Assert.Equal(RunOutcome.Completed, result.Outcome);
        Assert.Single(authHandler.Requests);
        Assert.DoesNotContain(sink.Logs, l => l.Text.Contains("SUPER-SECRET-CODE", StringComparison.Ordinal));
        Assert.DoesNotContain(sink.AgentMessages, m => m.Content.Contains("SUPER-SECRET-CODE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_InteractiveAuthWithWrongCode_ReturnsFailed()
    {
        var sink = new RecordingEventSink();
        var authHandler = new StubAuthHandler("WRONG-CODE");
        var harness = new MockAgentHarness();
        var context = CreateContext(
            new Dictionary<string, string>
            {
                ["mock.steps"] = "1",
                ["mock.stepDelayMs"] = "0",
                ["mock.requireAuth"] = "true",
                ["mock.expectedAuthCode"] = "EXPECTED-CODE"
            },
            sink,
            authHandler: authHandler);

        var result = await harness.RunAsync(context);

        Assert.Equal(RunOutcome.Failed, result.Outcome);
        Assert.Equal("AUTH_CODE_INVALID", result.ErrorCode);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../outside.txt")]
    public async Task RunAsync_PathTraversalTargetFile_ThrowsInvalidOperationException(string badPath)
    {
        var sink = new RecordingEventSink();
        var harness = new MockAgentHarness();
        var context = CreateContext(
            new Dictionary<string, string> { ["mock.targetFile"] = badPath },
            sink);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.RunAsync(context));
    }

    [Fact]
    public void HarnessRegistry_ResolvesRegisteredAndReturnsNullForUnknown()
    {
        var mock = new MockAgentHarness();
        var registry = new HarnessRegistry([mock]);

        Assert.Same(mock, registry.Resolve(HarnessType.Mock));
        Assert.Null(registry.Resolve(HarnessType.Agy));
    }

    private HarnessExecutionContext CreateContext(
        IReadOnlyDictionary<string, string> options,
        RecordingEventSink sink,
        ChannelReader<UserMessageCommand>? userMessages = null,
        IInteractiveAuthHandler? authHandler = null)
    {
        var cmd = new StartTaskCommand(
            CommandId: Guid.NewGuid(),
            RunId: Guid.NewGuid(),
            TaskId: Guid.NewGuid(),
            RepositoryUrl: "https://example.invalid/repo.git",
            BranchName: "main",
            Prompt: "Do mock work",
            HarnessType: HarnessType.Mock,
            ProxyProfile: "default",
            IssuedAt: DateTimeOffset.UtcNow,
            Options: options);

        return new HarnessExecutionContext(
            Command: cmd,
            WorkspaceDirectory: _workspaceDir,
            ProxyEnvironment: new Dictionary<string, string>(),
            UserMessages: userMessages ?? Channel.CreateUnbounded<UserMessageCommand>().Reader,
            UserInputResponses: Channel.CreateUnbounded<UserInputResponseCommand>().Reader,
            AuthHandler: authHandler ?? new StubAuthHandler("UNUSED"),
            Events: sink);
    }

    private sealed class StubAuthHandler(string codeToReturn) : IInteractiveAuthHandler
    {
        public List<AuthPromptRequest> Requests { get; } = [];

        public Task<string> RequestAuthCodeAsync(AuthPromptRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(codeToReturn);
        }
    }

    private sealed class RecordingEventSink : IHarnessEventSink
    {
        public List<(RunLogLevel Level, string Text)> Logs { get; } = [];
        public List<(Guid MessageId, string Content, bool IsFinal)> AgentMessages { get; } = [];

        public Task LogAsync(RunLogLevel level, string text, CancellationToken cancellationToken = default)
        {
            Logs.Add((level, text));
            return Task.CompletedTask;
        }

        public Task SendAgentMessageAsync(Guid messageId, string content, bool isFinal = false, CancellationToken cancellationToken = default)
        {
            AgentMessages.Add((messageId, content, isFinal));
            return Task.CompletedTask;
        }

        public Task RequestUserInputAsync(Guid requestId, string question, IReadOnlyList<string>? options = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ReportSessionStateAsync(string sessionBundleBase64, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
