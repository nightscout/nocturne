namespace Nocturne.Infrastructure.Outbound;

/// <summary>
/// The addresses on the server's own network that what the current async flow sends may reach, because
/// somebody who runs the server chose them.
/// </summary>
/// <remarks>
/// On a server with several sites, whoever sets up one site is not who runs the server, so an address they
/// enter does not reach the server's own network (<see cref="IPrivateAddressRule"/>). The permit names origins
/// and covers no other, so a chosen host that sends a request on does not choose where it goes. It says
/// nothing of the addresses a name resolves to, so a host may have several and may move to another.
/// <para>
/// Ambient because IHttpClientFactory shares a client's handlers between every site's requests, so a handler
/// cannot learn it any other way. It is entered around the requests of one connector or one import, and a
/// connection that goes on in the background keeps the permit it was opened under.
/// </para>
/// </remarks>
public static class PrivateAddressPermit
{
    private static readonly AsyncLocal<IReadOnlyCollection<string>?> Ambient = new();

    /// <summary>
    /// Set on a request that <see cref="IPrivateAddressRule"/> let through to such an address, for
    /// <see cref="PinnedConnector"/>, which opens the connection outside the flow of the request.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> RequestOption = new("Nocturne.PrivateAddressPermit");

    /// <summary>The origins, each a scheme, host and port, that the current flow may reach.</summary>
    public static IReadOnlyCollection<string> Origins => Ambient.Value ?? [];

    /// <summary>
    /// Whether <paramref name="target"/> stays on one of <see cref="Origins"/>
    /// (<see cref="OutboundDestination.IsSameOriginOrUpgrade"/>).
    /// </summary>
    public static bool Covers(Uri target) =>
        Origins.Any(origin => Uri.TryCreate(origin, UriKind.Absolute, out var chosen)
            && OutboundDestination.IsSameOriginOrUpgrade(chosen, target));

    /// <summary>Gives the current flow the permit for <paramref name="origins"/> until the returned scope is disposed.</summary>
    public static IDisposable Enter(IReadOnlyCollection<string> origins)
    {
        var previous = Ambient.Value;
        Ambient.Value = origins;
        return new Exit(previous);
    }

    private sealed class Exit(IReadOnlyCollection<string>? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>Says whether the current flow may reach a target whose address is not publicly routable.</summary>
public interface IPrivateAddressRule
{
    /// <exception cref="HttpRequestException">It could not be told now, and can be later.</exception>
    ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct);
}

/// <summary>Permits every address, for a host that serves one site.</summary>
public sealed class EveryPrivateAddress : IPrivateAddressRule
{
    /// <inheritdoc />
    public ValueTask<bool> PermitsAsync(Uri target, CancellationToken ct) => ValueTask.FromResult(true);
}
