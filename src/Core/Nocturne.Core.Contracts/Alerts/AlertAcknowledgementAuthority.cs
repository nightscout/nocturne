using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Who is acknowledging an excursion, as far as
/// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/> needs to decide between
/// acknowledging for everyone and muting for the caller.
/// </summary>
/// <param name="SubjectId">
/// The member behind the credential; null only for <see cref="System"/> and for an authority with
/// <paramref name="Actor"/>, which holds <c>alerts.readwrite</c> and never mutes.
/// </param>
/// <param name="GrantedScopes">The credential's resolved, membership-intersected scopes.</param>
/// <param name="Actor">
/// Who the alarm's timeline records the acknowledgement as, when that is not the scope's own
/// credential: a clock face, for anyone at its screen. Null for the caller.
/// </param>
public sealed record AlertAcknowledgementAuthority(
    Guid? SubjectId, IReadOnlySet<string> GrantedScopes, AlertActor? Actor = null)
{
    /// <summary>The alert engine itself, which acknowledges for everyone.</summary>
    public static AlertAcknowledgementAuthority System { get; } =
        new(null, new HashSet<string>(StringComparer.Ordinal) { Scope.FullAccess });
}
