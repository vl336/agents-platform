using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shared.Protocol;

namespace ControlPlane.Integrations.GoogleWorkspace;

public interface IGoogleWorkspaceTokenService
{
    bool IsConfigured { get; }

    /// <summary>
    /// Refreshes (or returns cached) short-lived Google OAuth2 access token and builds a
    /// serialized <see cref="GoogleWorkspacePodConfig"/> JSON payload for injection into a sandbox Pod.
    /// ClientSecret and RefreshToken never leave ControlPlane.
    /// </summary>
    Task<string?> BuildPodConfigJsonAsync(CancellationToken cancellationToken = default);
}

public sealed class GoogleWorkspaceTokenService(
    IHttpClientFactory httpClientFactory,
    IOptions<GoogleWorkspaceOptions> optionsAccessor,
    ILogger<GoogleWorkspaceTokenService> logger,
    TimeProvider? timeProvider = null) : IGoogleWorkspaceTokenService, IDisposable
{
    public const string HttpClientName = "GoogleWorkspaceOAuth";
    private static readonly TimeSpan RefreshSafetyMargin = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private string? _cachedAccessToken;
    private DateTimeOffset _cachedExpiresAt = DateTimeOffset.MinValue;
    private string? _cachedCredentialFingerprint;

    public bool IsConfigured => optionsAccessor.Value.IsConfigured();

    public async Task<string?> BuildPodConfigJsonAsync(CancellationToken cancellationToken = default)
    {
        var options = optionsAccessor.Value;
        var clientId = options.ResolveClientId();
        var clientSecret = options.ResolveClientSecret();
        var refreshToken = options.ResolveRefreshToken();

        if (string.IsNullOrWhiteSpace(clientId) ||
            string.IsNullOrWhiteSpace(clientSecret) ||
            string.IsNullOrWhiteSpace(refreshToken))
        {
            return null;
        }

        var (accessToken, expiresAt) = await GetOrRefreshAccessTokenAsync(
            options.TokenEndpoint,
            clientId,
            clientSecret,
            refreshToken,
            cancellationToken).ConfigureAwait(false);

        var podConfig = new GoogleWorkspacePodConfig(
            AccessToken: accessToken,
            ExpiresAt: expiresAt,
            DocsApiBaseUrl: options.DocsApiBaseUrl.Trim().TrimEnd('/'),
            DriveApiBaseUrl: options.DriveApiBaseUrl.Trim().TrimEnd('/'),
            McpServerCommand: string.IsNullOrWhiteSpace(options.McpServerCommand) ? null : options.McpServerCommand.Trim(),
            McpServerArgs: options.McpServerArgs is { Count: > 0 } ? options.McpServerArgs : null);

        return JsonSerializer.Serialize(podConfig, JsonOptions);
    }

    private async Task<(string AccessToken, DateTimeOffset ExpiresAt)> GetOrRefreshAccessTokenAsync(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken cancellationToken)
    {
        var fingerprint = ComputeCredentialFingerprint(tokenEndpoint, clientId, clientSecret, refreshToken);
        var now = _timeProvider.GetUtcNow();
        if (!string.IsNullOrEmpty(_cachedAccessToken) &&
            string.Equals(_cachedCredentialFingerprint, fingerprint, StringComparison.Ordinal) &&
            _cachedExpiresAt > now + RefreshSafetyMargin)
        {
            return (_cachedAccessToken, _cachedExpiresAt);
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _timeProvider.GetUtcNow();
            if (!string.IsNullOrEmpty(_cachedAccessToken) &&
                string.Equals(_cachedCredentialFingerprint, fingerprint, StringComparison.Ordinal) &&
                _cachedExpiresAt > now + RefreshSafetyMargin)
            {
                return (_cachedAccessToken, _cachedExpiresAt);
            }

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["refresh_token"] = refreshToken
            });

            using var response = await client.PostAsync(tokenEndpoint, content, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var oauthErrorCode = TryExtractOAuthErrorCode(body);
                logger.LogError(
                    "Google OAuth token refresh failed with HTTP {StatusCode} (error={OAuthError}).",
                    (int)response.StatusCode,
                    oauthErrorCode ?? "unknown");
                var suffix = oauthErrorCode is not null ? $" ({oauthErrorCode})" : string.Empty;
                throw new InvalidOperationException(
                    $"Google Workspace OAuth token refresh failed with HTTP {(int)response.StatusCode}{suffix}.");
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var accessToken = root.TryGetProperty("access_token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
                ? tokenProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new InvalidOperationException("Google OAuth token response did not contain access_token.");
            }

            var expiresInSeconds = root.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out var secs) && secs > 0
                ? secs
                : 3600;

            var expiresAt = now.AddSeconds(expiresInSeconds);
            _cachedAccessToken = accessToken;
            _cachedExpiresAt = expiresAt;
            _cachedCredentialFingerprint = fingerprint;

            logger.LogInformation(
                "Refreshed Google Workspace OAuth access token (expires at {ExpiresAt:O}).",
                expiresAt);

            return (accessToken, expiresAt);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void Dispose() => _refreshGate.Dispose();

    private static string ComputeCredentialFingerprint(
        string tokenEndpoint,
        string clientId,
        string clientSecret,
        string refreshToken)
    {
        var input = $"{tokenEndpoint}\0{clientId}\0{clientSecret}\0{refreshToken}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    }

    private static string? TryExtractOAuthErrorCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var errProp) &&
                errProp.ValueKind == JsonValueKind.String)
            {
                var err = errProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(err) && err.Length <= 64 &&
                    err.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                {
                    return err;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore non-JSON error payloads.
        }

        return null;
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var opts = new JsonSerializerOptions();
        ProtocolJson.Configure(opts);
        return opts;
    }
}
