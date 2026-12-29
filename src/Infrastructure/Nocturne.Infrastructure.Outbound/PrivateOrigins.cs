namespace Nocturne.Infrastructure.Outbound;

/// <summary>
/// Picks, from the origins somebody who runs the server names, those a <see cref="PrivateAddressPermit"/> is
/// for: the ones on a private network at that moment, so not one whose name does not answer. One that is public then needs no permit, and gets none
/// for a private address its name may answer with later, which whoever holds the name would choose.
/// </summary>
public sealed class PrivateOrigins(OutboundDestination.AddressResolver resolver)
{
    /// <param name="origins">The origins named, each a scheme, host and port.</param>
    /// <param name="ct">Cancels the lookups.</param>
    public async Task<IReadOnlyList<string>> AmongAsync(
        IEnumerable<string> origins, CancellationToken ct)
    {
        List<string> found = [];
        foreach (var origin in origins.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                continue;

            var addresses = await OutboundDestination.ResolveAsync(uri.DnsSafeHost, ct, resolver);
            if (!addresses.All(address => OutboundDestination.IsAllowed(address, OutboundAddressPolicy.PubliclyRoutable)))
                found.Add(origin);
        }

        return found;
    }
}
