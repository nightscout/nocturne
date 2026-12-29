namespace Nocturne.API.Services.Realtime;

/// <summary>
/// The SignalR group tokens a connection joins as a consequence of the credential it presented,
/// shared by the hub that joins them and the broadcasters that publish to them.
/// </summary>
/// <remarks>
/// Distinct from <see cref="RealtimeCategories"/>, which names the per-data-category groups a client
/// opts into by calling <c>DataHub.Subscribe</c>. A category group carries one category of the
/// tenant's records; the groups here carry either the whole tenant's live payloads or one subject's.
/// </remarks>
/// <seealso cref="RealtimeCategories"/>
/// <seealso cref="Hubs.HubCredentialKind"/>
public static class RealtimeGroups
{
    /// <summary>
    /// Tenant-wide live data: the <c>dataUpdate</c> and <c>device_action</c> broadcasts a connection receives after
    /// <c>DataHub.Authorize</c>. Restricted to a credential that belongs to the tenant — see
    /// <c>HubAuthorization.CanJoinTenantRelay</c>.
    /// </summary>
    public const string Authorized = "authorized";

    /// <summary>
    /// The alarm subscribers that may read treatments, for the announcements people write as treatments.
    /// The other alarm subscribers need only <c>glucose.read</c>, which does not cover a note's text.
    /// </summary>
    public const string TreatmentAnnouncements = "treatment-announcements";

    /// <summary>
    /// The <c>trackerUpdate</c> and <c>trackerDefinitionUpdate</c> broadcasts, joined with
    /// <see cref="Authorized"/> by a credential that <see cref="Hubs.HubAuthorization.MayReceiveTrackers"/>.
    /// </summary>
    public const string Trackers = "trackers";

    /// <summary>Tenant administrators, for admin-only notices.</summary>
    public const string Admin = "admin";

    /// <summary>
    /// Infrastructure relay. Every per-subject payload is published here as well as to the owning
    /// subject's group, because the socket.io bridge holds a single instance-key connection per
    /// tenant and does its own per-browser fan-out. Only an
    /// <see cref="Hubs.HubCredentialKind.Infrastructure"/> credential may join, so no direct SignalR
    /// consumer — widget, tray, desktop, follower connector — receives another subject's payload.
    /// </summary>
    /// <remarks>
    /// The relayed in-app notification events carry the recipient's subject id as a second hub
    /// argument and the notification's kind as a third, and the bridge's fan-out
    /// (<c>src/Web/packages/bridge/src/lib/socketio-server.ts</c>,
    /// <c>broadcastInAppNotification</c>) emits each one only to that subject's room for the kind, so a browser
    /// client sees its own notifications rather than every member's. The id is normalised by
    /// <see cref="NormalizeSubjectId(string)"/> on the wire so the bridge's room matches the subject
    /// group <see cref="ForSubject(string)"/> names.
    /// </remarks>
    public const string Relay = "relay";

    /// <summary>
    /// The group carrying one subject's in-app notifications of one kind
    /// (<see cref="Nocturne.Core.Models.Authorization.NotificationReadScopes"/>) and the device mirrors of them.
    /// </summary>
    public static string ForNotifications(string subjectId, string kind) => $"{ForSubject(subjectId)}-{kind}";

    /// <summary>
    /// The group carrying what one subject's every connection receives: the <c>device_action</c> nudge
    /// sent when it mutes an excursion.
    /// </summary>
    /// <param name="subjectId">The subject identifier, as carried on the payload.</param>
    /// <remarks>
    /// Normalizes the identifier because SignalR group names are compared byte for byte, and the
    /// subject arrives as a <see cref="Guid"/> on the hub side but as a string on the payloads.
    /// </remarks>
    public static string ForSubject(string subjectId) => $"user-{NormalizeSubjectId(subjectId)}";

    /// <inheritdoc cref="ForSubject(string)"/>
    public static string ForSubject(Guid subjectId) => $"user-{NormalizeSubjectId(subjectId)}";

    /// <summary>
    /// Normalises a subject identifier to the canonical lowercase <c>D</c> GUID form, so a
    /// <see cref="Guid"/> from the hub and the string on a payload name the same group. A value
    /// that is not a GUID passes through unchanged.
    /// </summary>
    public static string NormalizeSubjectId(string subjectId) =>
        Guid.TryParse(subjectId, out var parsed) ? parsed.ToString("D") : subjectId;

    /// <inheritdoc cref="NormalizeSubjectId(string)"/>
    public static string NormalizeSubjectId(Guid subjectId) => subjectId.ToString("D");
}
