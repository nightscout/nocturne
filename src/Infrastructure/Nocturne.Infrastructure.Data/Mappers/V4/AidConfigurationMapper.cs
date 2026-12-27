using System.Text.Json;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

public static class AidConfigurationMapper
{
    public static AidConfigurationEntity ToEntity(AidConfigurationPeriod period) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = period.Start,
        LastSeenAt = period.LastSeen,
        EndTimestamp = period.End,
        Source = period.Source,
        App = period.App,
        Version = period.Configuration.Version,
        ApsPlugin = period.Configuration.ApsPlugin,
        SensitivityPlugin = period.Configuration.SensitivityPlugin,
        InsulinPlugin = period.Configuration.InsulinPlugin,
        SmoothingPlugin = period.Configuration.SmoothingPlugin,
        Pump = period.Configuration.Pump,
        SettingsJson = JsonSerializer.Serialize(period.Configuration.Settings),
    };

    public static AidConfigurationPeriod ToDomainModel(AidConfigurationEntity entity) => new(
        entity.StartTimestamp, entity.LastSeenAt, entity.EndTimestamp, entity.Source, entity.App,
        new AidConfiguration
        {
            Version = entity.Version,
            ApsPlugin = entity.ApsPlugin,
            SensitivityPlugin = entity.SensitivityPlugin,
            InsulinPlugin = entity.InsulinPlugin,
            SmoothingPlugin = entity.SmoothingPlugin,
            Pump = entity.Pump,
            Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(entity.SettingsJson) ?? [],
        });
}
