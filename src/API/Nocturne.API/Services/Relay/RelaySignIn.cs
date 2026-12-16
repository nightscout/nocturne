using Microsoft.Extensions.Options;
using Nocturne.API.Models.Relay;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;

namespace Nocturne.API.Services.Relay;

/// <summary>This instance as a client of the relay's sign-in broker (wire protocol 1.5).</summary>
/// <param name="Issuer">The broker's issuer (<see cref="RelayOptions.SignInIssuer"/>).</param>
/// <param name="ClientId">The instance id in the form the relay issued it.</param>
public sealed record RelaySignInClient(string Issuer, string ClientId);

/// <summary>What the OpenID Connect client needs of the relay to sign a person in through it.</summary>
public interface IRelaySignIn
{
    /// <summary>The broker's issuer (<see cref="RelayOptions.SignInIssuer"/>).</summary>
    string Issuer { get; }

    /// <summary>The client this instance signs in as now, or null when it offers no sign-in through the relay.</summary>
    Task<RelaySignInClient?> OfferAsync(CancellationToken ct);

    /// <summary>
    /// A client assertion for <paramref name="clientId"/>, signed with the key the relay holds for
    /// this instance. Null when that key is not this instance's now, as after a reconnect since the
    /// sign-in started or when the key ring cannot read it.
    /// </summary>
    Task<string?> CreateClientAssertionAsync(string clientId, CancellationToken ct);

    /// <summary>Whether a relay key signed <paramref name="idToken"/> (an ES256 JWS of type <c>JWT</c>).</summary>
    Task<bool> IsSignedByRelayAsync(string idToken, CancellationToken ct);
}

/// <summary>
/// Sign-in through Nocturne Relay: whether this instance offers it, the client assertion it
/// authenticates with, and the <c>oidc_providers</c> row its identities hang from.
/// </summary>
/// <remarks>
/// Sign-in is offered while the instance is connected with a key the relay holds, at the address the
/// relay registered it by, its stored entitlement is current, not ended and names <see cref="Feature"/>,
/// and <see cref="IRelaySignInSwitch"/> is on. The relay checks the plan again
/// on every sign-in, so this only keeps a button off the page that the relay would refuse; nothing
/// here is needed for a passkey or another provider to work. The row is enabled exactly while sign-in
/// is offered, so a relay identity counts as a way in (<c>WorkingOidcIdentityFilter</c>) only then.
/// </remarks>
public class RelaySignIn(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    IOidcProviderRepository providers,
    IRelaySignInSwitch signInSwitch,
    IOptions<RelayOptions> options,
    IOptions<BaseDomainOptions> baseDomain,
    TimeProvider time,
    ILogger<RelaySignIn> logger) : IRelaySignIn
{
    /// <summary>The entitlement feature that turns sign-in on.</summary>
    public const string Feature = "signin";

    private (string Issuer, string? ClientId, bool Enabled)? _saved;

    /// <inheritdoc/>
    public string Issuer => options.Value.SignInIssuer;

    /// <inheritdoc/>
    public async Task<RelaySignInClient?> OfferAsync(CancellationToken ct)
    {
        var registration = await store.ReadSummaryAsync(ct);
        return OriginMatches(registration.Origin, baseDomain.Value) && await signInSwitch.IsOnAsync(ct)
            ? Offer(registration.InstanceId, registration.Problem, entitlements.Stored(registration), time.GetUtcNow())
            : null;
    }

    /// <summary>
    /// Whether this server is still at <paramref name="registered"/>, the origin the relay registered it
    /// by. The relay's sign-in sends people back only there, so after a change of base domain sign-in is
    /// off until a connect again. A registration that predates the stored origin is taken as matching.
    /// </summary>
    public static bool OriginMatches(string? registered, BaseDomainOptions baseDomain) =>
        registered is null || registered == RelayConnector.OriginsOf(baseDomain)?[0];

    internal RelaySignInClient? Offer(string? instanceId, RelayProblem? problem, RelayEntitlement? entitlement, DateTimeOffset now) =>
        instanceId is not null
        && ClientIdOf(instanceId) is { } clientId
        && problem is not (RelayProblem.KeyRefused or RelayProblem.KeyUnreadable)
        && entitlement is not null
        && entitlement.RelayDelivers(now)
        && entitlement.Features.Contains(Feature)
            ? new RelaySignInClient(Issuer, clientId)
            : null;

    /// <summary>
    /// The instance id as the relay issued it, lowercase and hyphenated, which is the only form its
    /// broker accepts as a client id and the <c>aud</c> of every ID token it signs. Null for an id
    /// that is not a GUID.
    /// </summary>
    public static string? ClientIdOf(string instanceId) =>
        Guid.TryParse(instanceId, out var id) ? id.ToString("D") : null;

    /// <inheritdoc/>
    public async Task<string?> CreateClientAssertionAsync(string clientId, CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        return registration is { InstanceId: { } instanceId, Key: { } key } && ClientIdOf(instanceId) == clientId
            ? RelayJose.CreateClientAssertion(key, clientId, Issuer, time.GetUtcNow())
            : null;
    }

    /// <inheritdoc/>
    public Task<bool> IsSignedByRelayAsync(string idToken, CancellationToken ct) =>
        entitlements.IsSignedByRelayAsync(idToken, "JWT", ct);

    /// <summary>
    /// Makes the relay row match <paramref name="registration"/>. Writes only when what it would
    /// write changed since the last write of this process.
    /// </summary>
    public async Task ReconcileProviderAsync(RelayRegistration registration, CancellationToken ct)
    {
        var clientId = registration.InstanceId is { } instanceId ? ClientIdOf(instanceId) : null;
        var offered = registration.Key is not null
            && OriginMatches(registration.Origin, baseDomain.Value)
            && Offer(registration.InstanceId, registration.Problem, entitlements.Stored(registration), time.GetUtcNow()) is not null
            && await signInSwitch.IsOnAsync(ct);
        var wanted = (Issuer, clientId, offered);
        if (_saved == wanted)
            return;

        await providers.SaveNocturneRelayAsync(Issuer, clientId, offered, time.GetUtcNow().UtcDateTime, ct);
        if (_saved?.Enabled != offered)
        {
            logger.LogInformation(
                offered ? "Sign-in through Nocturne Relay is on" : "Sign-in through Nocturne Relay is off");
        }

        _saved = wanted;
    }

    /// <summary>
    /// Forgets what this process last wrote, for when another process acts for the instance: the row
    /// may change under it, and the next <see cref="ReconcileProviderAsync"/> then writes it again.
    /// </summary>
    public void ForgetSaved() => _saved = null;
}
