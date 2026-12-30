using System.ComponentModel.DataAnnotations;
using ControlPlane.Api.Validation;

namespace ControlPlane.Api;

public sealed record UpsertProxyProfileRequest(
    [property: Range(1, 65535)]
    int ProxyPort,

    [property: IpAddress]
    string? ExpectedExitIp = null,

    [property: CidrNetwork]
    string? ExpectedExitCidr = null,

    bool IsEnabled = true,

    [property: StringLength(500)]
    string? Description = null);
