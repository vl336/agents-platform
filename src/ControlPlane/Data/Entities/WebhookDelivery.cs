namespace ControlPlane.Data.Entities;

/// <summary>
/// Records processed inbound webhook delivery IDs (e.g. GitHub <c>X-GitHub-Delivery</c>)
/// to enforce atomic idempotency against duplicate webhook deliveries.
/// </summary>
public class WebhookDelivery
{
    public required string DeliveryId { get; set; }
    public required string Provider { get; set; }
    public required string EventType { get; set; }
    public string? Repository { get; set; }
    public Guid? TaskId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
}
