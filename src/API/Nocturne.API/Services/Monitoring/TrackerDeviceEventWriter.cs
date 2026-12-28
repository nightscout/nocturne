using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// Records the device event a definition names for a manual start or completion
/// (<see cref="TrackerDefinition.StartEventType"/>, <see cref="TrackerDefinition.CompletionEventType"/>),
/// which hold Nightscout event names mapped through <see cref="TreatmentTypeMaps.DeviceEventTypeMap"/>.
/// </summary>
/// <remarks>
/// The event is written after the tracker's transaction commits, because a device event write cannot
/// join a <see cref="Infrastructure.Data.DbUnitOfWork"/>. It carries <see cref="DataSources.Tracker"/>,
/// which <see cref="TrackerTriggerService"/> passes over: the event records a move the tracker has
/// already made, and reacting to it would start or complete a run a second time. Every caller writes
/// the event before it broadcasts the move, so a client that reacts to the broadcast reads the event.
/// </remarks>
public sealed class TrackerDeviceEventWriter(
    IDeviceEventRepository deviceEvents,
    IPatientDeviceStamper deviceStamper,
    ILogger<TrackerDeviceEventWriter> logger)
{
    private const string StartSuffix = ":start";

    /// <summary>The sync identifier of the event that records the manual start of <paramref name="runId"/>.</summary>
    public static string StartKey(Guid runId) => $"{runId}{StartSuffix}";

    /// <summary>The run whose manual start <paramref name="deviceEvent"/> records, or null when it records none.</summary>
    public static Guid? RunStartedBy(DeviceEvent deviceEvent) =>
        deviceEvent is { DataSource: DataSources.Tracker, SyncIdentifier: { } key }
        && key.EndsWith(StartSuffix, StringComparison.Ordinal)
        && Guid.TryParse(key.AsSpan(0, key.Length - StartSuffix.Length), out var runId)
            ? runId
            : null;

    /// <summary>The event <see cref="WriteAsync"/> writes, or null when it writes none.</summary>
    public static DeviceEvent? Describe(string? eventType, DateTime at, string? notes, string? syncIdentifier) =>
        !string.IsNullOrWhiteSpace(eventType)
        && TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(eventType.Trim(), out var type)
            ? new DeviceEvent
            {
                Timestamp = at,
                EventType = type,
                Notes = string.IsNullOrWhiteSpace(notes) ? null : notes,
                DataSource = DataSources.Tracker,
                SyncIdentifier = syncIdentifier,
            }
            : null;

    /// <summary>
    /// Writes the device event <paramref name="eventType"/> names at <paramref name="at"/>, keyed on
    /// <paramref name="syncIdentifier"/>. Writes nothing for no name, or for a name with no device
    /// event, which a definition saved before <see cref="TrackerEventTypes.TryNormaliseDeviceEvent"/>
    /// can still hold.
    /// </summary>
    /// <remarks>
    /// A failed write is logged and swallowed, as <c>DeviceEventRepository.OnLiveCreatedAsync</c> does:
    /// the start or completion it records is already committed, and failing the request would invite a
    /// retry that starts a second run.
    /// </remarks>
    /// <returns>The event's id, or null when none was written.</returns>
    public async Task<Guid?> WriteAsync(
        string? eventType, DateTime at, string? notes, string syncIdentifier, CancellationToken ct)
    {
        if (Describe(eventType, at, notes, syncIdentifier) is not { } deviceEvent)
        {
            if (!string.IsNullOrWhiteSpace(eventType))
                logger.LogDebug("Tracker event type {EventType} is not a device event; none written", eventType);
            return null;
        }

        try
        {
            await deviceStamper.StampAsync([deviceEvent], DeviceAttributionCategories.DeviceEvent(deviceEvent.EventType), batchSource: null, ct);
            return (await deviceEvents.CreateAsync(deviceEvent, WriteOrigin.Live, ct)).Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Tracker device event {SyncIdentifier} was not written", syncIdentifier);
            return null;
        }
    }
}
