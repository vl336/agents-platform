namespace ControlPlane.Data.Entities;

/// <summary>
/// Registry entry for a sing-box proxy profile, synchronized with sing-box inbound ports.
/// </summary>
public class ProxyProfileEntity
{
    public required string Name { get; set; }
    public int ProxyPort { get; set; }
    public string? ExpectedExitIp { get; set; }
    public string? ExpectedExitCidr { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
