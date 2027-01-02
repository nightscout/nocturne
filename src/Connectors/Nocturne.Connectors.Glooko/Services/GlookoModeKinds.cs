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
///     is turned on later, until a person confirms that too (<see cref="TurnOn"/>).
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
        [typeof(SystemEvent)] = SyncDataType.DeviceEvents,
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
                // A pen dose of V3 that was stored before it got a sync key has none, and a pump bolus has one. SSV2 names
                // the feeds V2 does not read.
                var doses = Kept(
                    GlookoV4TreatmentMapper.InjectionBolusKind, GlookoV4TreatmentMapper.InsulinEventBolusKind,
                    GlookoV4TreatmentMapper.ExtendedBolusKind, GlookoV4TreatmentMapper.PenBolusKind);
                kinds[typeof(Bolus)] = doses with { WithoutSyncIdentifier = true };
                var carbs = Kept(GlookoV4TreatmentMapper.CarbsEventKind, GlookoV4TreatmentMapper.ExtendedCarbsKind);
                kinds[typeof(CarbIntake)] = carbs with { Ids = appCarbs ?? [] };
                break;
            case GlookoReadMode.V3:
                kinds[typeof(Bolus)] = Kept(
                    GlookoV4TreatmentMapper.InsulinEventBolusKind, GlookoV4TreatmentMapper.ExtendedBolusKind);
                kinds[typeof(BasalInjection)] = Kept(GlookoV4TreatmentMapper.InsulinEventBasalKind);
                kinds[typeof(CarbIntake)] = Kept(GlookoV4TreatmentMapper.CarbsEventKind, GlookoV4TreatmentMapper.ExtendedCarbsKind);
                kinds[typeof(DeviceEvent)] = all;
                kinds[typeof(SystemEvent)] = all;
                break;
            case GlookoReadMode.Ssv2:
                kinds[typeof(BasalInjection)] = all;
                kinds[typeof(DeviceEvent)] = all;
                kinds[typeof(SystemEvent)] = all;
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
    /// <param name="before">The state the change ends, or null for none.</param>
    /// <param name="left">
    ///     Of the kinds that <paramref name="settings"/> do not read (<see cref="NotRead"/>), those that hold records. One
    ///     that holds none is read from its start once it is turned on, unless a stopped delete emptied it.
    /// </param>
    public static (SourcePart Part, GlookoReadState State) Change(
        GlookoConnectorConfiguration settings, DateTime now, IReadOnlyList<string> appCarbs,
        GlookoReadState? before, IReadOnlySet<Type> left)
    {
        var mode = settings.ReadMode();
        var from = ReadAgainFrom(mode, now);
        var gone = new Dictionary<Type, KeptIds>();
        var notBefore = new Dictionary<string, DateTime>();
        var notReadAgain = new List<string>();
        var stopped = StoppedOf(before);
        foreach (var (kind, kept) in ReadBy(mode, appCarbs))
        {
            if (!IsRead(settings, kind))
            {
                if (left.Contains(kind) || stopped.Contains(kind.Name))
                {
                    notBefore[kind.Name] = now;
                    notReadAgain.Add(kind.Name);
                }

                continue;
            }

            gone[kind] = kept;
            if (from is { } start)
                notBefore[kind.Name] = start;
        }

        stopped = [.. stopped.Where(notReadAgain.Contains)];
        IEnumerable<DateTime> split = notReadAgain.Count > 0 ? [now.Date] : [];
        return (
            new SourcePart(from, gone),
            new GlookoReadState(
                mode, from, notBefore, notReadAgain, [.. (before?.SplitDays ?? []).Union(split)], Importing: true,
                DeleteStopped: stopped.Count > 0, StoppedKinds: stopped.Count > 0 ? stopped : null));
    }

    /// <summary>The kinds that the mode of <paramref name="settings"/> reads and that are turned off in them.</summary>
    public static IReadOnlyList<Type> NotRead(GlookoConnectorConfiguration settings) =>
        [.. ReadBy(settings.ReadMode()).Keys.Where(kind => !IsRead(settings, kind))];

    /// <summary>
    ///     The kinds that were turned off at the change to the mode of <paramref name="state"/> and that
    ///     <paramref name="settings"/> read now. No run stores what they have from before that change.
    /// </summary>
    public static IReadOnlyList<Type> TurnedOnSince(GlookoConnectorConfiguration settings, GlookoReadState state) =>
        [.. Types.Keys.Where(kind => state.NotReadAgain?.Contains(kind.Name) == true && IsRead(settings, kind))];

    /// <summary>
    ///     Of <paramref name="turnedOn"/> (<see cref="TurnedOnSince"/>), the kinds that a stopped import of some of them was
    ///     about: none when these are off again, and null when what stopped was a change of every kind.
    /// </summary>
    /// <remarks>
    ///     A state that does not name the kinds is taken for an import when any kind is turned on. If it was a change of every
    ///     kind, the mode in use reads the others again, since a delete clears where its syncs resume before it starts.
    /// </remarks>
    public static IReadOnlyList<Type>? StoppedImport(GlookoReadState state, IReadOnlyList<Type> turnedOn)
    {
        if (state.StoppedKinds is not { } stopped)
            return turnedOn.Count > 0 ? turnedOn : null;

        return stopped.All(kind => state.NotReadAgain?.Contains(kind) == true
            || (kind == nameof(ConnectorFoodEntry) && stopped.Contains(nameof(CarbIntake))))
            ? [.. turnedOn.Where(kind => stopped.Contains(kind.Name))]
            : null;
    }

    /// <summary>As <see cref="Change"/>, for <paramref name="kinds"/> that are turned on after the change to the mode of <paramref name="state"/>.</summary>
    /// <remarks>
    ///     The food goes with the carbs, so each meal comes back with the food that Glooko has for it now. What stopped of
    ///     other kinds, which are off, stays stopped, as it does after a change of every kind.
    /// </remarks>
    public static (SourcePart Part, GlookoReadState State) TurnOn(
        GlookoConnectorConfiguration settings, GlookoReadState state, IReadOnlyCollection<Type> kinds, DateTime now,
        IReadOnlyList<string> appCarbs)
    {
        if (kinds.Contains(typeof(CarbIntake)) && IsRead(settings, typeof(ConnectorFoodEntry)))
            kinds = [.. kinds.Union([typeof(ConnectorFoodEntry)])];

        var from = ReadAgainFrom(state.Mode, now);
        var notBefore = new Dictionary<string, DateTime>(state.NotBefore ?? new Dictionary<string, DateTime>());
        foreach (var kind in kinds)
        {
            if (from is { } start)
                notBefore[kind.Name] = start;
            else
                notBefore.Remove(kind.Name);
        }

        var names = kinds.Select(kind => kind.Name).ToHashSet();
        List<string> left = [.. (state.NotReadAgain ?? []).Where(name => !names.Contains(name))];
        List<string> stopped = [.. StoppedOf(state).Where(left.Contains)];
        return (
            new SourcePart(from, ReadBy(state.Mode, appCarbs).Where(read => kinds.Contains(read.Key)).ToDictionary()),
            state with
            {
                NotBefore = notBefore,
                NotReadAgain = left,
                Importing = true,
                DeleteStopped = stopped.Count > 0,
                StoppedKinds = stopped.Count > 0 ? stopped : null,
                FoodsReturned = false,
            });
    }

    private static IReadOnlyList<string> StoppedOf(GlookoReadState? state) =>
        state is { DeleteStopped: true, StoppedKinds: { } kinds } ? kinds : [];

    /// <summary>The type of data that <paramref name="kind"/> is turned on and off by.</summary>
    public static SyncDataType TypeOf(Type kind) => Types[kind];

    /// <remarks>
    ///     A start of a day, so no day has records of both modes, and at least one day after the start of a walk now: the
    ///     walk that reads the records again can start later than the change and starts that much later in the history.
    /// </remarks>
    private static DateTime? ReadAgainFrom(GlookoReadMode mode, DateTime now) =>
        mode is GlookoReadMode.Ssv2 ? null : GlookoConnectorService.FullWalkStart(now).Date.AddDays(2);

    private static bool IsRead(GlookoConnectorConfiguration settings, Type kind) =>
        settings.IsDataTypeEnabled(Types[kind])
        && (kind != typeof(SensorGlucose) || settings.ReadMode() is not GlookoReadMode.V3 || settings.V3IncludeCgmBackfill);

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
    ///     As <see cref="WithShownMode"/>, for alarms. They are apart from it because the repair of the days that are stored
    ///     twice can delete the doses too: a doubled alarm goes with it, and does not ask for it.
    /// </summary>
    private static readonly (Type Kind, IReadOnlyList<IReadOnlyList<string>> Modes) AlarmsWithShownMode =
        (typeof(SystemEvent), [PrefixesOf("ssv2_alarm", "ssv2_alarm_raw"), PrefixesOf("alarm")]);

    /// <summary>What the ids start with that only SSV2 gives.</summary>
    private static readonly IReadOnlyList<(Type Kind, string Prefix)> OfGranularOnly =
    [
        .. PrefixesOf("egv", "egv_raw").Select(prefix => (typeof(SensorGlucose), prefix)),
        .. PrefixesOf(GlookoV4TreatmentMapper.InjectionBolusKind, GlookoV4TreatmentMapper.InsulinEventBolusKind)
            .Select(prefix => (typeof(Bolus), prefix)),
        .. PrefixesOf(GlookoV4TreatmentMapper.InjectionBasalKind, GlookoV4TreatmentMapper.InsulinEventBasalKind)
            .Select(prefix => (typeof(BasalInjection), prefix)),
        .. PrefixesOf(GlookoV4TreatmentMapper.CarbsEventKind).Select(prefix => (typeof(CarbIntake), prefix)),
        .. PrefixesOf("ssv2_alarm", "ssv2_alarm_raw").Select(prefix => (typeof(SystemEvent), prefix)),
    ];

    /// <summary>
    ///     The mode that the records of the newest day were stored in, for a connector that lost its state with its
    ///     configuration. The mode of <paramref name="settings"/> unless their ids clearly show another one.
    /// </summary>
    /// <remarks>
    ///     A kind these settings do not read has no newer records of theirs to compare. V2 and SSV2 differ in sensor
    ///     glucose and alarms alone among the shown kinds, and V2 reads no alarms, so neither is told from the other.
    /// </remarks>
    internal static async Task<GlookoReadMode> OfNewestDayAsync(
        GlookoConnectorConfiguration settings, DateTime? newestTreatment, Func<Type, string, Task<IReadOnlySet<DateTime>>> daysOfIds)
    {
        async Task<HashSet<DateTime>> DaysAsync(IEnumerable<(Type Kind, string Prefix)> ids)
        {
            var days = new HashSet<DateTime>();
            foreach (var (kind, prefix) in ids)
                days.UnionWith(await daysOfIds(kind, prefix));
            return days;
        }

        var asked = settings.ReadMode();
        var kinds = WithShownMode.Append(AlarmsWithShownMode)
            .Where(shown => ReadBy(asked).ContainsKey(shown.Kind) && IsRead(settings, shown.Kind)).ToList();
        // The second of the modes of each kind is V3, and V2 and SSV2 share the ids of the others.
        var v3 = await DaysAsync(kinds.SelectMany(shown => shown.Modes[1].Select(prefix => (shown.Kind, prefix))));
        var granular = await DaysAsync(OfGranularOnly);
        var others = await DaysAsync(kinds.SelectMany(shown =>
            shown.Modes.Where((_, place) => place != 1).SelectMany(prefixes => prefixes).Select(prefix => (shown.Kind, prefix)))
            .Concat(OfGranularOnly.Where(shown => IsRead(settings, shown.Kind))));
        DateTime[] newest = [.. v3.Concat(others).Append(newestTreatment?.Date ?? DateTime.MinValue)];
        var (isV3, isOther) = (v3.Contains(newest.Max()), others.Contains(newest.Max()));
        if (isV3 == isOther || isV3 == asked is GlookoReadMode.V3)
            return asked;
        if (isV3)
            return GlookoReadMode.V3;

        return granular.Contains(newest.Max()) ? GlookoReadMode.Ssv2 : GlookoReadMode.V2;
    }

    /// <summary>
    ///     Whether a run in the mode of <paramref name="state"/> stores <paramref name="record"/>: another mode did when it is
    ///     from before the time of its kind.
    /// </summary>
    internal static bool Stores(GlookoReadState? state, object record)
    {
        if (state?.NotBefore is not { Count: > 0 } notBefore)
            return true;

        var (at, id, syncIdentifier) = Of(record);
        var kind = record is ConnectorFoodEntryImport ? typeof(ConnectorFoodEntry) : record.GetType();
        return !notBefore.TryGetValue(kind.Name, out var from) || at >= from
            || (ReadBy(state.Mode).TryGetValue(kind, out var kept) && kept.Keeps(id, syncIdentifier));
    }

    /// <summary>
    ///     The event time of <paramref name="record"/>, or null for a kind that is no treatment and that no change of the
    ///     mode touches.
    /// </summary>
    internal static DateTime? TimeOf(object record) => Of(record).At;

    private static (DateTime? At, string? Id, string? SyncIdentifier) Of(object record) => record switch
    {
        StateSpan span => (span.StartTimestamp, span.OriginalId, null),
        TempBasal span => (span.StartTimestamp, span.LegacyId, span.SyncIdentifier),
        Bolus dose => (dose.Timestamp, dose.LegacyId, dose.SyncIdentifier),
        BasalInjection dose => (dose.Timestamp, dose.LegacyId, dose.SyncIdentifier),
        CarbIntake carbs => (carbs.Timestamp, carbs.LegacyId, carbs.SyncIdentifier),
        BGCheck check => (check.Timestamp, check.LegacyId, check.SyncIdentifier),
        SensorGlucose reading => (reading.Timestamp, reading.LegacyId, reading.SyncIdentifier),
        DeviceEvent change => (change.Timestamp, change.LegacyId, change.SyncIdentifier),
        Note note => (note.Timestamp, note.LegacyId, note.SyncIdentifier),
        SystemEvent alarm => (alarm.Mills.ToUtcDateTime(), alarm.OriginalId, null),
        ConnectorFoodEntryImport food => (food.ConsumedAt.UtcDateTime, null, null),
        _ => ((DateTime?)null, null, (string?)null),
    };

    private static KeptIds Kept(params string[] kinds) =>
        new() { Prefixes = PrefixesOf(kinds) };

    private static string[] PrefixesOf(params string[] kinds) => [.. kinds.Select(kind => LegacyIds.Of(kind) + "_")];
}
