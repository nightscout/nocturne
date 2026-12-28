using System.Text.Json;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

/// <summary>
/// Mapper for converting between SensorGlucose domain models and SensorGlucoseEntity database entities
/// </summary>
public static class SensorGlucoseMapper
{
    /// <summary>
    /// Convert domain model to database entity
    /// </summary>
    /// <param name="model">The domain model to convert.</param>
    /// <returns>A new instance of SensorGlucoseEntity.</returns>
    public static SensorGlucoseEntity ToEntity(SensorGlucose model)
    {
        return new SensorGlucoseEntity
        {
            EditedFields = model.EditedFields,
            PatientDeviceId = model.PatientDeviceId,
            SyncIdentifier = model.SyncIdentifier,
            Mgdl = model.Mgdl,
            Direction = model.Direction?.ToString(),
            TrendRate = model.TrendRate,
            Noise = model.Noise,
            Filtered = model.Filtered,
            Unfiltered = model.Unfiltered,
            Delta = model.Delta,
            Rssi = model.Rssi,
            Quality = model.Quality?.ToString(),
            SensorStatus = model.SensorStatus,
            OutsideSensorRange = model.OutsideSensorRange?.ToString(),
            GlucoseProcessing = model.GlucoseProcessing?.ToString(),
            SmoothedMgdl = model.SmoothedMgdl,
            UnsmoothedMgdl = model.UnsmoothedMgdl,
        }.WithHeaderFrom(model);
    }

    /// <summary>
    /// Convert database entity to domain model
    /// </summary>
    /// <param name="entity">The database entity to convert.</param>
    /// <returns>A new instance of SensorGlucose domain model.</returns>
    public static SensorGlucose ToDomainModel(SensorGlucoseEntity entity)
    {
        return new SensorGlucose
        {
            EditedFields = entity.EditedFields,
            PatientDeviceId = entity.PatientDeviceId,
            SyncIdentifier = entity.SyncIdentifier,
            Mgdl = entity.Mgdl,
            Direction = ParseDirection(entity.Direction),
            TrendRate = entity.TrendRate,
            Noise = entity.Noise,
            Filtered = entity.Filtered,
            Unfiltered = entity.Unfiltered,
            Delta = entity.Delta,
            Rssi = entity.Rssi,
            Quality = SensorGlucoseWireFields.ParseQuality(entity.Quality),
            SensorStatus = entity.SensorStatus,
            OutsideSensorRange = SensorGlucoseWireFields.ParseRangeSide(entity.OutsideSensorRange),
            GlucoseProcessing = EnumNames.TryParseDefined<GlucoseProcessing>(entity.GlucoseProcessing, out var gp) ? gp : null,
            SmoothedMgdl = entity.SmoothedMgdl,
            UnsmoothedMgdl = entity.UnsmoothedMgdl,
        }.WithHeaderFrom(entity);
    }

    internal static GlucoseDirection? ParseDirection(string? direction) =>
        Enum.TryParse<GlucoseDirection>(direction, out var parsed) ? parsed : null;

    /// <summary>
    /// Update existing entity with data from domain model
    /// </summary>
    /// <param name="entity">The database entity to update.</param>
    /// <param name="model">The domain model containing updated data.</param>
    public static void UpdateEntity(SensorGlucoseEntity entity, SensorGlucose model)
    {
        var stored = V4RecordHeaderMapper.ReadAdditionalProperties(entity.AdditionalPropertiesJson);
        V4RecordHeaderMapper.UpdateHeader(entity, model);
        if (StoredAfterSilence.IsIn(stored))
            entity.AdditionalPropertiesJson = JsonSerializer.Serialize(StoredAfterSilence.AddTo(model.AdditionalProperties));
        entity.PatientDeviceId = model.PatientDeviceId;
        entity.SyncIdentifier = model.SyncIdentifier;
        entity.Mgdl = model.Mgdl;
        entity.Direction = model.Direction?.ToString();
        entity.TrendRate = model.TrendRate;
        entity.Noise = model.Noise;
        entity.Filtered = model.Filtered;
        entity.Unfiltered = model.Unfiltered;
        entity.Delta = model.Delta;
        entity.Rssi = model.Rssi;
        entity.Quality = model.Quality?.ToString();
        entity.SensorStatus = model.SensorStatus;
        entity.OutsideSensorRange = model.OutsideSensorRange?.ToString();
        entity.GlucoseProcessing = model.GlucoseProcessing?.ToString();
        entity.SmoothedMgdl = model.SmoothedMgdl;
        entity.UnsmoothedMgdl = model.UnsmoothedMgdl;
    }
}
