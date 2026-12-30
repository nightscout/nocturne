using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between SystemEvent domain models and SystemEventEntity database entities
/// </summary>
public static class SystemEventMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    public static SystemEventEntity ToEntity(SystemEvent systemEvent)
    {
        return new SystemEventEntity
        {
            Id = RecordIdKey.ParseIdToGuid(systemEvent.Id),
            EventType = systemEvent.EventType.ToString(),
            Category = systemEvent.Category.ToString(),
            Code = systemEvent.Code,
            Description = systemEvent.Description,
            Mills = systemEvent.Mills,
            Source = systemEvent.Source,
            MetadataJson = systemEvent.Metadata != null
                ? JsonSerializer.Serialize(systemEvent.Metadata)
                : null,
            OriginalId = string.IsNullOrEmpty(systemEvent.OriginalId) ? null : systemEvent.OriginalId,
            CreatedAt = systemEvent.CreatedAt ?? DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    public static SystemEvent ToDomainModel(SystemEventEntity entity) => ToDomainModel(entity, entity.CreatedAt, entity.Source);

    /// <summary>
    /// Convert database entity to domain model, answering <paramref name="createdAt"/> and
    /// <paramref name="source"/> in place of what is stored.
    /// </summary>
    public static SystemEvent ToDomainModel(SystemEventEntity entity, DateTime? createdAt, string? source)
    {
        return new SystemEvent
        {
            Id = string.IsNullOrEmpty(entity.OriginalId) ? entity.Id.ToString() : entity.OriginalId,
            EventType = Enum.TryParse<SystemEventType>(entity.EventType, out var eventType)
                ? eventType
                : SystemEventType.Info,
            Category = Enum.TryParse<SystemEventCategory>(entity.Category, out var category)
                ? category
                : SystemEventCategory.Pump,
            Code = entity.Code,
            Description = entity.Description,
            Mills = entity.Mills,
            Source = source,
            Metadata = MapperHelpers.DeserializeJson<Dictionary<string, object>>(entity.MetadataJson),
            OriginalId = entity.OriginalId,
            CreatedAt = createdAt,
        };
    }

    /// <summary>
    /// Update existing entity with data from domain model
    /// </summary>
    public static void UpdateEntity(SystemEventEntity entity, SystemEvent systemEvent)
    {
        entity.EventType = systemEvent.EventType.ToString();
        entity.Category = systemEvent.Category.ToString();
        entity.Code = systemEvent.Code;
        entity.Description = systemEvent.Description;
        entity.Mills = systemEvent.Mills;
        entity.Source = systemEvent.Source;
        entity.MetadataJson = systemEvent.Metadata != null
            ? JsonSerializer.Serialize(systemEvent.Metadata)
            : null;
    }
}
