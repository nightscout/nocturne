using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between StepCount domain models and StepCountEntity database entities
/// </summary>
public static class StepCountMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    public static StepCountEntity ToEntity(StepCount stepCount)
    {
        return new StepCountEntity
        {
            Id = RecordIdKey.ParseIdToGuid(stepCount.Id),
            OriginalId = MongoObjectId.IsObjectIdAnyCase(stepCount.Id) ? stepCount.Id : null,
            Timestamp = stepCount.Timestamp,
            Metric = stepCount.Metric,
            Source = stepCount.Source,
            Type = stepCount.Type,
            Device = stepCount.Device,
            EnteredBy = stepCount.EnteredBy,
            UtcOffset = stepCount.UtcOffset,
            DataSource = stepCount.DataSource,
            OriginSource = OriginSourced.StoredWith(stepCount.DataSource, stepCount.OriginSource),
            SyncIdentifier = stepCount.SyncIdentifier,
        };
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    public static StepCount ToDomainModel(StepCountEntity entity)
    {
        RowsAsRead.Read(entity);
        return new StepCount
        {
            Id = entity.OriginalId ?? entity.Id.ToString(),
            Timestamp = entity.Timestamp,
            CreatedAt = MapperHelpers.CreatedAtFromReading(entity.Timestamp),
            Metric = entity.Metric,
            Source = entity.Source,
            Type = entity.Type,
            Device = entity.Device,
            EnteredBy = entity.EnteredBy,
            UtcOffset = entity.UtcOffset,
            DataSource = entity.DataSource,
            OriginSource = entity.OriginSource,
            SyncIdentifier = entity.SyncIdentifier,
        };
    }

    /// <summary>
    /// Update existing entity with data from domain model
    /// </summary>
    public static void UpdateEntity(StepCountEntity entity, StepCount stepCount)
    {
        entity.Timestamp = stepCount.Timestamp;
        entity.Metric = stepCount.Metric;
        entity.Source = stepCount.Source;
        entity.Type = stepCount.Type;
        entity.Device = stepCount.Device;
        entity.EnteredBy = stepCount.EnteredBy;
        entity.UtcOffset = stepCount.UtcOffset;
        entity.DataSource = stepCount.DataSource;
        entity.OriginSource = OriginSourced.StoredWith(stepCount.DataSource, stepCount.OriginSource) ?? entity.OriginSource;
        entity.SyncIdentifier = stepCount.SyncIdentifier;
    }
}
