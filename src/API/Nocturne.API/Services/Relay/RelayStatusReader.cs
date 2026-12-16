using Microsoft.Extensions.Options;
using Nocturne.API.Models.Relay;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Relay;

/// <summary>The registration, the entitlement and the socket, as owners and admins are shown them.</summary>
/// <remarks>
/// It reads the registration with its keys (<see cref="IRelayRegistrationStore.ReadAsync"/>) because
/// it shows whether the key still reads. Only admins read it, on the integrations page.
/// </remarks>
public class RelayStatusReader(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    RelayConnectionState connection,
    IOptions<RelayOptions> options,
    IOptions<BaseDomainOptions> baseDomain,
    IOidcProviderRepository providers,
    ISubjectRepository subjects,
    IRelaySignInSwitch signInSwitch,
    TimeProvider time)
{
    public async Task<RelayStatus> GetAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        var now = time.GetUtcNow();
        var phase = registration switch
        {
            { Pending: not null } => RelayConnectionPhase.Pending,
            { Problem: RelayProblem.KeyRefused, IsConnected: true } => RelayConnectionPhase.KeyRefused,
            { IsConnected: true } => RelayConnectionPhase.Connected,
            _ => RelayConnectionPhase.NotConnected,
        };

        return new RelayStatus
        {
            RelayUrl = options.Value.BaseUrl,
            Phase = phase,
            InstanceId = registration.InstanceId,
            ConnectedAt = registration.ConnectedAt,
            Pending = registration.Pending is { } pending
                ? new RelayPendingConnect
                {
                    UserCode = pending.UserCode,
                    VerificationUri = WebLink(pending.VerificationUri) ?? string.Empty,
                    VerificationUriComplete = WebLink(pending.VerificationUriComplete),
                    ExpiresAt = pending.ExpiresAt,
                    Reconnect = pending.ReplacesInstanceId is not null,
                }
                : null,
            Problem = registration.Problem,
            Entitlement = registration.IsConnected ? Summarize(entitlements.Stored(registration), registration, now) : null,
            Socket = registration.IsConnected ? connection.Snapshot() : null,
            HasPublicOrigin = RelayConnector.OriginsOf(baseDomain.Value) is not null,
            OriginChanged = registration.IsConnected && !RelaySignIn.OriginMatches(registration.Origin, baseDomain.Value),
            SignInOnlyWayIn = await SignInOnlyWayInAsync(ct),
            SignInSwitchOn = await signInSwitch.IsOnAsync(ct),
        };
    }

    /// <summary>
    /// How many people can sign in only through Nocturne Relay now: those a disconnect, or a connect
    /// as a new instance, leaves with no way in, since their relay identities stop working.
    /// </summary>
    private async Task<int> SignInOnlyWayInAsync(CancellationToken ct) =>
        await providers.FindByIssuerAsync(options.Value.SignInIssuer, ct) is { ProviderType: OidcProvider.NocturneRelayType } row
            ? await subjects.CountStrandedByProviderAsync(row.Id, ct)
            : 0;

    /// <summary>
    /// A link the admin is sent to from the relay's answer, only when it is a web address on the
    /// relay's scheme; anything else is not shown.
    /// </summary>
    private string? WebLink(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == options.Value.BaseUri.Scheme)
            ? uri
            : null;

    /// <summary>The entitlement as this instance acts on it at <paramref name="now"/>.</summary>
    public static RelayEntitlementSummary Summarize(RelayEntitlement? entitlement, RelayRegistration registration, DateTimeOffset now) =>
        entitlement is null
            ? new RelayEntitlementSummary { Standing = RelayEntitlementStanding.None }
            : new RelayEntitlementSummary
            {
                Standing = entitlement.IsCurrent(now) ? RelayEntitlementStanding.Current : RelayEntitlementStanding.Expired,
                State = entitlement.StateAt(now),
                PaidThrough = entitlement.PaidThrough,
                GraceUntil = entitlement.GraceUntil,
                ExpiresAt = entitlement.ExpiresAt,
                FetchedAt = registration.EntitlementFetchedAt,
                Features = [.. entitlement.Features],
                RelayDelivers = registration.Problem != RelayProblem.KeyRefused && entitlement.RelayDelivers(now),
                EndingSoon = entitlement.EndingSoon(now),
            };
}
