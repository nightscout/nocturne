namespace Nocturne.Infrastructure.Outbound;

/// <summary>
/// The address rules an outbound destination is held to.
/// </summary>
public enum OutboundAddressPolicy
{
    /// <summary>
    /// Every address must be publicly routable. The default for alert webhooks so users on a shared
    /// deployment cannot reach the operator's private network.
    /// </summary>
    PubliclyRoutable,

    /// <summary>
    /// No address may be link-local. For member-supplied endpoints — a connector base URL, a
    /// Nightscout to migrate from, an OIDC issuer, and alert webhooks (when the operator opts in) —
    /// that a self-hosted deployment legitimately puts on its own LAN or Docker network, so
    /// refusing the whole private range would break ordinary setups. Link-local is where the cloud
    /// metadata endpoints live, and nothing a member supplies has a reason to be there.
    /// </summary>
    NotLinkLocal,
}
