using System.Net;

namespace PodRunner.Security;

internal static class IpMatchUtility
{
    public static IPAddress Normalize(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public static (bool IsValid, string? Error) ValidateExpectation(string? expectedIp, string? expectedCidr)
    {
        if (!string.IsNullOrWhiteSpace(expectedIp) && !IPAddress.TryParse(expectedIp.Trim(), out _))
        {
            return (false, $"Invalid ExpectedExitIp value: '{expectedIp}'.");
        }

        if (!string.IsNullOrWhiteSpace(expectedCidr) && !IPNetwork.TryParse(expectedCidr.Trim(), out _))
        {
            return (false, $"Invalid ExpectedExitCidr value: '{expectedCidr}'.");
        }

        return (true, null);
    }

    public static (bool IsMatch, string? Reason) Matches(
        IPAddress actualIp,
        string? expectedIp,
        string? expectedCidr)
    {
        var normalizedActual = Normalize(actualIp);

        // Fail-closed AND semantics: when both ExpectedExitIp and ExpectedExitCidr are provided,
        // the observed IP must satisfy both constraints.
        if (!string.IsNullOrWhiteSpace(expectedIp))
        {
            if (!IPAddress.TryParse(expectedIp.Trim(), out var parsedExpected))
            {
                return (false, $"Invalid ExpectedExitIp value: '{expectedIp}'.");
            }

            if (!normalizedActual.Equals(Normalize(parsedExpected)))
            {
                return (false, $"Observed exit IP '{normalizedActual}' does not match expected IP '{expectedIp}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedCidr))
        {
            if (!IPNetwork.TryParse(expectedCidr.Trim(), out var network))
            {
                return (false, $"Invalid ExpectedExitCidr value: '{expectedCidr}'.");
            }

            if (!network.Contains(normalizedActual))
            {
                return (false, $"Observed exit IP '{normalizedActual}' is not within expected CIDR '{expectedCidr}'.");
            }
        }

        return (true, null);
    }
}
