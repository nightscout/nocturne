using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Common;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>Converts between <see cref="FluidIntake"/> and <see cref="FluidIntakeEntity"/>.</summary>
public static class FluidIntakeMapper
{
    public static FluidIntakeEntity ToEntity(FluidIntake intake) => new()
    {
        Id = RecordIdKey.ParseIdToGuid(intake.Id),
        OriginalId = MongoIdUtils.IsValidMongoId(intake.Id) ? intake.Id : null,
        Timestamp = intake.Timestamp,
        VolumeMl = intake.VolumeMl,
        Device = intake.Device,
        EnteredBy = intake.EnteredBy,
        UtcOffset = intake.UtcOffset,
        DataSource = intake.DataSource,
        SyncIdentifier = intake.SyncIdentifier,
    };

    public static FluidIntake ToDomainModel(FluidIntakeEntity entity) => new()
    {
        Id = entity.OriginalId ?? entity.Id.ToString(),
        Timestamp = entity.Timestamp,
        CreatedAt = MapperHelpers.CreatedAtFromReading(entity.Timestamp),
        VolumeMl = entity.VolumeMl,
        Device = entity.Device,
        EnteredBy = entity.EnteredBy,
        UtcOffset = entity.UtcOffset,
        DataSource = entity.DataSource,
        SyncIdentifier = entity.SyncIdentifier,
    };

    public static void UpdateEntity(FluidIntakeEntity entity, FluidIntake intake)
    {
        entity.Timestamp = intake.Timestamp;
        entity.VolumeMl = intake.VolumeMl;
        entity.Device = intake.Device;
        entity.EnteredBy = intake.EnteredBy;
        entity.UtcOffset = intake.UtcOffset;
        entity.DataSource = intake.DataSource;
        entity.SyncIdentifier = intake.SyncIdentifier;
    }
}
