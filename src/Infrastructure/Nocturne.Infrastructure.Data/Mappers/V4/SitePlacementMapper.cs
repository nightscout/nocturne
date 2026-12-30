using System.Text.RegularExpressions;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

public static partial class SitePlacementMapper
{
    /// <summary>The zones of the body map as they are stored. A row with any other name is in <see cref="BodySite.Other"/>.</summary>
    public static readonly IReadOnlyList<string> StoredZones =
        [.. Enum.GetValues<BodySite>().Where(z => z != BodySite.Other).Select(z => z.ToString())];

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
        RawBodySite = entity.RawBodySite ?? NameOfDroppedZone(entity.BodySite),
        Arrow = Enum.TryParse<SiteArrow>(entity.Arrow, out var arrow) ? arrow : null,
        RawArrow = entity.RawArrow,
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

    /// <summary>
    /// The wire name of a zone an earlier version had a member for, whose rows hold the member name alone: the words
    /// of the member name, as every zone is named. Null for a zone there still is.
    /// </summary>
    private static string? NameOfDroppedZone(string stored) =>
        Enum.TryParse<BodySite>(stored, out _) ? null : WordStart().Replace(stored, " ");

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordStart();

    public static void UpdateEntity(SitePlacementEntity entity, SitePlacement model)
    {
        V4RecordHeaderMapper.UpdateHeader(entity, model);
        entity.Kind = model.Kind.ToString();
        entity.RemovedAt = model.RemovedAt;
        entity.BodySite = model.BodySite.ToString();
        entity.RawBodySite = model.RawBodySite;
        entity.Arrow = model.Arrow?.ToString();
        entity.RawArrow = model.RawArrow;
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
