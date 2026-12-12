namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The body the API posts to the web app's chat dispatch route for one chat delivery.
/// </summary>
public record ChatAlertDispatch
{
    /// <summary>The <c>alert_deliveries</c> row the bot records the outcome on.</summary>
    public required Guid DeliveryId { get; init; }

    public required ChannelType ChannelType { get; init; }

    /// <summary>The platform's id of the user or channel the alert is posted to.</summary>
    public required string Destination { get; init; }

    /// <summary>
    /// The slug of the tenant the alert belongs to. The route resolves the tenant from it and not
    /// from a forwarded host header, which the edge does not sanitise.
    /// </summary>
    public required string TenantSlug { get; init; }

    public required AlertPayload Payload { get; init; }
}
