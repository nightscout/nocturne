using Microsoft.Extensions.Options;
using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>The registration, the entitlement and the socket, as owners and admins are shown them.</summary>
public class RelayStatusReader(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    RelayConnectionState connection,
    IOptions<RelayOptions> options,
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
                    VerificationUri = pending.VerificationUri,
                    VerificationUriComplete = pending.VerificationUriComplete,
                    ExpiresAt = pending.ExpiresAt,
                    Reconnect = pending.ReplacesInstanceId is not null,
                }
                : null,
            Problem = registration.Problem,
            Entitlement = registration.IsConnected ? Summarize(entitlements.Stored(registration), registration, now) : null,
            Socket = registration.IsConnected ? connection.Snapshot() : null,
        };
    }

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
