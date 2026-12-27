using Shared.Protocol;

namespace ControlPlane.Data.Entities;

public enum HarnessAccountStatus
{
    Active = 0,
    NeedsReauth = 1,
    Cooldown = 2,
    Disabled = 3
}

/// <summary>
/// Tracks authentication/quota state of a reusable harness account profile
/// (used for NeedsReauth / Cooldown gating and encrypted session storage in Stage 4).
/// </summary>
public class HarnessAccountProfile
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public HarnessType HarnessType { get; set; }
    public HarnessAccountStatus Status { get; set; } = HarnessAccountStatus.Active;
    public DateTimeOffset? CooldownUntil { get; set; }
    public string? SessionStateEncrypted { get; set; }
    public string? StatusReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
