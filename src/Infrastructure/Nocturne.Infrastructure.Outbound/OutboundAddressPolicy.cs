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
    /// No address may be link-local. For endpoints whoever runs the server supplies or opts in to — an
    /// OIDC issuer, alert webhooks and peers — that a self-hosted deployment legitimately puts on its own
    /// LAN or Docker network, so refusing the whole private range would break ordinary setups.
    /// Link-local is where the cloud metadata endpoints live, and no such endpoint has a reason to be there.
    /// </summary>
    NotLinkLocal,

    /// <summary>
    /// <see cref="NotLinkLocal"/> for a request that carries <see cref="PrivateAddressPermit.RequestOption"/>,
    /// and <see cref="PubliclyRoutable"/> for any other. For what a site supplies: a connector base URL and
    /// a Nightscout to import from, which are on the LAN of a server with one site as a matter of course.
    /// </summary>
    PublicUnlessPermitted,
}
