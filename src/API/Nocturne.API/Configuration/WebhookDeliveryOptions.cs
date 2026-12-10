using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Configuration;

/// <summary>
/// Deployment-wide destination rules for alert webhooks. Bound to the <c>WebhookDelivery</c>
/// configuration section.
/// </summary>
public sealed class WebhookDeliveryOptions
{
    public const string SectionName = "WebhookDelivery";

    /// <summary>
    /// Whether alert webhooks may reach private and loopback addresses. Defaults to <c>false</c>,
    /// requiring publicly routable destinations. Enable this only if everyone who can configure
    /// webhook URLs is trusted to reach internal services.
    /// </summary>
    public bool AllowPrivateDestinations { get; set; } = false;

    internal OutboundAddressPolicy AddressPolicy => AllowPrivateDestinations
        ? OutboundAddressPolicy.NotLinkLocal
        : OutboundAddressPolicy.PubliclyRoutable;
}
