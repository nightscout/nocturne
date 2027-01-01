using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Alerts;

/// <summary>
/// Who is acknowledging an excursion, as far as
/// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/> needs to decide between
/// acknowledging for everyone and muting for the caller.
/// </summary>
/// <param name="SubjectId">
/// The member behind the credential; null only for <see cref="System"/> and <see cref="ForClock"/>.
/// </param>
/// <param name="GrantedScopes">The credential's resolved, membership-intersected scopes.</param>
public sealed record AlertAcknowledgementAuthority(Guid? SubjectId, IReadOnlySet<string> GrantedScopes)
{
    /// <summary>The app grant behind the credential; null for a session and any other credential.</summary>
    public Guid? GrantId { get; init; }

    /// <summary>The alert engine itself, which acknowledges for everyone.</summary>
    public static AlertAcknowledgementAuthority System { get; } =
        new(null, new HashSet<string>(StringComparer.Ordinal) { Scope.FullAccess });

    /// <summary>
    /// Who the alarm's timeline records the acknowledgement as, when that is not the scope's own
    /// credential; null for the caller. Only <see cref="ForClock"/> names one, since the
    /// acknowledgement service trusts it in place of the scope's credential.
    /// </summary>
    public AlertActor? Actor { get; private init; }

    /// <summary>
    /// A clock face's screen, for whoever is at it: it acknowledges for everyone and is recorded as
    /// the face. The caller has checked that the face offers acknowledging, which takes its owner's
    /// <c>alerts.readwrite</c>; <c>ClockFaceAuthorityAllowlistTests</c> pins who calls this.
    /// </summary>
    public static AlertAcknowledgementAuthority ForClock(Guid faceId, string faceName) =>
        new(null, new HashSet<string>(StringComparer.Ordinal) { Scope.AlertsReadWrite })
        {
            Actor = new AlertActor(AlertActorKind.Clock, faceId, faceName),
        };
}
