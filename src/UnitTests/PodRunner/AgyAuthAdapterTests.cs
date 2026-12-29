using Microsoft.Extensions.Logging.Abstractions;
using PodRunner.Harness;
using Shared.Protocol;

namespace UnitTests.PodRunner;

public sealed class AgyAuthAdapterTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"agy-auth-adapter-tests-{Guid.NewGuid():N}");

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
    public async Task EnsureAuthenticatedAsync_InteractiveLogin_SendsUrl_SubmitsCode_AndReusesLocalHomeSession()
    {
        var fakeAgy = CreateFakeAgyExecutable();
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws")).FullName;
        var home1 = Path.Combine(_tempRoot, "home-1");

        var authHandler = new StubAuthHandler("VALID-CODE-42");
        var eventSink = new RecordingEventSink();

        var adapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions { Executable = fakeAgy });

        // Run 1: No session in home1 -> interactive login URL -> code succeeds.
        var result1 = await adapter.EnsureAuthenticatedAsync(new AgyAuthContext(
            WorkspaceDirectory: workspace,
            HomeDirectory: home1,
            ProxyEnvironment: new Dictionary<string, string>(),
            AuthHandler: authHandler,
            Events: eventSink));

        Assert.True(result1.Succeeded, result1.ErrorMessage);
        Assert.False(result1.ReusedExistingSession);
        Assert.Single(authHandler.Requests);
        Assert.StartsWith("https://accounts.google.com/o/oauth2/auth", authHandler.Requests[0].AuthUrl, StringComparison.Ordinal);

        // Run 2: Same HOME already has a valid agy session -> reuses session WITHOUT interactive login.
        var authHandler2 = new StubAuthHandler("SHOULD-NOT-BE-CALLED");
        var eventSink2 = new RecordingEventSink();

        var result2 = await adapter.EnsureAuthenticatedAsync(new AgyAuthContext(
            WorkspaceDirectory: workspace,
            HomeDirectory: home1,
            ProxyEnvironment: new Dictionary<string, string>(),
            AuthHandler: authHandler2,
            Events: eventSink2));

        Assert.True(result2.Succeeded, result2.ErrorMessage);
        Assert.True(result2.ReusedExistingSession);
        Assert.Empty(authHandler2.Requests);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_WrongInteractiveAuthCode_ReturnsNeedsReauthWithZeroRetries()
    {
        var fakeAgy = CreateFakeAgyExecutable();
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-bad-code")).FullName;
        var home = Path.Combine(_tempRoot, "home-bad-code");

        var authHandler = new StubAuthHandler("WRONG-CODE");
        var eventSink = new RecordingEventSink();
        var adapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions { Executable = fakeAgy });

        var result = await adapter.EnsureAuthenticatedAsync(new AgyAuthContext(
            WorkspaceDirectory: workspace,
            HomeDirectory: home,
            ProxyEnvironment: new Dictionary<string, string>(),
            AuthHandler: authHandler,
            Events: eventSink));

        Assert.False(result.Succeeded);
        Assert.Equal(ProtocolErrorCodes.NeedsReauth, result.ErrorCode);
        Assert.Single(authHandler.Requests);
    }

    [Theory]
    [InlineData("HTTP 401 Unauthorized: invalid_grant", AgyErrorKind.NeedsReauth)]
    [InlineData("Error 403 Forbidden: access_denied", AgyErrorKind.NeedsReauth)]
    [InlineData("Error: not signed in; run 'agy login' to sign in", AgyErrorKind.NeedsReauth)]
    [InlineData("429 RESOURCE_EXHAUSTED: quota exceeded", AgyErrorKind.QuotaExceeded)]
    [InlineData("some other error", AgyErrorKind.Unknown)]
    public void AgyAuthErrorClassifier_ClassifiesKnownErrors(string output, AgyErrorKind expected)
    {
        Assert.Equal(expected, AgyAuthErrorClassifier.Classify(output));
    }

    [Fact]
    public void AgyAuthErrorClassifier_SanitizeErrorMessage_RedactsQuerySecrets()
    {
        var sanitized = AgyAuthErrorClassifier.SanitizeErrorMessage(
            "OAuth failed at https://accounts.google.com/callback?code=SECRET_CODE_123&token=ABC Bearer MY_JWT_TOKEN {\"refresh_token\":\"RT_SECRET\"}",
            "fallback");

        Assert.DoesNotContain("SECRET_CODE_123", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("token=ABC", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("MY_JWT_TOKEN", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("RT_SECRET", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_LoginPromptTimeout_DoesNotHangAndReturnsNeedsReauth()
    {
        var hangingAgy = CreateHangingAgyExecutable();
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-timeout")).FullName;
        var home = Path.Combine(_tempRoot, "home-timeout");

        var authHandler = new StubAuthHandler("SHOULD-NOT-BE-CALLED");
        var eventSink = new RecordingEventSink();
        var adapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions
            {
                Executable = hangingAgy,
                LoginPromptTimeout = TimeSpan.FromMilliseconds(350)
            });

        using var guardCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await adapter.EnsureAuthenticatedAsync(
            new AgyAuthContext(
                WorkspaceDirectory: workspace,
                HomeDirectory: home,
                ProxyEnvironment: new Dictionary<string, string>(),
                AuthHandler: authHandler,
                Events: eventSink),
            guardCts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal(ProtocolErrorCodes.NeedsReauth, result.ErrorCode);
        Assert.Contains("Timed out", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(authHandler.Requests);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_StatusTimeout_ReturnsAuthStatusTimeoutWithoutInteractiveLogin()
    {
        var slowStatusAgy = CreateCustomStatusAgyExecutable(
            windowsStatusBody: "ping -n 30 127.0.0.1 >nul\r\nexit /b 1",
            unixStatusBody: "sleep 30\nexit 1");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-status-timeout")).FullName;
        var home = Path.Combine(_tempRoot, "home-status-timeout");

        var authHandler = new StubAuthHandler("SHOULD-NOT-BE-CALLED");
        var eventSink = new RecordingEventSink();
        var adapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions
            {
                Executable = slowStatusAgy,
                StatusTimeout = TimeSpan.FromMilliseconds(350)
            });

        using var guardCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await adapter.EnsureAuthenticatedAsync(
            new AgyAuthContext(
                WorkspaceDirectory: workspace,
                HomeDirectory: home,
                ProxyEnvironment: new Dictionary<string, string>(),
                AuthHandler: authHandler,
                Events: eventSink),
            guardCts.Token);

        Assert.False(result.Succeeded);
        Assert.Equal("AUTH_STATUS_TIMEOUT", result.ErrorCode);
        Assert.Empty(authHandler.Requests);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_StatusQuotaExceeded_ReturnsQuotaExceededWithoutInteractiveLogin()
    {
        var quotaStatusAgy = CreateCustomStatusAgyExecutable(
            windowsStatusBody: "echo Error 429 RESOURCE_EXHAUSTED quota exceeded 1>&2\r\nexit /b 1",
            unixStatusBody: "echo \"Error 429 RESOURCE_EXHAUSTED quota exceeded\" >&2\nexit 1");
        var workspace = Directory.CreateDirectory(Path.Combine(_tempRoot, "ws-status-quota")).FullName;
        var home = Path.Combine(_tempRoot, "home-status-quota");

        var authHandler = new StubAuthHandler("SHOULD-NOT-BE-CALLED");
        var eventSink = new RecordingEventSink();
        var adapter = new AgyAuthAdapter(
            NullLogger<AgyAuthAdapter>.Instance,
            new AgyAuthOptions { Executable = quotaStatusAgy });

        var result = await adapter.EnsureAuthenticatedAsync(
            new AgyAuthContext(
                WorkspaceDirectory: workspace,
                HomeDirectory: home,
                ProxyEnvironment: new Dictionary<string, string>(),
                AuthHandler: authHandler,
                Events: eventSink));

        Assert.False(result.Succeeded);
        Assert.Equal(ProtocolErrorCodes.QuotaExceeded, result.ErrorCode);
        Assert.Empty(authHandler.Requests);
    }

    private string CreateCustomStatusAgyExecutable(string windowsStatusBody, string unixStatusBody)
    {
        Directory.CreateDirectory(_tempRoot);
        var id = Guid.NewGuid().ToString("N");

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(_tempRoot, $"custom-status-{id}.cmd");
            File.WriteAllText(
                scriptPath,
                $"@echo off\r\nif \"%~1\"==\"login\" if \"%~2\"==\"--status\" (\r\n{windowsStatusBody}\r\n)\r\necho UNEXPECTED_LOGIN 1>&2\r\nexit /b 2\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, $"custom-status-{id}.sh");
            File.WriteAllText(
                scriptPath,
                $"#!/usr/bin/env sh\nset -eu\nif [ \"${{1:-}}\" = \"login\" ] && [ \"${{2:-}}\" = \"--status\" ]; then\n{unixStatusBody}\nfi\necho \"UNEXPECTED_LOGIN\" >&2\nexit 2\n");
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            return scriptPath;
        }
    }

    private string CreateHangingAgyExecutable()
    {
        Directory.CreateDirectory(_tempRoot);

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(_tempRoot, "hang-agy.cmd");
            var lines = new[]
            {
                "@echo off",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--status\" exit /b 1",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--no-browser\" (",
                "  echo Waiting silently without URL...",
                "  ping -n 30 127.0.0.1 >nul",
                "  exit /b 0",
                ")",
                "exit /b 2"
            };
            File.WriteAllText(scriptPath, string.Join("\r\n", lines) + "\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, "hang-agy.sh");
            const string sh = """
                #!/usr/bin/env sh
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--status" ]; then exit 1; fi
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--no-browser" ]; then
                  echo "Waiting silently without URL..."
                  sleep 30
                  exit 0
                fi
                exit 2
                """;
            File.WriteAllText(scriptPath, sh.Replace("\r\n", "\n"));
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return scriptPath;
        }
    }

    private string CreateFakeAgyExecutable()
    {
        Directory.CreateDirectory(_tempRoot);

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(_tempRoot, "fake-agy.cmd");
            var lines = new[]
            {
                "@echo off",
                "setlocal enabledelayedexpansion",
                "if not \"%RUNNER_AUTH_TOKEN%\"==\"\" (",
                "  echo SECURITY_LEAK: RUNNER_AUTH_TOKEN present 1>&2",
                "  exit /b 99",
                ")",
                "set \"SESSION_FILE=%HOME%\\.gemini\\antigravity-cli\\session.txt\"",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--status\" goto :status",
                "if \"%~1\"==\"login\" if \"%~2\"==\"--no-browser\" goto :login",
                "echo Unsupported args 1>&2",
                "exit /b 2",
                ":status",
                "if not exist \"%SESSION_FILE%\" (",
                "  echo Error: not signed in 1>&2",
                "  exit /b 1",
                ")",
                "set /p STATE=<\"%SESSION_FILE%\"",
                "if \"%STATE%\"==\"VALID\" (",
                "  echo Signed in as test@example.com",
                "  exit /b 0",
                ")",
                "echo Error 401 invalid_grant: token has been expired or revoked 1>&2",
                "exit /b 1",
                ":login",
                "echo Open this URL in a browser to sign in with Google:",
                "echo.",
                "echo   https://accounts.google.com/o/oauth2/auth?client_id=test^&response_type=code",
                "echo.",
                "echo Paste the authorization code and press Enter:",
                "set /p AUTHCODE=",
                "if \"%AUTHCODE%\"==\"VALID-CODE-42\" (",
                "  if not exist \"%HOME%\\.gemini\\antigravity-cli\" mkdir \"%HOME%\\.gemini\\antigravity-cli\"",
                "  echo VALID>\"%SESSION_FILE%\"",
                "  echo Signed in successfully.",
                "  exit /b 0",
                ")",
                "echo Error 403 access_denied: invalid authorization code 1>&2",
                "exit /b 1"
            };
            File.WriteAllText(scriptPath, string.Join("\r\n", lines) + "\r\n");
            return scriptPath;
        }
        else
        {
            var scriptPath = Path.Combine(_tempRoot, "fake-agy.sh");
            const string sh = """
                #!/usr/bin/env sh
                set -eu
                if [ -n "${RUNNER_AUTH_TOKEN:-}" ]; then
                  echo "SECURITY_LEAK: forbidden env var present" >&2
                  exit 99
                fi
                SESSION_FILE="$HOME/.gemini/antigravity-cli/session.txt"
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--status" ]; then
                  if [ ! -f "$SESSION_FILE" ]; then
                    echo "Error: not signed in; run 'agy login' to sign in" >&2
                    exit 1
                  fi
                  STATE="$(cat "$SESSION_FILE")"
                  if [ "$STATE" = "VALID" ]; then
                    echo "Signed in as test@example.com"
                    exit 0
                  fi
                  echo "Error 401 invalid_grant: token has been expired or revoked" >&2
                  exit 1
                fi
                if [ "${1:-}" = "login" ] && [ "${2:-}" = "--no-browser" ]; then
                  echo "Open this URL in a browser to sign in with Google:"
                  echo ""
                  echo "  https://accounts.google.com/o/oauth2/auth?client_id=test&response_type=code"
                  echo ""
                  echo "Paste the authorization code and press Enter:"
                  IFS= read -r AUTHCODE
                  if [ "$AUTHCODE" = "VALID-CODE-42" ]; then
                    mkdir -p "$HOME/.gemini/antigravity-cli"
                    printf "VALID" > "$SESSION_FILE"
                    echo "Signed in successfully."
                    exit 0
                  fi
                  echo "Error 403 access_denied: invalid authorization code" >&2
                  exit 1
                fi
                echo "Unsupported args" >&2
                exit 2
                """;
            File.WriteAllText(scriptPath, sh.Replace("\r\n", "\n"));
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return scriptPath;
        }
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
        public List<string> ReportedSessions { get; } = [];

        public Task LogAsync(RunLogLevel level, string text, CancellationToken cancellationToken = default)
        {
            Logs.Add((level, text));
            return Task.CompletedTask;
        }

        public Task SendAgentMessageAsync(Guid messageId, string content, bool isFinal = false, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task RequestUserInputAsync(Guid requestId, string question, IReadOnlyList<string>? options = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
