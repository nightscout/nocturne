using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.Core.Contracts.ClientDevices;

/// <summary>
/// Manages the registry of client app installs (Prelude, Companion) that can be alert-engine
/// actuation targets. Tenant scoping is applied by the data context; callers pass the subject.
/// </summary>
/// <seealso cref="RegisterDeviceRequest"/>
/// <seealso cref="ClientDeviceDto"/>
public interface IClientDeviceService
{
    /// <summary>
    /// Idempotently register or refresh a device for the given subject, keyed on the request's
    /// install id. Advertised capabilities are filtered to those known, allowed for the kind, and
    /// covered by <paramref name="grantedScopes"/>. <paramref name="grantId"/> records the OAuth
    /// grant the device is paired under, so revoking that grant removes the device.
    /// </summary>
    /// <exception cref="ArgumentException">The kind is unknown or the install id is missing.</exception>
    Task<ClientDeviceDto> RegisterAsync(
        Guid subjectId,
        RegisterDeviceRequest request,
        IReadOnlySet<string> grantedScopes,
        Guid? grantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the devices registered by the given subject, most-recently-seen first.</summary>
    Task<IReadOnlyList<ClientDeviceDto>> GetForSubjectAsync(
        Guid subjectId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the devices currently paired under each of <paramref name="grantIds"/>. Grants with no
    /// devices are absent from the result rather than mapped to zero.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, int>> GetDeviceCountsByGrantAsync(
        IReadOnlyCollection<Guid> grantIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rename a device the caller owns. Returns the updated device, or null if it doesn't exist or
    /// isn't owned by <paramref name="subjectId"/>.
    /// </summary>
    Task<ClientDeviceDto?> RenameAsync(
        Guid deviceId,
        Guid subjectId,
        string? label,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Revoke (delete) a device the caller owns. An alert screen loses its access too: it would register again by
    /// itself, and nobody who removes a TV expects it to go on showing alerts. Ending an access is the account
    /// holder's decision, so another app's credential may not remove an alert screen.
    /// </summary>
    /// <param name="deviceId">The device to remove.</param>
    /// <param name="subjectId">Who asks.</param>
    /// <param name="callerGrantId">The grant of the credential that asks, which may end itself. Null for none.</param>
    /// <param name="isAccountHolder">Whether the person asks with their own sign-in.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    Task<DeviceRemoval> DeleteAsync(
        Guid deviceId,
        Guid subjectId,
        Guid? callerGrantId,
        bool isAccountHolder,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the actuation intents currently active for a push-mode device: the <em>tenant's</em>
    /// open excursions whose latest send reaches a <c>device_action</c> channel targeting this device's kind,
    /// with capabilities narrowed to those the device actually has. Results are tenant-scoped, not
    /// subject-scoped (the alert domain has no subject ownership) — this matches the tenant-broadcast
    /// fan-out design where every device of the kind is alerted. The <paramref name="subjectId"/> is
    /// only a device-ownership gate: empty if the caller does not own the device, or for a
    /// local-engine device (which actuates from its own synced rules). This is the reconcile source of
    /// truth a device reads on (re)connect.
    /// </summary>
    /// <param name="deviceId">The device that asks.</param>
    /// <param name="subjectId">Who asks.</param>
    /// <param name="readsAlerts">
    /// Whether the credential may read alerts (<see cref="Scope.AlertsRead"/>). An alert screen needs it, since it
    /// also gets the alerts whose rule does not name it.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The intents, or null for an alert screen that may not read alerts.</returns>
    Task<IReadOnlyList<DeviceActionIntent>?> GetActiveIntentsAsync(
        Guid deviceId,
        Guid subjectId,
        bool readsAlerts = false,
        CancellationToken cancellationToken = default);
}

/// <summary>What came of <see cref="IClientDeviceService.DeleteAsync"/>.</summary>
public enum DeviceRemoval
{
    /// <summary>The device is off the list.</summary>
    Removed,

    /// <summary>There is no such device, or it is another person's.</summary>
    NotFound,

    /// <summary>Removing it would end an access that only the account holder may end. It stays.</summary>
    NeedsAccountHolder,
}
