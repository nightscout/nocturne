using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <summary>Which switches of a connector each record type is stored by, from the types <see cref="PublishRoutes"/> pairs it with.</summary>
public static class RecordSwitches
{
    /// <summary>
    ///     Every record type with its switches among <paramref name="supported"/>, the types the connector has one for. A
    ///     record type with none has no switch of its own there: it goes by that of <paramref name="without"/>, or else by none.
    /// </summary>
    public static IReadOnlyDictionary<Type, IReadOnlyList<SyncDataType>> Of(
        IReadOnlyCollection<SyncDataType> supported, IReadOnlyDictionary<Type, SyncDataType>? without = null) =>
        PublishRoutes.All.ToDictionary(route => route.RecordType, IReadOnlyList<SyncDataType> (route) =>
        {
            SyncDataType[] own = [.. route.DataTypes.Intersect(supported)];
            return own.Length == 0 && without?.TryGetValue(route.RecordType, out var other) == true ? [other] : own;
        });

    /// <summary>
    ///     The record types a run for <paramref name="active"/> leaves as they are (<see cref="SwitchedOffRecords"/>):
    ///     those with a switch of which none is among them.
    /// </summary>
    public static IReadOnlySet<Type> Off(
        IReadOnlyCollection<SyncDataType> supported, IReadOnlySet<SyncDataType> active,
        IReadOnlyDictionary<Type, SyncDataType>? without = null) =>
        Of(supported, without).Where(record => record.Value.Count > 0 && !record.Value.Any(active.Contains))
            .Select(record => record.Key).ToHashSet();
}
