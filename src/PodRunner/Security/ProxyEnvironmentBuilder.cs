namespace PodRunner.Security;

/// <summary>
/// Builds and validates HTTP_PROXY / HTTPS_PROXY / ALL_PROXY / NO_PROXY environment variables
/// for child processes (git, gh, agent harness), ensuring ControlPlane and cluster-local
/// traffic always bypass the proxy.
/// </summary>
public static class ProxyEnvironmentBuilder
{
    private static readonly HashSet<string> SupportedSchemes = new(
        ["http", "https", "socks5", "socks5h"],
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> Build(
        Uri proxyUri,
        Uri controlPlaneUrl,
        IEnumerable<string>? additionalNoProxyEntries = null)
    {
        ValidateProxyUri(proxyUri);
        ValidateControlPlaneUri(controlPlaneUrl);

        var proxyValue = FormatProxyUri(proxyUri);
        var noProxyValue = BuildNoProxy(controlPlaneUrl, additionalNoProxyEntries);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HTTP_PROXY"] = proxyValue,
            ["HTTPS_PROXY"] = proxyValue,
            ["ALL_PROXY"] = proxyValue,
            ["NO_PROXY"] = noProxyValue,
            ["http_proxy"] = proxyValue,
            ["https_proxy"] = proxyValue,
            ["all_proxy"] = proxyValue,
            ["no_proxy"] = noProxyValue
        };
    }

    public static IReadOnlyDictionary<string, string> BuildNoProxyOnly(
        Uri controlPlaneUrl,
        IEnumerable<string>? additionalNoProxyEntries = null)
    {
        ValidateControlPlaneUri(controlPlaneUrl);
        var noProxyValue = BuildNoProxy(controlPlaneUrl, additionalNoProxyEntries);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["NO_PROXY"] = noProxyValue,
            ["no_proxy"] = noProxyValue
        };
    }

    public static void ValidateProxyUri(Uri proxyUri)
    {
        ArgumentNullException.ThrowIfNull(proxyUri);

        if (!proxyUri.IsAbsoluteUri)
        {
            throw new ArgumentException("Proxy URI must be absolute.", nameof(proxyUri));
        }

        if (!SupportedSchemes.Contains(proxyUri.Scheme))
        {
            throw new ArgumentException(
                $"Unsupported proxy scheme '{proxyUri.Scheme}'. Supported schemes: http, https, socks5, socks5h.",
                nameof(proxyUri));
        }

        if (string.IsNullOrWhiteSpace(proxyUri.Host))
        {
            throw new ArgumentException("Proxy URI must specify a host.", nameof(proxyUri));
        }

        if (proxyUri.Port <= 0 || proxyUri.Port > 65535)
        {
            throw new ArgumentException("Proxy URI must specify a valid port.", nameof(proxyUri));
        }
    }

    private static void ValidateControlPlaneUri(Uri controlPlaneUrl)
    {
        ArgumentNullException.ThrowIfNull(controlPlaneUrl);
        if (!controlPlaneUrl.IsAbsoluteUri || string.IsNullOrWhiteSpace(controlPlaneUrl.Host))
        {
            throw new ArgumentException("ControlPlaneUrl must be an absolute URI with a host.", nameof(controlPlaneUrl));
        }
    }

    private static string FormatProxyUri(Uri proxyUri)
    {
        var userInfo = string.IsNullOrEmpty(proxyUri.UserInfo) ? string.Empty : $"{proxyUri.UserInfo}@";
        var host = proxyUri.HostNameType == UriHostNameType.IPv6
            ? $"[{proxyUri.IdnHost}]"
            : proxyUri.IdnHost;
        return $"{proxyUri.Scheme.ToLowerInvariant()}://{userInfo}{host}:{proxyUri.Port}";
    }

    private static string BuildNoProxy(Uri controlPlaneUrl, IEnumerable<string>? additionalEntries)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            if (seen.Add(trimmed))
            {
                entries.Add(trimmed);
            }
        }

        Add("localhost");
        Add("127.0.0.1");
        Add("::1");
        Add(".cluster.local");
        Add(".svc");
        Add(controlPlaneUrl.Host);

        if (additionalEntries is not null)
        {
            foreach (var entry in additionalEntries)
            {
                Add(entry);
            }
        }

        return string.Join(',', entries);
    }
}
