using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between HeartRate domain models and HeartRateEntity database entities
/// </summary>
public static class HeartRateMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    public static HeartRateEntity ToEntity(HeartRate heartRate)
    {
        return new HeartRateEntity
        {
            Id = RecordIdKey.ParseIdToGuid(heartRate.Id),
            OriginalId = MongoObjectId.IsObjectIdAnyCase(heartRate.Id) ? heartRate.Id : null,
            Timestamp = heartRate.Timestamp,
            Bpm = heartRate.Bpm,
            Accuracy = heartRate.Accuracy,
            Type = heartRate.Type,
            Device = heartRate.Device,
            EnteredBy = heartRate.EnteredBy,
            UtcOffset = heartRate.UtcOffset,
            DataSource = heartRate.DataSource,
            OriginSource = OriginSourced.StoredWith(heartRate.DataSource, heartRate.OriginSource),
            SyncIdentifier = heartRate.SyncIdentifier,
        };
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    public static HeartRate ToDomainModel(HeartRateEntity entity)
    {
        RowsAsRead.Read(entity);
        return new HeartRate
        {
            Id = entity.OriginalId ?? entity.Id.ToString(),
            Timestamp = entity.Timestamp,
            CreatedAt = MapperHelpers.CreatedAtFromReading(entity.Timestamp),
            Bpm = entity.Bpm,
            Accuracy = entity.Accuracy,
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
    public static void UpdateEntity(HeartRateEntity entity, HeartRate heartRate)
    {
        entity.Timestamp = heartRate.Timestamp;
        entity.Bpm = heartRate.Bpm;
        entity.Accuracy = heartRate.Accuracy;
        entity.Type = heartRate.Type;
        entity.Device = heartRate.Device;
        entity.EnteredBy = heartRate.EnteredBy;
        entity.UtcOffset = heartRate.UtcOffset;
        entity.DataSource = heartRate.DataSource;
        entity.OriginSource = OriginSourced.StoredWith(heartRate.DataSource, heartRate.OriginSource) ?? entity.OriginSource;
        entity.SyncIdentifier = heartRate.SyncIdentifier;
    }
}
