using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Common;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting between Settings domain models and SettingsEntity database entities
/// </summary>
public static class SettingsMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    public static SettingsEntity ToEntity(Settings settings)
    {
        return new SettingsEntity
        {
            Id = RecordIdKey.ParseIdToGuid(settings.Id),
            OriginalId = MongoIdUtils.IsValidMongoId(settings.Id) ? settings.Id : null,
            Key = settings.Key,
            Value = settings.Value != null ? JsonSerializer.Serialize(settings.Value) : null,
            CreatedAt = settings.CreatedAt,
            Mills = settings.Mills,
            UtcOffset = settings.UtcOffset,
            SrvCreated = FromMills(settings.SrvCreated),
            App = settings.App,
            Device = settings.Device,
            EnteredBy = settings.EnteredBy,
            Version = settings.Version,
            IsActive = settings.IsActive,
            Notes = settings.Notes,
            AdditionalPropertiesJson = SerializeAdditionalProperties(settings),
        };
    }

    /// <summary>
    /// Convert database entity to domain model. <c>srvModified</c> is the row's
    /// <c>sys_updated_at</c>, which every write and delete moves and the v3 history pages on; a
    /// deleted row reads with <c>isValid: false</c>.
    /// </summary>
    public static Settings ToDomainModel(SettingsEntity entity)
    {
        object? value = null;
        if (!string.IsNullOrEmpty(entity.Value))
        {
            try
            {
                value = JsonSerializer.Deserialize<object>(entity.Value);
            }
            catch (JsonException)
            {
                // If JSON deserialization fails, treat as string value
                value = entity.Value;
            }
        }

        var additional = DeserializeAdditionalProperties(entity.AdditionalPropertiesJson);

        return new Settings
        {
            Id = entity.OriginalId ?? entity.Id.ToString(),
            Key = entity.Key,
            Value = value,
            CreatedAt = entity.CreatedAt,
            Mills = entity.Mills,
            UtcOffset = entity.UtcOffset,
            SrvCreated = entity.SrvCreated?.ToUnixTimeMilliseconds(),
            SrvModified = entity.SysUpdatedAt.ToMills(),
            App = entity.App,
            Device = entity.Device,
            EnteredBy = entity.EnteredBy,
            Version = entity.Version,
            IsActive = entity.IsActive,
            Notes = entity.Notes,
            AdditionalProperties = additional.Fields,
            DocumentKey = additional.DocumentKey,
            IsValid = entity.DeletedAt is null ? null : false,
        };
    }

    /// <summary>
    /// Update entity with values from domain model
    /// </summary>
    public static void UpdateEntity(SettingsEntity entity, Settings settings)
    {
        entity.Key = settings.Key;
        entity.Value = settings.Value != null ? JsonSerializer.Serialize(settings.Value) : null;
        entity.CreatedAt = settings.CreatedAt;
        entity.Mills = settings.Mills;
        entity.UtcOffset = settings.UtcOffset;
        entity.SrvCreated = FromMills(settings.SrvCreated);
        entity.App = settings.App;
        entity.Device = settings.Device;
        entity.EnteredBy = settings.EnteredBy;
        entity.Version = settings.Version;
        entity.IsActive = settings.IsActive;
        entity.Notes = settings.Notes;
        entity.AdditionalPropertiesJson = SerializeAdditionalProperties(settings);
    }

    private static DateTimeOffset? FromMills(long? mills) =>
        mills.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(mills.Value) : null;

    /// <summary>
    /// The document's other fields as stored, with its own <c>key</c> field among them when it has
    /// one: the column of that name holds the settings key.
    /// </summary>
    private static string? SerializeAdditionalProperties(Settings settings)
    {
        var fields = settings.AdditionalProperties is { Count: > 0 } additional
            ? new Dictionary<string, JsonElement>(additional)
            : new Dictionary<string, JsonElement>();
        if (settings.DocumentKey is { } documentKey)
        {
            fields[DocumentKeyField] = documentKey;
        }

        return fields.Count > 0 ? JsonSerializer.Serialize(fields) : null;
    }

    private static (Dictionary<string, JsonElement>? Fields, JsonElement? DocumentKey) DeserializeAdditionalProperties(
        string? json)
    {
        var fields = MapperHelpers.DeserializeJson<Dictionary<string, JsonElement>>(json);
        // isValid is the server's to set (Settings.IsValid): one stored before it was bound was sent.
        if (fields?.Remove(IsValidField) == true && fields.Count == 0)
        {
            fields = null;
        }

        if (fields is null || !fields.Remove(DocumentKeyField, out var documentKey))
        {
            return (fields, null);
        }

        return (fields.Count > 0 ? fields : null, documentKey);
    }

    private const string DocumentKeyField = "key";

    private const string IsValidField = "isValid";
}
