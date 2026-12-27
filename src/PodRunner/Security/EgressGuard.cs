using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace PodRunner.Security;

public sealed class EgressGuard : IEgressGuard
{
    private const int MaxResponseBytes = 512;

    private readonly EgressGuardOptions _options;
    private readonly ILogger<EgressGuard> _logger;
    private readonly Func<Uri, HttpMessageHandler> _handlerFactory;

    public EgressGuard(
        EgressGuardOptions options,
        ILogger<EgressGuard> logger,
        Func<Uri, HttpMessageHandler>? handlerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _handlerFactory = handlerFactory ?? CreateDefaultProxyHandler;
    }

    public async Task<EgressGuardResult> VerifyAsync(
        Uri? proxyUri,
        Uri controlPlaneUrl,
        StartTaskCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(controlPlaneUrl);
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();

        var hasExpectation = !string.IsNullOrWhiteSpace(command.ExpectedExitIp) ||
                             !string.IsNullOrWhiteSpace(command.ExpectedExitCidr);

        if (!hasExpectation)
        {
            if (IsSkipAllowed(command.Options))
            {
                _logger.LogWarning(
                    "Egress Guard skipped for run {RunId} via explicit option '{OptionKey}=true'",
                    command.RunId,
                    EgressGuardOptions.AllowSkipOptionKey);

                try
                {
                    var env = proxyUri is not null
                        ? ProxyEnvironmentBuilder.Build(proxyUri, controlPlaneUrl)
                        : ProxyEnvironmentBuilder.BuildNoProxyOnly(controlPlaneUrl);

                    return new EgressGuardResult(
                        Succeeded: true,
                        Skipped: true,
                        ObservedExitIp: null,
                        ProxyEnvironment: env);
                }
                catch (ArgumentException ex)
                {
                    return Fail("INVALID_PROXY_CONFIG", ex.Message);
                }
            }

            return Fail(
                "EXPECTED_EXIT_NOT_CONFIGURED",
                "Fail-closed: neither ExpectedExitIp nor ExpectedExitCidr was provided by ControlPlane.");
        }

        var (expectationValid, expectationError) = IpMatchUtility.ValidateExpectation(
            command.ExpectedExitIp,
            command.ExpectedExitCidr);
        if (!expectationValid)
        {
            return Fail("INVALID_EXIT_EXPECTATION", expectationError!);
        }

        if (proxyUri is null)
        {
            return Fail("INVALID_PROXY_CONFIG", "Proxy URI is not configured for PodRunner.");
        }

        IReadOnlyDictionary<string, string> proxyEnv;
        try
        {
            proxyEnv = ProxyEnvironmentBuilder.Build(proxyUri, controlPlaneUrl);
        }
        catch (ArgumentException ex)
        {
            return Fail("INVALID_PROXY_CONFIG", ex.Message);
        }

        var checkUrls = _options.FallbackCheckUrl is not null
            ? new[] { _options.PrimaryCheckUrl, _options.FallbackCheckUrl }
            : new[] { _options.PrimaryCheckUrl };

        var deadline = DateTimeOffset.UtcNow + _options.Timeout;
        using var totalTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalTimeoutCts.CancelAfter(_options.Timeout);

        using var handler = _handlerFactory(proxyUri);
        using var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        string? lastErrorCode = null;
        string? lastErrorMessage = null;

        for (var i = 0; i < checkUrls.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero || totalTimeoutCts.IsCancellationRequested)
            {
                lastErrorCode ??= "PROXY_TIMEOUT";
                lastErrorMessage ??= $"Proxy egress check timed out after {_options.Timeout.TotalSeconds:0.#}s.";
                break;
            }

            // Split remaining budget across remaining URLs so a blackholed primary URL
            // still leaves time for the fallback URL to run.
            var remainingAttempts = checkUrls.Length - i;
            var attemptTimeout = TimeSpan.FromTicks(Math.Max(1, remaining.Ticks / remainingAttempts));

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(totalTimeoutCts.Token);
            attemptCts.CancelAfter(attemptTimeout);

            var checkUrl = checkUrls[i];
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, checkUrl);
                using var response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    lastErrorCode = "PROXY_CHECK_HTTP_ERROR";
                    lastErrorMessage = $"IP check endpoint '{checkUrl}' returned HTTP {(int)response.StatusCode}.";
                    _logger.LogWarning(
                        "Egress Guard attempt {Attempt}/{Total} failed for run {RunId}: {Error}",
                        i + 1,
                        checkUrls.Length,
                        command.RunId,
                        lastErrorMessage);
                    continue;
                }

                var (rawBody, exceededLimit) = await ReadBoundedBodyAsync(response.Content, MaxResponseBytes, attemptCts.Token)
                    .ConfigureAwait(false);
                if (exceededLimit || !IPAddress.TryParse(rawBody.Trim(), out var parsedIp))
                {
                    lastErrorCode = "INVALID_CHECK_RESPONSE";
                    lastErrorMessage = exceededLimit
                        ? $"IP check endpoint '{checkUrl}' exceeded maximum response size ({MaxResponseBytes} bytes)."
                        : $"IP check endpoint '{checkUrl}' returned a non-IP response.";
                    _logger.LogWarning(
                        "Egress Guard attempt {Attempt}/{Total} returned invalid response for run {RunId}: {Error}",
                        i + 1,
                        checkUrls.Length,
                        command.RunId,
                        lastErrorMessage);
                    continue;
                }

                var normalizedIp = IpMatchUtility.Normalize(parsedIp);
                var (isMatch, mismatchReason) = IpMatchUtility.Matches(
                    normalizedIp,
                    command.ExpectedExitIp,
                    command.ExpectedExitCidr);

                if (!isMatch)
                {
                    return new EgressGuardResult(
                        Succeeded: false,
                        Skipped: false,
                        ObservedExitIp: normalizedIp,
                        ProxyEnvironment: new Dictionary<string, string>(),
                        ErrorCode: "EXIT_IP_MISMATCH",
                        ErrorMessage: mismatchReason);
                }

                _logger.LogInformation(
                    "Egress Guard succeeded for run {RunId} (profile={Profile}, exitIp={ExitIp})",
                    command.RunId,
                    command.ProxyProfile,
                    normalizedIp);

                return new EgressGuardResult(
                    Succeeded: true,
                    Skipped: false,
                    ObservedExitIp: normalizedIp,
                    ProxyEnvironment: proxyEnv);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastErrorCode = "PROXY_TIMEOUT";
                lastErrorMessage = $"Proxy egress check timed out on '{checkUrl}'.";
                _logger.LogWarning(
                    "Egress Guard attempt {Attempt}/{Total} timed out for run {RunId} on {CheckUrl}",
                    i + 1,
                    checkUrls.Length,
                    command.RunId,
                    checkUrl);
                // Continue to fallback URL if total timeout budget remains.
            }
            catch (Exception ex)
            {
                lastErrorCode = "PROXY_UNAVAILABLE";
                lastErrorMessage = $"Proxy request to '{checkUrl}' failed: {SanitizeMessage(ex.Message, proxyUri)}";
                _logger.LogWarning(
                    "Egress Guard attempt {Attempt}/{Total} failed for run {RunId}: {Error}",
                    i + 1,
                    checkUrls.Length,
                    command.RunId,
                    lastErrorMessage);
            }
        }

        return Fail(
            lastErrorCode ?? "PROXY_UNAVAILABLE",
            lastErrorMessage ?? "Proxy egress check failed.");
    }

    internal static HttpMessageHandler CreateDefaultProxyHandler(Uri proxyUri)
    {
        var (sanitizedUri, credentials) = SplitProxyCredentials(proxyUri);
        var proxy = new WebProxy(sanitizedUri)
        {
            BypassProxyOnLocal = false,
            Credentials = credentials
        };

        return new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = proxy,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
    }

    internal static (Uri SanitizedUri, ICredentials? Credentials) SplitProxyCredentials(Uri proxyUri)
    {
        if (string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            return (proxyUri, null);
        }

        var parts = proxyUri.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(parts[0]);
        var pass = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;

        var builder = new UriBuilder(proxyUri)
        {
            UserName = string.Empty,
            Password = string.Empty
        };

        return (builder.Uri, new NetworkCredential(user, pass));
    }

    private static async Task<(string Body, bool ExceededLimit)> ReadBoundedBodyAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[maxBytes + 1];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead > maxBytes)
        {
            return (string.Empty, true);
        }

        return (Encoding.UTF8.GetString(buffer, 0, totalRead), false);
    }

    private static string SanitizeMessage(string message, Uri proxyUri)
    {
        if (string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            return message;
        }

        var sanitized = message.Replace(proxyUri.UserInfo, "***", StringComparison.Ordinal);
        var parts = proxyUri.UserInfo.Split(':', 2);
        if (parts.Length > 1 && !string.IsNullOrEmpty(parts[1]))
        {
            var unescapedPass = Uri.UnescapeDataString(parts[1]);
            if (!string.IsNullOrEmpty(unescapedPass))
            {
                sanitized = sanitized.Replace(unescapedPass, "***", StringComparison.Ordinal);
            }
        }

        return sanitized;
    }

    private static bool IsSkipAllowed(IReadOnlyDictionary<string, string>? options) =>
        options is not null &&
        options.TryGetValue(EgressGuardOptions.AllowSkipOptionKey, out var value) &&
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static EgressGuardResult Fail(string errorCode, string errorMessage) =>
        new(
            Succeeded: false,
            Skipped: false,
            ObservedExitIp: null,
            ProxyEnvironment: new Dictionary<string, string>(),
            ErrorCode: errorCode,
            ErrorMessage: errorMessage);
}
