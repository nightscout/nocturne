using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

/// <summary>
/// Mapper for converting between DeviceEvent domain models and DeviceEventEntity database entities
/// </summary>
public static class DeviceEventMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    /// <param name="model">The domain model to convert.</param>
    /// <returns>A new instance of DeviceEventEntity.</returns>
    public static DeviceEventEntity ToEntity(DeviceEvent model)
    {
        return new DeviceEventEntity
        {
            InlineSite = model.InlineSite,
            EditedFields = model.EditedFields,
            DeviceId = model.DeviceId,
            PatientDeviceId = model.PatientDeviceId,
            EventType = StoredName(model),
            Notes = model.Notes,
            SyncIdentifier = model.SyncIdentifier,
            IsInferred = model.IsInferred,
            LatestPossibleMills = model.LatestPossibleMills,
        }.WithHeaderFrom(model);
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    /// <param name="entity">The database entity to convert.</param>
    /// <returns>A new instance of DeviceEvent domain model.</returns>
    public static DeviceEvent ToDomainModel(DeviceEventEntity entity)
    {
        var eventType = EventTypeOf(entity.EventType);
        return new DeviceEvent
        {
            InlineSite = entity.InlineSite,
            EditedFields = entity.EditedFields,
            DeviceId = entity.DeviceId,
            PatientDeviceId = entity.PatientDeviceId,
            EventType = eventType,
            StoredEventType = eventType == DeviceEventType.Unknown ? entity.EventType : null,
            Notes = entity.Notes,
            SyncIdentifier = entity.SyncIdentifier,
            IsInferred = DeviceEventPrecedence.IsInferred(entity.IsInferred, entity.DataSource),
            LatestPossibleMills = entity.LatestPossibleMills,
        }.WithHeaderFrom(entity);
    }

    /// <summary>
    /// The kind a stored event type names, whatever its case; a kind this build does not know reads as
    /// <see cref="DeviceEventType.Unknown"/>, and is reported once (<see cref="UnknownDeviceEventKinds"/>).
    /// </summary>
    internal static DeviceEventType EventTypeOf(string eventType)
    {
        if (IsKnown(eventType, out var parsed))
            return parsed;

        UnknownDeviceEventKinds.Seen(eventType);
        return DeviceEventType.Unknown;
    }

    private static bool IsKnown(string eventType, out DeviceEventType parsed) =>
        EnumNames.TryParseDefined(eventType, out parsed) && parsed != DeviceEventType.Unknown;

    /// <summary>
    /// The text stored for <paramref name="model"/>'s kind: its name, or for an event read as
    /// <see cref="DeviceEventType.Unknown"/> the kind it was stored with, so a save of it keeps the row's kind.
    /// An event of unknown kind that did not come from a stored row has none to keep and is refused.
    /// </summary>
    private static string StoredName(DeviceEvent model)
    {
        if (model.EventType != DeviceEventType.Unknown)
            return model.EventType.ToString();

        // Stryker disable once String : the wording of the refusal is not behaviour
        return model.StoredEventType ?? throw new ArgumentException("A device event of unknown kind cannot be stored.", nameof(model));
    }

    /// <summary>
    /// Update existing entity with data from domain model. <see cref="DeviceEventEntity.IsInferred"/>
    /// and <see cref="DeviceEventEntity.LatestPossibleMills"/> stay as inserted: an edit or a re-upload
    /// does not change who inferred the event or from what.
    /// </summary>
    /// <param name="entity">The database entity to update.</param>
    /// <param name="model">The domain model containing updated data.</param>
    public static void UpdateEntity(DeviceEventEntity entity, DeviceEvent model)
    {
        V4RecordHeaderMapper.UpdateHeader(entity, model);
        entity.InlineSite = model.InlineSite;
        entity.DeviceId = model.DeviceId;
        entity.PatientDeviceId = model.PatientDeviceId;
        entity.EventType = StoredName(model);
        entity.Notes = model.Notes;
        entity.SyncIdentifier = model.SyncIdentifier;
    }
}
