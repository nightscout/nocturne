using Nocturne.Connectors.Core.Models;

namespace Nocturne.Tests.Shared.Connectors;

public static class SwitchedOnTypes
{
    /// <summary>Switches off every data type of <paramref name="config"/> but <paramref name="types"/>.</summary>
    public static T Only<T>(this T config, params IEnumerable<SyncDataType> types) where T : BaseConnectorConfiguration
    {
        var on = types.Select(type => $"Sync{type}").ToHashSet();
        foreach (var toggle in typeof(T).GetProperties().Where(p =>
                     p.PropertyType == typeof(bool) && p.CanWrite && p.Name.StartsWith("Sync", StringComparison.Ordinal)))
            toggle.SetValue(config, on.Contains(toggle.Name));
        return config;
    }
}
