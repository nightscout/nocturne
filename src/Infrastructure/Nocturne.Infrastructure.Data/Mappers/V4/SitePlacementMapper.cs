using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

public static class SitePlacementMapper
{
    public static SitePlacementEntity ToEntity(SitePlacement model)
    {
        var entity = new SitePlacementEntity().WithHeaderFrom(model);
        UpdateEntity(entity, model);
        return entity;
    }

    public static SitePlacement ToDomainModel(SitePlacementEntity entity) => new SitePlacement
    {
        Kind = Enum.TryParse<SitePlacementKind>(entity.Kind, out var kind) ? kind : SitePlacementKind.InfusionSite,
        RemovedAt = entity.RemovedAt,
        BodySite = Enum.TryParse<BodySite>(entity.BodySite, out var site) ? site : BodySite.Other,
        RawBodySite = entity.RawBodySite,
        Orientation = Enum.TryParse<Orientation>(entity.Orientation, out var orientation) ? orientation : null,
        RawOrientation = entity.RawOrientation,
        DeviceEventId = entity.DeviceEventId,
        BolusId = entity.BolusId,
        BasalInjectionId = entity.BasalInjectionId,
        TrackerInstanceId = entity.TrackerInstanceId,
        PatientDeviceId = entity.PatientDeviceId,
        PlacedAtSetByUser = entity.PlacedAtSetByUser,
        RemovedAtSetByUser = entity.RemovedAtSetByUser,
        EditedByUser = entity.EditedByUser,
        Notes = entity.Notes,
        ClosedByDeviceEventId = entity.ClosedByDeviceEventId,
    }.WithHeaderFrom(entity);

    public static void UpdateEntity(SitePlacementEntity entity, SitePlacement model)
    {
        V4RecordHeaderMapper.UpdateHeader(entity, model);
        entity.Kind = model.Kind.ToString();
        entity.RemovedAt = model.RemovedAt;
        entity.BodySite = model.BodySite.ToString();
        entity.RawBodySite = model.RawBodySite;
        entity.Orientation = model.Orientation?.ToString();
        entity.RawOrientation = model.RawOrientation;
        entity.TakenOver = entity.TakenOver && entity.DeviceEventId == model.DeviceEventId;
        entity.DeviceEventId = model.DeviceEventId;
        entity.BolusId = model.BolusId;
        entity.BasalInjectionId = model.BasalInjectionId;
        entity.TrackerInstanceId = model.TrackerInstanceId;
        entity.PatientDeviceId = model.PatientDeviceId;
        entity.PlacedAtSetByUser = model.PlacedAtSetByUser;
        entity.RemovedAtSetByUser = model.RemovedAtSetByUser;
        entity.EditedByUser = model.EditedByUser;
        entity.Notes = model.Notes;
        entity.ClosedByDeviceEventId = model.ClosedByDeviceEventId;
    }
}
