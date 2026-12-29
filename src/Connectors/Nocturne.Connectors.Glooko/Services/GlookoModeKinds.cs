using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     What a change of the mode does to each kind of record: which stored ones the new mode reads again under another id,
///     and so are deleted for it.
/// </summary>
/// <remarks>
///     A kind the new mode does not read stays, and so do the kinds that have one id in every mode: pump modes, profiles
///     and their switches, and the notes, activities, weights, steps and heart rates only SSV2 reads. A type that is
///     turned off is not read again either, so its records stay, and the mode stores none from before the change when it
///     is turned on later. System events are the same: no delete of a source's records reaches them.
/// </remarks>
public static class GlookoModeKinds
{
    private static readonly IReadOnlyDictionary<Type, SyncDataType> Types = new Dictionary<Type, SyncDataType>
    {
        [typeof(Bolus)] = SyncDataType.Boluses,
        [typeof(BasalInjection)] = SyncDataType.BasalInjections,
        [typeof(CarbIntake)] = SyncDataType.CarbIntake,
        [typeof(TempBasal)] = SyncDataType.TempBasals,
        [typeof(BGCheck)] = SyncDataType.ManualBG,
        [typeof(SensorGlucose)] = SyncDataType.Glucose,
        [typeof(StateSpan)] = SyncDataType.StateSpans,
        [typeof(DeviceEvent)] = SyncDataType.DeviceEvents,
        [typeof(ConnectorFoodEntry)] = SyncDataType.Food,
    };

    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    /// <summary>The kinds <paramref name="mode"/> reads, each with the stored ids it does not read again.</summary>
    /// <param name="mode">The mode.</param>
    /// <param name="appCarbs">The legacy ids of the stored carbs that stay in V2 (<see cref="GlookoV4TreatmentMapper.StaysInV2"/>).</param>
    internal static IReadOnlyDictionary<Type, KeptIds> ReadBy(GlookoReadMode mode, IReadOnlyList<string>? appCarbs = null)
    {
        var all = KeptIds.None;
        var kinds = new Dictionary<Type, KeptIds>
        {
            [typeof(Bolus)] = all,
            [typeof(CarbIntake)] = all,
            [typeof(TempBasal)] = mode is GlookoReadMode.V3 ? all : Kept("lgsplgs_basal"),
            [typeof(BGCheck)] = all,
            [typeof(SensorGlucose)] = all,
            [typeof(StateSpan)] = new() { Only = PrefixesOf(mode is GlookoReadMode.V3 ? ["suspend", "v2_suspend", "lgsplgs"] : ["suspend", "v2_suspend"]) },
            [typeof(ConnectorFoodEntry)] = all,
        };

        switch (mode)
        {
            case GlookoReadMode.V2:
                // A pump bolus has a sync key and a pen dose of V3 has none. SSV2 names the feeds V2 does not read.
                kinds[typeof(Bolus)] = Kept(
                        GlookoV4TreatmentMapper.InjectionBolusKind, GlookoV4TreatmentMapper.InsulinEventBolusKind,
                        GlookoV4TreatmentMapper.ExtendedBolusKind)
                    with { WithoutSyncIdentifier = true };
                kinds[typeof(CarbIntake)] = Kept(GlookoV4TreatmentMapper.CarbsEventKind, GlookoV4TreatmentMapper.ExtendedCarbsKind)
                    with { Ids = appCarbs ?? [] };
                break;
            case GlookoReadMode.V3:
                kinds[typeof(Bolus)] = Kept(
                    GlookoV4TreatmentMapper.InsulinEventBolusKind, GlookoV4TreatmentMapper.ExtendedBolusKind);
                kinds[typeof(BasalInjection)] = Kept(GlookoV4TreatmentMapper.InsulinEventBasalKind);
                kinds[typeof(CarbIntake)] = Kept(GlookoV4TreatmentMapper.CarbsEventKind, GlookoV4TreatmentMapper.ExtendedCarbsKind);
                kinds[typeof(DeviceEvent)] = all;
                break;
            case GlookoReadMode.Ssv2:
                kinds[typeof(BasalInjection)] = all;
                kinds[typeof(DeviceEvent)] = all;
                break;
        }

        return kinds;
    }

    /// <summary>
    ///     What a change to the mode of <paramref name="settings"/> at <paramref name="now"/> deletes, and the state it
    ///     leaves once that is gone.
    /// </summary>
    /// <param name="settings">The settings with the new mode.</param>
    /// <param name="now">The time of the change.</param>
    /// <param name="appCarbs">As <see cref="ReadBy"/> takes them.</param>
    public static (SourcePart Part, GlookoReadState State) Change(
        GlookoConnectorConfiguration settings, DateTime now, IReadOnlyList<string> appCarbs)
    {
        var mode = settings.ReadMode();
        DateTime? from = mode is GlookoReadMode.Ssv2 ? null : GlookoConnectorService.FullWalkStart(now);
        var gone = new Dictionary<Type, KeptIds>();
        var notBefore = new Dictionary<string, DateTime> { [nameof(SystemEvent)] = now };
        foreach (var (kind, kept) in ReadBy(mode, appCarbs))
        {
            if (!settings.IsDataTypeEnabled(Types[kind])
                || (kind == typeof(SensorGlucose) && mode is GlookoReadMode.V3 && !settings.V3IncludeCgmBackfill))
            {
                notBefore[kind.Name] = now;
                continue;
            }

            gone[kind] = kept;
            if (from is { } start)
                notBefore[kind.Name] = start;
        }

        return (new SourcePart(from, gone), new GlookoReadState(mode, from, notBefore));
    }

    /// <summary>
    ///     The kinds whose ids show the mode they were stored in, each with what the ids of each mode start with. Records of
    ///     two modes on one day are the same records stored twice.
    /// </summary>
    public static readonly IReadOnlyList<(Type Kind, IReadOnlyList<IReadOnlyList<string>> Modes)> WithShownMode =
    [
        (typeof(CarbIntake), [PrefixesOf("food"), PrefixesOf("v3meal")]),
        (typeof(BGCheck), [PrefixesOf("meter", "meter_raw"), PrefixesOf("v3_bg")]),
        (typeof(SensorGlucose), [PrefixesOf("cgm", "cgm_raw"), PrefixesOf("v3"), PrefixesOf("egv", "egv_raw")]),
        (typeof(TempBasal),
        [
            PrefixesOf("v2_scheduledbasal", "v2_tempbasal", "v2_suspend_basal"),
            PrefixesOf("scheduledbasal", "tempbasal", "suspend_basal"),
        ]),
    ];

    /// <summary>
    ///     Whether a run in the mode of <paramref name="state"/> stores <paramref name="record"/>: another mode did when it is
    ///     from before the time of its kind.
    /// </summary>
    internal static bool Stores(GlookoReadState? state, object record)
    {
        if (state?.NotBefore is not { Count: > 0 } notBefore)
            return true;

        var (at, id, syncIdentifier) = record switch
        {
            StateSpan span => (span.StartTimestamp, span.OriginalId, null),
            TempBasal span => (span.StartTimestamp, span.LegacyId, span.SyncIdentifier),
            Bolus dose => (dose.Timestamp, dose.LegacyId, dose.SyncIdentifier),
            BasalInjection dose => (dose.Timestamp, dose.LegacyId, dose.SyncIdentifier),
            CarbIntake carbs => (carbs.Timestamp, carbs.LegacyId, carbs.SyncIdentifier),
            BGCheck check => (check.Timestamp, check.LegacyId, check.SyncIdentifier),
            SensorGlucose reading => (reading.Timestamp, reading.LegacyId, reading.SyncIdentifier),
            DeviceEvent change => (change.Timestamp, change.LegacyId, change.SyncIdentifier),
            SystemEvent alarm => (alarm.Mills.ToUtcDateTime(), alarm.OriginalId, null),
            ConnectorFoodEntryImport food => (food.ConsumedAt.UtcDateTime, null, null),
            _ => (DateTime.MaxValue, null, (string?)null),
        };
        var kind = record is ConnectorFoodEntryImport ? typeof(ConnectorFoodEntry) : record.GetType();
        return !notBefore.TryGetValue(kind.Name, out var from) || at >= from
            || (ReadBy(state.Mode).TryGetValue(kind, out var kept) && kept.Keeps(id, syncIdentifier));
    }

    private static KeptIds Kept(params string[] kinds) =>
        new() { Prefixes = PrefixesOf(kinds) };

    private static string[] PrefixesOf(params string[] kinds) => [.. kinds.Select(kind => LegacyIds.Of(kind) + "_")];
}
