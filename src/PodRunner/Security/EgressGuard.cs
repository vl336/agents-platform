using System.Net;
using Microsoft.Extensions.Logging;
using Shared.Protocol;

namespace PodRunner.Security;

public sealed class EgressGuard : IEgressGuard
{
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

                var env = proxyUri is not null
                    ? ProxyEnvironmentBuilder.Build(proxyUri, controlPlaneUrl)
                    : ProxyEnvironmentBuilder.BuildNoProxyOnly(controlPlaneUrl);

                return new EgressGuardResult(
                    Succeeded: true,
                    Skipped: true,
                    ObservedExitIp: null,
                    ProxyEnvironment: env);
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

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        var checkUrls = _options.FallbackCheckUrl is not null
            ? new[] { _options.PrimaryCheckUrl, _options.FallbackCheckUrl }
            : new[] { _options.PrimaryCheckUrl };

        using var handler = _handlerFactory(proxyUri);
        using var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        string? lastErrorCode = null;
        string? lastErrorMessage = null;

        for (var i = 0; i < checkUrls.Length; i++)
        {
            var checkUrl = checkUrls[i];
            if (timeoutCts.IsCancellationRequested)
            {
                break;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, checkUrl);
                using var response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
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

                var rawBody = (await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false)).Trim();
                if (!IPAddress.TryParse(rawBody, out var parsedIp))
                {
                    lastErrorCode = "INVALID_CHECK_RESPONSE";
                    lastErrorMessage = $"IP check endpoint '{checkUrl}' returned a non-IP response.";
                    _logger.LogWarning(
                        "Egress Guard attempt {Attempt}/{Total} returned invalid IP for run {RunId}",
                        i + 1,
                        checkUrls.Length,
                        command.RunId);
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
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastErrorCode = "PROXY_TIMEOUT";
                lastErrorMessage = $"Proxy egress check timed out after {_options.Timeout.TotalSeconds:0.#}s.";
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErrorCode = "PROXY_UNAVAILABLE";
                lastErrorMessage = $"Proxy request to '{checkUrl}' failed: {ex.Message}";
                _logger.LogWarning(
                    ex,
                    "Egress Guard attempt {Attempt}/{Total} failed for run {RunId}",
                    i + 1,
                    checkUrls.Length,
                    command.RunId);
            }
        }

        if (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested && lastErrorCode is null)
        {
            lastErrorCode = "PROXY_TIMEOUT";
            lastErrorMessage = $"Proxy egress check timed out after {_options.Timeout.TotalSeconds:0.#}s.";
        }

        return Fail(
            lastErrorCode ?? "PROXY_UNAVAILABLE",
            lastErrorMessage ?? "Proxy egress check failed.");
    }

    private static HttpMessageHandler CreateDefaultProxyHandler(Uri proxyUri) =>
        new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUri) { BypassProxyOnLocal = false },
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };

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
