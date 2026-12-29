namespace TestSupport;

/// <summary>
/// Readable contract-level assertions verifying that traffic was routed through the test proxy
/// rather than bypassing it directly to the internet or host.
/// </summary>
public static class ProxyRouteAssert
{
    public static void AllRequestsCameThroughProxy(AgyBackendStub backend)
    {
        ArgumentNullException.ThrowIfNull(backend);

        if (!backend.AllRequestsCameThroughProxy())
        {
            var seen = string.Join(Environment.NewLine, backend.DescribeRecordedRequests());
            throw new InvalidOperationException(
                $"Expected all requests to carry proxy marker '{backend.ProxyMarker}', " +
                $"but saw direct or empty traffic.\nRecorded requests:\n{seen}");
        }
    }

    public static void SawRequestTo(AgyBackendStub backend, string pathContains, string? hostContains = null)
    {
        ArgumentNullException.ThrowIfNull(backend);

        if (!backend.HasRequest(pathContains, hostContains))
        {
            var seen = string.Join(Environment.NewLine, backend.DescribeRecordedRequests());
            throw new InvalidOperationException(
                $"Expected request matching host='{hostContains ?? "*"}', path='{pathContains}'.\n" +
                $"Recorded requests:\n{seen}");
        }
    }

    public static void ProxyLogContainsClient(string proxyLogs, string expectedClientPrefixOrIp)
    {
        if (string.IsNullOrWhiteSpace(proxyLogs) ||
            !proxyLogs.Contains($"client={expectedClientPrefixOrIp}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Expected proxy logs to contain client '{expectedClientPrefixOrIp}'.\nLogs:\n{proxyLogs}");
        }
    }
}
