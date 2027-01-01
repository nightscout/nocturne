using System.Collections.Concurrent;
using System.Reflection;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The fields v1 and v3 serve a duplicate group's primary with: its own, and each it lacks (null, or a
/// key absent from <see cref="IV4Record.AdditionalProperties"/>) from the group's other copies, the
/// first that has it. A relay's copy can carry what the device's own copy does not (an offset, a trend,
/// an uploaded field), and the primary moving to the device's copy must not take it from a client.
/// </summary>
/// <remarks>
/// What names the record or its source is the primary's alone, never filled: its ids, the links to other
/// records (every <see cref="Guid"/>), and <see cref="Provenance"/>. So is a field that describes the
/// record's state rather than what its upload left out (<see cref="State"/>): a running temp basal has no
/// end, and a relay's copy that ended it would serve the device's own record as stopped.
/// </remarks>
public static class DuplicateCopyFill
{
    private static readonly HashSet<string> Provenance =
    [
        nameof(IV4Record.LegacyId),
        nameof(IV4Record.Device),
        nameof(IV4Record.App),
        nameof(IV4Record.DataSource),
        "SyncIdentifier",
        "PumpRecordId",
    ];

    private static readonly HashSet<(Type Type, string Name)> State =
    [
        (typeof(TempBasal), nameof(TempBasal.EndTimestamp)),
        (typeof(TempBasal), nameof(TempBasal.OriginEvidence)),
        (typeof(TempBasal), nameof(TempBasal.ExtendedBolusRate)),
        (typeof(SensorGlucose), nameof(SensorGlucose.Quality)),
        (typeof(SensorGlucose), nameof(SensorGlucose.SensorStatus)),
        (typeof(SensorGlucose), nameof(SensorGlucose.OutsideSensorRange)),
        (typeof(DeviceEvent), nameof(DeviceEvent.LatestPossibleMills)),
    ];

    /// <summary>Whether <paramref name="property"/> of <paramref name="type"/> says what state the record is in, so that none is a value too.</summary>
    public static bool IsState(Type type, string property) => State.Contains((type, property));

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Fillable = new();

    /// <summary>Fills <paramref name="primary"/> in place from <paramref name="copies"/>, in their order.</summary>
    public static void Fill(IV4Record primary, IReadOnlyList<IV4Record> copies)
    {
        if (copies.Count == 0)
            return;

        var sameType = copies.Where(c => c.GetType() == primary.GetType()).ToList();
        foreach (var property in Fillable.GetOrAdd(primary.GetType(), FillableOf))
        {
            if (property.GetValue(primary) is not null)
                continue;
            if (sameType.Select(property.GetValue).FirstOrDefault(v => v is not null) is { } value)
                property.SetValue(primary, value);
        }

        foreach (var copy in sameType)
        {
            if (copy.AdditionalProperties is not { Count: > 0 } extra)
                continue;
            primary.AdditionalProperties ??= [];
            foreach (var (key, value) in extra)
                primary.AdditionalProperties.TryAdd(key, value);
        }
    }

    private static PropertyInfo[] FillableOf(Type type) =>
    [
        .. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p is { CanRead: true, SetMethod.IsPublic: true }
                && p.GetIndexParameters().Length == 0
                && p.Name != nameof(IV4Record.AdditionalProperties)
                && !Provenance.Contains(p.Name)
                && !State.Contains((type, p.Name))
                && (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType) != typeof(Guid)
                && (!p.PropertyType.IsValueType || Nullable.GetUnderlyingType(p.PropertyType) is not null)),
    ];
}
