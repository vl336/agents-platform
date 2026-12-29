using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;

namespace TestSupport;

/// <summary>
/// Fluent contract-level stub for external Google/Antigravity/Egress APIs.
/// Backed by an in-process WireMock.Net server reachable via a test proxy bridge.
/// </summary>
public sealed class AgyBackendStub : IDisposable
{
    public const string OriginalHostHeader = "X-Original-Host";
    public const string ProxyMarkerHeader = "X-Proxy-Marker";

    private readonly WireMockServer _server;

    public string ProxyMarker { get; }

    public int Port => _server.Port;

    public string HostReachableUrl => $"http://127.0.0.1:{Port}";

    public string ContainerReachableUrl => $"http://host.docker.internal:{Port}";

    public AgyBackendStub(string? proxyMarker = null)
    {
        ProxyMarker = string.IsNullOrWhiteSpace(proxyMarker)
            ? $"e2e-proxy-{Guid.NewGuid():N}"
            : proxyMarker;

        _server = WireMockServer.Start(new WireMockServerSettings
        {
            Urls = ["http://0.0.0.0:0"],
            StartAdminInterface = false
        });
    }

    public AgyBackendStub Reset()
    {
        _server.Reset();
        return this;
    }

    public AgyBackendStub AllowDefaultAgyStartup()
    {
        return AllowOAuthTokenExchange()
            .AllowDefaultUserProfile()
            .AllowDefaultLicense()
            .AllowCodeAssist()
            .SilenceTelemetry();
    }

    public AgyBackendStub AllowOAuthTokenExchange(
        string accessToken = "test-access-token",
        string refreshToken = "test-refresh-token")
    {
        var body = JsonSerializer.Serialize(new
        {
            access_token = accessToken,
            refresh_token = refreshToken,
            token_type = "Bearer",
            expires_in = 3600,
            scope = "openid https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/flexible-api"
        });

        _server.Given(Request.Create()
                .WithPath("/token")
                .UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));

        return this;
    }

    public AgyBackendStub AllowDefaultUserProfile(
        string email = "test-agent@example.invalid",
        string name = "Test Agent")
    {
        var body = JsonSerializer.Serialize(new
        {
            id = "test-user-001",
            email,
            verified_email = true,
            name
        });

        _server.Given(Request.Create()
                .WithPath("/oauth2/v2/userinfo")
                .UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));

        return this;
    }

    public AgyBackendStub AllowDefaultLicense()
    {
        _server.Given(Request.Create()
                .WithPath("/v1beta:fetchLicenses")
                .UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody("{}"));

        return this;
    }

    public AgyBackendStub AllowCodeAssist()
    {
        _server.Given(Request.Create()
                .WithPath("/v1internal:loadCodeAssist")
                .UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody("{}"));

        return this;
    }

    public AgyBackendStub SilenceTelemetry()
    {
        _server.Given(Request.Create()
                .WithPath("/log")
                .UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/octet-stream")
                .WithBody(string.Empty));

        return this;
    }

    public AgyBackendStub SimulateUnauthorized(string path, string message = "Unauthorized from test stub")
    {
        var body = JsonSerializer.Serialize(new
        {
            error = new { code = 401, status = "UNAUTHENTICATED", message }
        });

        _server.Given(Request.Create()
                .WithPath(path))
            .AtPriority(1)
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.Unauthorized)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));

        return this;
    }

    public AgyBackendStub SimulateForbidden(string path, string message = "Forbidden from test stub")
    {
        var body = JsonSerializer.Serialize(new
        {
            error = new { code = 403, status = "PERMISSION_DENIED", message }
        });

        _server.Given(Request.Create()
                .WithPath(path))
            .AtPriority(1)
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.Forbidden)
                .WithHeader("Content-Type", "application/json")
                .WithBody(body));

        return this;
    }

    public AgyBackendStub SimulateQuotaExceeded(
        string path,
        int retryAfterSeconds = 120,
        string? message = null)
    {
        var text = message ?? $"Quota exceeded. Please retry after {retryAfterSeconds}s.";
        var body = JsonSerializer.Serialize(new
        {
            error = new { code = 429, status = "RESOURCE_EXHAUSTED", message = text }
        });

        _server.Given(Request.Create()
                .WithPath(path))
            .AtPriority(1)
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.TooManyRequests)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("Retry-After", retryAfterSeconds.ToString())
                .WithBody(body));

        return this;
    }

    public AgyBackendStub ServeGitRepository(string hostHeader, string urlPrefix, string bareRepoPath)
    {
        var normalizedPrefix = "/" + urlPrefix.Trim('/');
        _server.Given(Request.Create()
                .WithPath($"{normalizedPrefix}/*")
                .UsingGet()
                .WithHeader(OriginalHostHeader, hostHeader))
            .AtPriority(1)
            .RespondWith(Response.Create()
                .WithCallback(req =>
                {
                    var relative = req.Path[normalizedPrefix.Length..].TrimStart('/');
                    var rootPath = Path.GetFullPath(bareRepoPath);
                    var rootWithSeparator = rootPath.EndsWith(Path.DirectorySeparatorChar)
                        ? rootPath
                        : rootPath + Path.DirectorySeparatorChar;
                    var fullPath = Path.GetFullPath(Path.Combine(rootPath, relative.Replace('/', Path.DirectorySeparatorChar)));

                    if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
                    {
                        return new WireMock.ResponseMessage
                        {
                            StatusCode = (int)HttpStatusCode.NotFound
                        };
                    }

                    return new WireMock.ResponseMessage
                    {
                        StatusCode = (int)HttpStatusCode.OK,
                        Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>
                        {
                            ["Content-Type"] = new("application/octet-stream")
                        },
                        BodyData = new WireMock.Util.BodyData
                        {
                            DetectedBodyType = WireMock.Types.BodyType.Bytes,
                            BodyAsBytes = File.ReadAllBytes(fullPath)
                        }
                    };
                }));

        return this;
    }

    public AgyBackendStub SimulateExitIp(string ip, string path = "/egress-ip")
    {
        _server.Given(Request.Create()
                .WithPath(path)
                .UsingGet())
            .AtPriority(1)
            .RespondWith(Response.Create()
                .WithStatusCode(HttpStatusCode.OK)
                .WithHeader("Content-Type", "text/plain")
                .WithBody(ip));

        return this;
    }

    public bool HasRequest(string pathContains, string? originalHostContains = null)
    {
        return _server.LogEntries.Any(entry =>
        {
            var req = entry.RequestMessage;
            if (req is null)
            {
                return false;
            }

            if (!req.Path.Contains(pathContains, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (originalHostContains is null)
            {
                return true;
            }

            return req.Headers is not null &&
                   req.Headers.TryGetValue(OriginalHostHeader, out var values) &&
                   values.Any(v => v.Contains(originalHostContains, StringComparison.OrdinalIgnoreCase));
        });
    }

    public bool AllRequestsCameThroughProxy()
    {
        var entries = _server.LogEntries.ToList();
        if (entries.Count == 0)
        {
            return false;
        }

        return entries.All(entry =>
            entry.RequestMessage?.Headers is { } headers &&
            headers.TryGetValue(ProxyMarkerHeader, out var values) &&
            values.Any(v => string.Equals(v, ProxyMarker, StringComparison.Ordinal)));
    }

    public IReadOnlyList<string> DescribeRecordedRequests() =>
        _server.LogEntries
            .Where(e => e.RequestMessage is not null)
            .Select(e =>
            {
                var r = e.RequestMessage!;
                var origHost = r.Headers is not null && r.Headers.TryGetValue(OriginalHostHeader, out var h)
                    ? string.Join(",", h)
                    : r.Host;
                return $"{r.Method} {origHost}{r.Path}";
            })
            .ToList();

    public void Dispose()
    {
        _server.Stop();
        _server.Dispose();
    }
}
