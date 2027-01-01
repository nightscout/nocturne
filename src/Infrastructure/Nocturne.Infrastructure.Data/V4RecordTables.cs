using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using static Nocturne.Infrastructure.Data.Services.Deduplication.DuplicateMatching;

namespace Nocturne.Infrastructure.Data;

/// <summary>What a V4 record table holds, which decides the lists over the tables it is in.</summary>
internal enum V4RecordKind
{
    Glucose,
    Treatment,
    StateSpan,
    DeviceStatus,
    Profile,
    Activity,

    /// <summary>An alarm, a warning or a message of a device.</summary>
    DeviceAlarm,

    /// <summary>Where on the body a record was placed, a part of the record that placed it.</summary>
    Placement,
}

/// <summary>
/// Every V4 record table a source owns, each declared once with the facts the per-table lists over
/// them differ on. Each of those lists is derived here or from <see cref="All"/>, so a table added
/// to <see cref="All"/> reaches every list its facts put it in.
/// </summary>
internal static class V4RecordTables
{
    private static readonly V4RecordTable<ApsSnapshotEntity> ApsSnapshots =
        TimeSeries<ApsSnapshotEntity>(SourceDataTypes.DeviceStatus, typeof(ApsSnapshot), V4RecordKind.DeviceStatus, db => db.ApsSnapshots, ApsSnapshotMapper.ToDomainModel);

    private static readonly V4RecordTable<PumpSnapshotEntity> PumpSnapshots =
        TimeSeries<PumpSnapshotEntity>(SourceDataTypes.DeviceStatus, typeof(PumpSnapshot), V4RecordKind.DeviceStatus, db => db.PumpSnapshots, PumpSnapshotMapper.ToDomainModel, discovered: false);

    private static readonly V4RecordTable<UploaderSnapshotEntity> UploaderSnapshots =
        TimeSeries<UploaderSnapshotEntity>(SourceDataTypes.DeviceStatus, typeof(UploaderSnapshot), V4RecordKind.DeviceStatus, db => db.UploaderSnapshots, UploaderSnapshotMapper.ToDomainModel, discovered: false);

    private static readonly V4RecordTable<SensorStateReportEntity> SensorStateReports =
        TimeSeries<SensorStateReportEntity>(SourceDataTypes.DeviceStatus, typeof(SensorStateReport), V4RecordKind.DeviceStatus, db => db.SensorStateReports, SensorStateReportMapper.ToDomainModel, discovered: false);

    /// <summary>
    /// The tables in their declaration order, which is the order of a source's counts, discovery
    /// buckets and purge counts: each reaches a response as an ordered map.
    /// </summary>
    internal static readonly IReadOnlyList<V4RecordTable> All =
    [
        TimeSeries<SensorGlucoseEntity>(SourceDataTypes.Glucose, typeof(SensorGlucose), V4RecordKind.Glucose, db => db.SensorGlucose, SensorGlucoseMapper.ToDomainModel, discovered: false, byWriter: true)
            .ShowingOnly(e => !e.IsSecondaryStream)
            .LinkedAs(RecordType.SensorGlucose, MatchCriteriaMapper.From),
        TimeSeries<MeterGlucoseEntity>(SourceDataTypes.ManualBG, typeof(MeterGlucose), V4RecordKind.Glucose, db => db.MeterGlucose, MeterGlucoseMapper.ToDomainModel),
        TimeSeries<CalibrationEntity>(SourceDataTypes.Calibrations, typeof(Calibration), V4RecordKind.Glucose, db => db.Calibrations, CalibrationMapper.ToDomainModel, discovered: false),
        TimeSeries<BolusEntity>(SourceDataTypes.Boluses, typeof(Bolus), V4RecordKind.Treatment, db => db.Boluses, BolusMapper.ToDomainModel)
            .LinkedAs(RecordType.Bolus, MatchCriteriaMapper.From),
        TimeSeries<CarbIntakeEntity>(SourceDataTypes.CarbIntake, typeof(CarbIntake), V4RecordKind.Treatment, db => db.CarbIntakes, CarbIntakeMapper.ToDomainModel)
            .LinkedAs(RecordType.CarbIntake, MatchCriteriaMapper.From, Repositories.V4.CarbIntakeRepository.HeldFromLoops),
        TimeSeries<BolusCalculationEntity>(SourceDataTypes.BolusCalculations, typeof(BolusCalculation), V4RecordKind.Treatment, db => db.BolusCalculations, BolusCalculationMapper.ToDomainModel)
            .LinkedAs(RecordType.BolusCalculation, MatchCriteriaMapper.From),
        TimeSeries<DeviceEventEntity>(SourceDataTypes.DeviceEvents, typeof(DeviceEvent), V4RecordKind.Treatment, db => db.DeviceEvents, DeviceEventMapper.ToDomainModel)
            .LinkedAs(RecordType.DeviceEvent, MatchCriteriaMapper.From),
        TimeSeries<BGCheckEntity>(SourceDataTypes.BGChecks, typeof(BGCheck), V4RecordKind.Treatment, db => db.BGChecks, BGCheckMapper.ToDomainModel)
            .LinkedAs(RecordType.BGCheck, MatchCriteriaMapper.From),
        TimeSeries<NoteEntity>(SourceDataTypes.Notes, typeof(Note), V4RecordKind.Treatment, db => db.Notes, NoteMapper.ToDomainModel)
            .LinkedAs(RecordType.Note, MatchCriteriaMapper.From),
        ApsSnapshots,
        PumpSnapshots,
        UploaderSnapshots,
        SensorStateReports,
        TimeSeries<TempBasalEntity>(SourceDataTypes.TempBasals, typeof(TempBasal), V4RecordKind.Treatment, db => db.TempBasals, TempBasalMapper.ToDomainModel)
            .LinkedAs(RecordType.TempBasal, MatchCriteriaMapper.From),
        TimeSeries<BasalInjectionEntity>(SourceDataTypes.BasalInjections, typeof(BasalInjection), V4RecordKind.Treatment, db => db.BasalInjections, BasalInjectionMapper.ToDomainModel),
        TimeSeries<SitePlacementEntity>(SourceDataTypes.DeviceEvents, typeof(SitePlacement), V4RecordKind.Placement, db => db.SitePlacements, SitePlacementMapper.ToDomainModel, discovered: false),
        new V4RecordTable<StateSpanEntity>(
                SourceDataTypes.StateSpans, typeof(StateSpan), V4RecordKind.StateSpan, db => db.StateSpans,
                StateSpanMapper.ToDomainModel, SpansFrom, source => [SpansFrom(source)], SpansFrom, s => s.Source,
                s => s.StartTimestamp, NewestStamp,
                StateSpanBuckets, StateSpanWriterBuckets)
            .ReadableWhere(readable => s => readable.SpanCategories.Contains(s.Category))
            .WithholdingSources(WithheldSpanSources.WithSourcesShownTo, WithheldSpanSources.WhoseSourceIsShownTo)
            .WithDeduplication(table => new DeduplicatedTable<StateSpanEntity>(
                RecordType.StateSpan, table, s => s.CreatedAt, MatchCriteriaMapper.From,
                s => new SpanEnd(s.SupersededById, s.EndTimestamp),
                DuplicateGroupPrimaries.ById, DuplicateGroupPrimaries.Touch)),
        TimeSeries<ProfileActivationEntity>(SourceDataTypes.StateSpans, typeof(ProfileActivation), V4RecordKind.StateSpan, db => db.ProfileActivations, ProfileActivationMapper.ToDomainModel, discovered: false)
            .WithholdingSources(WithheldSpanSources.WithSourcesShownTo, WithheldSpanSources.WhoseSourceIsShownTo),
        TimeSeries<HeartRateEntity>(SourceDataTypes.HeartRate, typeof(HeartRate), V4RecordKind.Activity, db => db.HeartRates, HeartRateMapper.ToDomainModel),
        TimeSeries<StepCountEntity>(SourceDataTypes.Steps, typeof(StepCount), V4RecordKind.Activity, db => db.StepCounts, StepCountMapper.ToDomainModel),
        TimeSeries<FluidIntakeEntity>(SourceDataTypes.Hydration, typeof(FluidIntake), V4RecordKind.Activity, db => db.FluidIntakes, FluidIntakeMapper.ToDomainModel),
        new V4RecordTable<BodyWeightEntity>(
            SourceDataTypes.BodyWeight, typeof(BodyWeight), V4RecordKind.Activity, db => db.BodyWeights,
            BodyWeightMapper.ToDomainModel, SourceFilter.For<BodyWeightEntity>, SourceFilter.Parts<BodyWeightEntity>,
            SourceFilter.KeyedBy<BodyWeightEntity>, e => e.DataSource,
            eventTime: null, NewestStamp, BodyWeightBuckets, BodyWeightWriterBuckets)
            .ReadByMills(e => e.Mills),
        new V4RecordTable<SystemEventEntity>(
            SourceDataTypes.DeviceAlarms, typeof(SystemEvent), V4RecordKind.DeviceAlarm, db => db.SystemEvents,
            SystemEventMapper.ToDomainModel, AlarmsFrom, source => [AlarmsFrom(source)], AlarmsFrom, e => e.Source,
            eventTime: null, newestStamp: null, SystemEventBuckets, SystemEventWriterBuckets)
            .ReadByMills(e => e.Mills),
        Profile<TherapySettingsEntity>(typeof(TherapySettings), db => db.TherapySettings, TherapySettingsMapper.ToDomainModel),
        Profile<BasalScheduleEntity>(typeof(BasalSchedule), db => db.BasalSchedules, BasalScheduleMapper.ToDomainModel),
        Profile<CarbRatioScheduleEntity>(typeof(CarbRatioSchedule), db => db.CarbRatioSchedules, CarbRatioScheduleMapper.ToDomainModel),
        Profile<SensitivityScheduleEntity>(typeof(SensitivitySchedule), db => db.SensitivitySchedules, SensitivityScheduleMapper.ToDomainModel),
        Profile<TargetRangeScheduleEntity>(typeof(TargetRangeSchedule), db => db.TargetRangeSchedules, TargetRangeScheduleMapper.ToDomainModel),
    ];

    /// <summary>
    /// The device statuses with no snapshot and no sensor state report, which are their extras row alone. Outside
    /// <see cref="All"/>, whose tables hold a record in each row: an extras row beside a snapshot is a part of the
    /// snapshot's status.
    /// </summary>
    internal static readonly V4RecordTable<DeviceStatusExtrasEntity> StatusesWithoutSnapshot =
        TimeSeries<DeviceStatusExtrasEntity>(
                SourceDataTypes.DeviceStatus, typeof(DeviceStatusExtras), V4RecordKind.DeviceStatus, db => db.DeviceStatusExtras,
                DeviceStatusExtrasMapper.ToDomainModel)
            .Holding(WithoutALiveRowBeside)
            .DiscoveredIn(WithoutALiveSnapshot);

    /// <summary>The tables a source's or writer's records are found and counted in.</summary>
    /// <remarks>The statuses without a snapshot are last, so that a search for any record seldom reaches their anti-joins.</remarks>
    internal static readonly IReadOnlyList<V4RecordTable> Attributed = [.. All, StatusesWithoutSnapshot];

    /// <summary>
    /// The extras rows of the device statuses <paramref name="selector"/> names a row of, deleted or
    /// not, in any device status table, that have no live row left in one. An extras row is a part of its
    /// status, deleted and released with the status's last sourced row, as the delete of one status deletes it by its <see cref="DeviceStatusExtrasEntity.CorrelationId"/>.
    /// </summary>
    /// <remarks>
    /// Reading the deleted rows lifts the soft-delete filter for the whole query, so each live test is
    /// written out.
    /// </remarks>
    internal static IQueryable<DeviceStatusExtrasEntity> StatusExtrasLeftBy(NocturneDbContext db, RecordSelector selector)
    {
        var aps = ApsSnapshots.SelectedPerRow(db, selector).IncludingDeleted();
        var pump = PumpSnapshots.SelectedPerRow(db, selector).IncludingDeleted();
        var uploader = UploaderSnapshots.SelectedPerRow(db, selector).IncludingDeleted();
        var sensorStates = SensorStateReports.SelectedPerRow(db, selector).IncludingDeleted();
        return WithoutALiveRowBeside(db.DeviceStatusExtras, db).Where(e =>
            aps.Any(s => s.CorrelationId == e.CorrelationId)
            || pump.Any(s => s.CorrelationId == e.CorrelationId)
            || uploader.Any(s => s.CorrelationId == e.CorrelationId)
            || sensorStates.Any(s => s.CorrelationId == e.CorrelationId));
    }

    private static IQueryable<DeviceStatusExtrasEntity> WithoutALiveSnapshot(
        IQueryable<DeviceStatusExtrasEntity> extras, NocturneDbContext db) =>
        extras.Where(e => e.TenantId == db.TenantId
            && !db.ApsSnapshots.Any(s => s.CorrelationId == e.CorrelationId && s.DeletedAt == null)
            && !db.PumpSnapshots.Any(s => s.CorrelationId == e.CorrelationId && s.DeletedAt == null)
            && !db.UploaderSnapshots.Any(s => s.CorrelationId == e.CorrelationId && s.DeletedAt == null));

    private static IQueryable<DeviceStatusExtrasEntity> WithoutALiveRowBeside(
        IQueryable<DeviceStatusExtrasEntity> extras, NocturneDbContext db) =>
        WithoutALiveSnapshot(extras, db)
            .Where(e => !db.SensorStateReports.Any(s => s.CorrelationId == e.CorrelationId && s.DeletedAt == null));

    /// <summary>
    /// Tables of a kind the data overview counts that it leaves out, each with the reason.
    /// </summary>
    internal static readonly IReadOnlyDictionary<Type, string> OutsideOverview = new Dictionary<Type, string>
    {
        [typeof(CalibrationEntity)] = "calibrations are not yet counted in the overview",
        [typeof(ProfileActivationEntity)] = "profile activations are not yet counted with the state spans that share their type",
        [typeof(PumpSnapshotEntity)] = "a device status is one APS snapshot in the overview, and its pump snapshot is a part of it",
        [typeof(UploaderSnapshotEntity)] = "a device status is one APS snapshot in the overview, and its uploader snapshot is a part of it",
        [typeof(SensorStateReportEntity)] = "a device status is one APS snapshot in the overview, and its sensor state report is a part of it",
        [typeof(SitePlacementEntity)] = "a site placement is a part of the record that placed it, which is counted",
        [typeof(SystemEventEntity)] = "device alarms are not yet counted in the overview",
    };

    /// <summary>
    /// Whether a source's per-type counts and purge tallies name the rows of <paramref name="table"/>
    /// under its data type. A placement's rows are not: each is a part of the record that placed it,
    /// whose data type it shares.
    /// </summary>
    internal static bool IsTallied(V4RecordTable table) => table.Kind != V4RecordKind.Placement;

    /// <summary>
    /// The tables a source's latest records are shown from. A placement is a part of the record that placed it, and
    /// the rows of a profile document can hold its app's push token, which this view must not put on a screen that
    /// people send to a helper. A device alarm has no indexed stamp of its arrival.
    /// </summary>
    internal static readonly IReadOnlyList<V4RecordTable> Arrivals =
        [.. Attributed.Where(t => t.Kind is not (V4RecordKind.Placement or V4RecordKind.Profile or V4RecordKind.DeviceAlarm))];

    /// <summary>
    /// How many records <paramref name="selector"/> names in each data type whose tables are parts of one
    /// record (<see cref="V4RecordTable.RecordKeys"/>): the distinct keys of its rows across those tables,
    /// or of those timed from <paramref name="since"/> on.
    /// </summary>
    internal static async Task<Dictionary<string, long>> CountRecordsAsync(
        NocturneDbContext db, IEnumerable<V4RecordTable> tables, RecordSelector selector, CancellationToken ct,
        DateTime? since = null)
    {
        var counts = new Dictionary<string, long>();
        foreach (var type in tables.Where(t => t.RecordKeys is not null).GroupBy(t => t.DataType))
        {
            counts[type.Key] = await type
                .Select(t => t.RecordKeys!(db, selector, since))
                .Aggregate(Queryable.Concat)
                .Distinct()
                .LongCountAsync(ct);
        }

        return counts;
    }

    /// <summary>
    /// The tables the data overview aggregates, in the order that fixes the insertion order of
    /// <see cref="DailySummaryDay.Counts"/>, which survives into the serialised response.
    /// </summary>
    internal static readonly IReadOnlyList<TimedRecordTable> Overview = TimedOrdered(
        All.Where(IsInOverview),
        typeof(SensorGlucoseEntity), typeof(MeterGlucoseEntity), typeof(BolusEntity), typeof(CarbIntakeEntity),
        typeof(BolusCalculationEntity), typeof(NoteEntity), typeof(DeviceEventEntity), typeof(StateSpanEntity),
        typeof(ApsSnapshotEntity), typeof(BGCheckEntity), typeof(TempBasalEntity), typeof(BasalInjectionEntity));

    /// <summary>
    /// The tables the overview does not attribute to a data source, each with the reason. A source
    /// filter drops such a table rather than narrowing it.
    /// </summary>
    internal static readonly IReadOnlyDictionary<Type, string> UnattributedInOverview = new Dictionary<Type, string>
    {
        [typeof(ApsSnapshotEntity)] = "carries a DataSource column the overview does not surface",
    };

    /// <summary>
    /// The tables deduplication links, in the order a full run passes over them, which it reports as
    /// its phases.
    /// </summary>
    internal static readonly IReadOnlyList<DeduplicatedTable> Deduplicated = [.. Ordered(
        All.Where(t => t.Deduplication is not null),
        typeof(SensorGlucoseEntity), typeof(BolusEntity), typeof(CarbIntakeEntity), typeof(BGCheckEntity),
        typeof(DeviceEventEntity), typeof(NoteEntity), typeof(BolusCalculationEntity), typeof(TempBasalEntity),
        typeof(StateSpanEntity)).Select(t => t.Deduplication!)];

    /// <summary>
    /// The treatment tables, whose rows a source's treatment totals and first and last treatment times
    /// span.
    /// </summary>
    internal static readonly IReadOnlyList<TimedRecordTable> Treatments =
        [.. All.Where(t => t.Kind == V4RecordKind.Treatment).Select(TimedOf)];

    /// <summary>The newest-stamp reads of the tables behind each legacy collection the V4 records hold.</summary>
    /// <remarks>
    /// Treatments reads every state span and profile activation, those v3 does not serve too: a client over-fetches one empty history page.
    /// Profile reads when the remote-control registrations last changed too, a delete included, since the newest
    /// document serves the newest of them.
    /// </remarks>
    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<Func<NocturneDbContext, CancellationToken, Task<DateTime?>>>> LastModified =
        new Dictionary<string, IReadOnlyList<Func<NocturneDbContext, CancellationToken, Task<DateTime?>>>>
        {
            [ApplicationConstants.ApiRoutes.Native.Entries] = StampsOf(V4RecordKind.Glucose),
            [ApplicationConstants.ApiRoutes.Native.Treatments] = StampsOf(V4RecordKind.Treatment, V4RecordKind.StateSpan),
            [ApplicationConstants.ApiRoutes.Native.Profile] = [.. StampsOf(V4RecordKind.Profile), RemoteControlChangedAt],
            [ApplicationConstants.ApiRoutes.Native.DeviceStatus] =
                [.. StampsOf(V4RecordKind.DeviceStatus), (db, ct) => NewestStamp(db.DeviceStatusExtras, ct)],
        };

    private static readonly Dictionary<RecordType, DeduplicatedTable> ByRecordType =
        Deduplicated.ToDictionary(t => t.RecordType);

    private static readonly Dictionary<Type, RecordType> RecordTypes =
        All.Where(t => t.Deduplication is not null).ToDictionary(t => t.Entity, t => t.Deduplication!.RecordType);

    private static readonly Dictionary<RecordType, Type> EntitiesByRecordType =
        All.Where(t => t.Deduplication is not null).ToDictionary(t => t.Deduplication!.RecordType, t => t.Entity);

    private static readonly Dictionary<RecordType, Type> ModelsByRecordType =
        All.Where(t => t.Deduplication is not null).ToDictionary(t => t.Deduplication!.RecordType, t => t.Model);

    /// <summary>The deduplicated table of <paramref name="recordType"/>, or null for a value outside the enum.</summary>
    internal static DeduplicatedTable? Of(RecordType recordType) => ByRecordType.GetValueOrDefault(recordType);

    /// <summary>The entity type the rows linked under <paramref name="recordType"/> are stored as.</summary>
    internal static Type EntityOf(RecordType recordType) => EntitiesByRecordType[recordType];

    /// <summary>The model type the rows linked under <paramref name="recordType"/> are served as.</summary>
    internal static Type ModelOf(RecordType recordType) => ModelsByRecordType[recordType];

    /// <summary>The record type rows of <paramref name="entity"/> are linked under, or null.</summary>
    internal static RecordType? RecordTypeOf(Type entity) =>
        RecordTypes.TryGetValue(entity, out var recordType) ? recordType : null;

    /// <summary>The tables of the given kinds, in declaration order.</summary>
    internal static IReadOnlyList<V4RecordTable> OfKind(params V4RecordKind[] kinds) =>
        [.. All.Where(t => kinds.Contains(t.Kind))];

    private static readonly HashSet<Type> Entities = [.. All.Select(t => t.Entity)];

    private static readonly Dictionary<Type, TimedRecordTable> TimedByEntity =
        All.Where(t => t.Timed is not null).ToDictionary(t => t.Entity, t => t.Timed!);

    /// <summary>The event time of <typeparamref name="T"/>, which has to be a table of <see cref="All"/> that carries one.</summary>
    internal static Expression<Func<T, DateTime>> EventTimeOf<T>()
        where T : class, ITenantScoped, ISoftDeletable, IIdentified, IWriterStamped =>
        TimedByEntity.TryGetValue(typeof(T), out var timed)
            ? ((TimedRecordTable<T>)timed).EventTime
            : throw new InvalidOperationException($"{typeof(T).Name} is not a record table with an event time.");

    private static readonly Dictionary<Type, Type> ModelsByEntity = All.ToDictionary(t => t.Entity, t => t.Model);

    /// <summary>The model the rows of <paramref name="entity"/> are read as, or null when it is not a record table.</summary>
    internal static Type? ModelOf(Type entity) => ModelsByEntity.GetValueOrDefault(entity);

    /// <summary>The property of <paramref name="entity"/> that holds its event time.</summary>
    internal static string EventTimeNameOf(Type entity) =>
        TimedByEntity.TryGetValue(entity, out var timed)
            ? timed.EventTimeName
            : throw new InvalidOperationException($"{entity.Name} is not a record table with an event time.");

    private static readonly Dictionary<Type, string> MillsByEntity =
        All.Where(t => t.MillsName is not null).ToDictionary(t => t.Entity, t => t.MillsName!);

    /// <summary>The property of <paramref name="entity"/> that holds its time as Unix milliseconds, or null when it has an event time.</summary>
    internal static string? MillsNameOf(Type entity) => MillsByEntity.GetValueOrDefault(entity);

    private static readonly HashSet<string> RowStamps =
    [
        nameof(ISystemCreated.SysCreatedAt),
        nameof(ISystemTimestamped.SysUpdatedAt),
        nameof(IEntityCreated.CreatedAt),
        nameof(IEntityTimestamped.UpdatedAt),
        nameof(ISoftDeletable.DeletedAt),
        NocturneDbContext.ReleasedDeleteAtProperty,
    ];

    private static readonly ConcurrentDictionary<IEntityType, string[]> RecordTimes = new();

    /// <summary>
    /// The columns of <paramref name="entity"/> that say when its record happened, none for a type that
    /// is not one of <see cref="All"/>: every <see cref="DateTime"/> column but the stamps of when its row
    /// was written, changed and deleted.
    /// </summary>
    /// <remarks>
    /// The legacy APIs name a record by its Unix milliseconds and find it again by that instant, so a
    /// record time is stored at the millisecond (<see cref="RecordTime.AtMillisecond"/>). The row
    /// stamps keep the microsecond of <see cref="NocturneDbContext.AtStoredPrecision"/>, so a new stamp of
    /// the row's own life goes in <see cref="RowStamps"/>.
    /// </remarks>
    internal static IReadOnlyList<string> RecordTimesOf(IEntityType entity) =>
        RecordTimes.GetOrAdd(entity, static type => Entities.Contains(type.ClrType)
            ? [.. type.GetProperties()
                .Where(p => (p.ClrType == typeof(DateTime) || p.ClrType == typeof(DateTime?)) && !RowStamps.Contains(p.Name))
                .Select(p => p.Name)]
            : []);

    /// <summary>
    /// Cuts the record times (<see cref="RecordTimesOf"/>) of the row <paramref name="entry"/> tracks to
    /// <see cref="RecordTime.AtMillisecond"/>. A time that, cut, is the one stored is no longer modified, so
    /// a record sent again below the millisecond writes nothing.
    /// </summary>
    /// <remarks>
    /// It writes through the entry, which a save with change detection off still sees, and it may run before
    /// or after change detection.
    /// </remarks>
    internal static void CutRecordTimes(EntityEntry entry)
    {
        foreach (var name in RecordTimesOf(entry.Metadata))
        {
            var property = entry.Property(name);
            if (property.CurrentValue is not DateTime time || time.Ticks % TimeSpan.TicksPerMillisecond == 0)
                continue;

            property.CurrentValue = RecordTime.AtMillisecond(time);
            if (entry.State is EntityState.Modified && Equals(property.OriginalValue, property.CurrentValue))
                property.IsModified = false;
        }
    }

    private static bool IsInOverview(V4RecordTable table) =>
        table.Kind is not (V4RecordKind.Profile or V4RecordKind.Activity) && !OutsideOverview.ContainsKey(table.Entity);

    private static TimedRecordTable TimedOf(V4RecordTable table) =>
        table.Timed ?? throw new InvalidOperationException($"{table.Entity.Name} is listed by its event time but has none.");

    private static IReadOnlyList<TimedRecordTable> TimedOrdered(IEnumerable<V4RecordTable> members, params Type[] order) =>
        [.. Ordered(members, order).Select(TimedOf)];

    private static IReadOnlyList<Func<NocturneDbContext, CancellationToken, Task<DateTime?>>> StampsOf(params V4RecordKind[] kinds) =>
        [.. OfKind(kinds).Select(t => t.LastModifiedAsync)];

    private static Task<DateTime?> RemoteControlChangedAt(NocturneDbContext db, CancellationToken ct) =>
        db.RemoteControlChanges.AsNoTracking().Select(c => (DateTime?)c.ChangedAt).FirstOrDefaultAsync(ct);

    private static Task<DateTime?> NewestStamp<T>(IQueryable<T> rows, CancellationToken ct)
        where T : class, ISystemTimestamped =>
        rows.IncludingDeleted().AsNoTracking()
            .OrderByDescending(e => e.SysUpdatedAt)
            .Select(e => (DateTime?)e.SysUpdatedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// <paramref name="members"/> in <paramref name="order"/>. Throws when the two name different
    /// tables, so a table whose facts put it in a list cannot be left out of that list's order.
    /// </summary>
    private static IReadOnlyList<V4RecordTable> Ordered(IEnumerable<V4RecordTable> members, params Type[] order)
    {
        var byEntity = members.ToDictionary(t => t.Entity);
        if (!byEntity.Keys.ToHashSet().SetEquals(order) || order.Length != byEntity.Count)
            throw new InvalidOperationException(
                $"The order names {string.Join(", ", order.Select(t => t.Name))} but the members are "
                + $"{string.Join(", ", byEntity.Keys.Select(t => t.Name))}.");
        return [.. order.Select(entity => byEntity[entity])];
    }

    private static V4RecordTable<T> TimeSeries<T>(
        string dataType, Type model, V4RecordKind kind, Expression<Func<NocturneDbContext, DbSet<T>>> set,
        Func<T, object> toModel, bool discovered = true, bool? byWriter = null)
        where T : class, ITenantScoped, ISoftDeletable, IIdentified, ISourcedEntity, IObservationTimestamped, ISystemTimestamped, IWriterStamped =>
        new(dataType, model, kind, set, toModel, SourceFilter.For<T>, SourceFilter.Parts<T>, SourceFilter.KeyedBy<T>, e => e.DataSource,
            e => e.Timestamp, NewestStamp, discovered ? TimeSeriesBuckets : null, byWriter ?? discovered ? TimeSeriesWriterBuckets : null);

    // Stryker disable once String : a correlation's text is empty or 36 characters, so without the separator no two keys a real store gives would meet
    private static V4RecordTable<T> Profile<T>(
        Type model, Expression<Func<NocturneDbContext, DbSet<T>>> set, Func<T, object> toModel)
        where T : class, IProfileScopedEntity, ISystemTimestamped, IWriterStamped =>
        new V4RecordTable<T>(SourceDataTypes.Profiles, model, V4RecordKind.Profile, set, toModel, SourceFilter.For<T>, SourceFilter.Parts<T>,
            SourceFilter.KeyedBy<T>, e => e.DataSource, e => e.Timestamp, NewestStamp, buckets: null, writerBuckets: null)
            .CountedBy(e => e.LegacyId ?? e.CorrelationId.ToString() + ":" + e.ProfileName);

    private static V4RecordTable<T> LinkedAs<T>(
        this V4RecordTable<T> table, RecordType recordType, Func<T, MatchCriteria> criteria,
        Expression<Func<T, bool>>? neverServed = null)
        where T : class, ITenantScoped, ISoftDeletable, ILegacyIdentified, IDuplicateFlagged, ISystemTimestamped, IWriterStamped =>
        table.WithDeduplication(t => new DeduplicatedTable<T>(
            recordType, t, e => e.SysCreatedAt, criteria, spanEnd: null,
            DuplicateGroupPrimaries.ByUpdate, DuplicateGroupPrimaries.Touch, neverServed));

    /// <summary>
    /// The property <paramref name="member"/> reads. One query shape serves every entity type, so a
    /// column arrives as a property name rather than an expression to compose into it.
    /// </summary>
    internal static string MemberName<TEntity, TValue>(Expression<Func<TEntity, TValue>> member) =>
        member.Body is MemberExpression access
            ? access.Member.Name
            : throw new ArgumentException(
                "The expression must be a simple member access (e => e.Timestamp): the query reads "
                + "that property by name.",
                nameof(member));

    private static SourceHandle HandleOf(bool fromDataSource) =>
        fromDataSource ? SourceHandle.DataSource : SourceHandle.Device;

    private static async Task<List<SourceBucket>> TimeSeriesBuckets<T>(
        string type, IQueryable<T> rows, DateTime windowStart, DateTime last24HoursDate, CancellationToken ct)
        where T : class, ISourcedEntity, IObservationTimestamped
    {
        var stats = await rows
            .Where(e => e.Timestamp >= windowStart)
            .GroupBy(e => e.DataSource ?? e.Device)
            .Select(g => new
            {
                Key = g.Key,
                FromDataSource = g.Max(x => x.DataSource) != null,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.Timestamp >= last24HoursDate),
                Latest = g.Max(x => x.Timestamp),
                Oldest = (DateTime?)g.Min(x => x.Timestamp),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new SourceBucket(
                type, s.Key, s.Count, s.Count24H, s.Latest, s.Oldest, HandleOf(s.FromDataSource)))
            .ToList();
    }

    private static async Task<List<SourceBucket>> BodyWeightBuckets(
        string type, IQueryable<BodyWeightEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct)
    {
        var fromMills = new DateTimeOffset(windowStart, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var last24HoursMills = new DateTimeOffset(last24HoursDate, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var stats = await rows
            .Where(e => e.Mills >= fromMills)
            .GroupBy(e => e.DataSource ?? e.Device)
            .Select(g => new
            {
                Key = g.Key,
                FromDataSource = g.Max(x => x.DataSource) != null,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.Mills >= last24HoursMills),
                Latest = g.Max(x => x.Mills),
                Oldest = g.Min(x => x.Mills),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new SourceBucket(
                type, s.Key, s.Count, s.Count24H, s.Latest.ToUtcDateTime(), s.Oldest.ToUtcDateTime(), HandleOf(s.FromDataSource)))
            .ToList();
    }

    private static async Task<List<SourceBucket>> SystemEventBuckets(
        string type, IQueryable<SystemEventEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct) =>
        [.. (await SystemEventWriterBuckets(type, rows, windowStart, last24HoursDate, ct))
            .GroupBy(b => b.DataSource)
            .Select(g => new SourceBucket(
                type, g.Key, g.Sum(b => b.Count), g.Sum(b => b.CountLast24Hours), g.Max(b => b.Latest), g.Min(b => b.Oldest),
                HandleOf(fromDataSource: true)))];

    private static async Task<List<WriterBucket>> SystemEventWriterBuckets(
        string type, IQueryable<SystemEventEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct)
    {
        var fromMills = new DateTimeOffset(windowStart, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var last24HoursMills = new DateTimeOffset(last24HoursDate, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var stats = await rows
            .Where(e => e.Mills >= fromMills)
            .GroupBy(e => new { e.WriterGrantId, e.Source })
            .Select(g => new
            {
                g.Key.WriterGrantId,
                g.Key.Source,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.Mills >= last24HoursMills),
                Latest = g.Max(x => x.Mills),
                Oldest = g.Min(x => x.Mills),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new WriterBucket(
                type, s.WriterGrantId, s.Source, null, s.Count, s.Count24H, s.Latest.ToUtcDateTime(), s.Oldest.ToUtcDateTime()))
            .ToList();
    }

    private static async Task<List<WriterBucket>> TimeSeriesWriterBuckets<T>(
        string type, IQueryable<T> rows, DateTime windowStart, DateTime last24HoursDate, CancellationToken ct)
        where T : class, ISourcedEntity, IObservationTimestamped, IWriterStamped
    {
        var stats = await rows
            .Where(e => e.Timestamp >= windowStart)
            .GroupBy(e => new { e.WriterGrantId, e.DataSource, e.Device })
            .Select(g => new
            {
                g.Key.WriterGrantId,
                g.Key.DataSource,
                g.Key.Device,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.Timestamp >= last24HoursDate),
                Latest = g.Max(x => x.Timestamp),
                Oldest = g.Min(x => x.Timestamp),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new WriterBucket(
                type, s.WriterGrantId, s.DataSource, s.Device, s.Count, s.Count24H, s.Latest, s.Oldest))
            .ToList();
    }

    private static async Task<List<WriterBucket>> BodyWeightWriterBuckets(
        string type, IQueryable<BodyWeightEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct)
    {
        var fromMills = new DateTimeOffset(windowStart, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var last24HoursMills = new DateTimeOffset(last24HoursDate, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var stats = await rows
            .Where(e => e.Mills >= fromMills)
            .GroupBy(e => new { e.WriterGrantId, e.DataSource, e.Device })
            .Select(g => new
            {
                g.Key.WriterGrantId,
                g.Key.DataSource,
                g.Key.Device,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.Mills >= last24HoursMills),
                Latest = g.Max(x => x.Mills),
                Oldest = g.Min(x => x.Mills),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new WriterBucket(
                type, s.WriterGrantId, s.DataSource, s.Device, s.Count, s.Count24H,
                s.Latest.ToUtcDateTime(), s.Oldest.ToUtcDateTime()))
            .ToList();
    }

    private static async Task<List<WriterBucket>> StateSpanWriterBuckets(
        string type, IQueryable<StateSpanEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct)
    {
        var stats = await rows
            .Where(s => s.StartTimestamp >= windowStart)
            .GroupBy(s => new { s.WriterGrantId, s.Source })
            .Select(g => new
            {
                g.Key.WriterGrantId,
                g.Key.Source,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.StartTimestamp >= last24HoursDate),
                Latest = g.Max(x => x.StartTimestamp),
                Oldest = g.Min(x => x.StartTimestamp),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new WriterBucket(
                type, s.WriterGrantId, null, s.Source, s.Count, s.Count24H, s.Latest, s.Oldest))
            .ToList();
    }

    private static Expression<Func<SystemEventEntity, bool>> AlarmsFrom(string source) => e => e.Source == source;

    /// <summary>The spans <paramref name="source"/> names, by the form of it a span stores.</summary>
    internal static Expression<Func<StateSpanEntity, bool>> SpansFrom(string source)
    {
        var stored = StateSpan.StoredSource(source);
        return s => s.Source == stored;
    }

    // StateSpan records one undifferentiated origin: its writers populate Source from the
    // reported device string (DeviceStatusDecomposer) or from the row's data source, falling back
    // to the entering party (TreatmentDecomposer). It therefore names neither handle in
    // particular and contributes no evidence about which one its bucket's key is.
    private static async Task<List<SourceBucket>> StateSpanBuckets(
        string type, IQueryable<StateSpanEntity> rows, DateTime windowStart, DateTime last24HoursDate,
        CancellationToken ct)
    {
        var stats = await rows
            .Where(s => s.StartTimestamp >= windowStart)
            .GroupBy(s => s.Source)
            .Select(g => new
            {
                Key = g.Key,
                Count = g.LongCount(),
                Count24H = g.Count(x => x.StartTimestamp >= last24HoursDate),
                Latest = g.Max(x => x.StartTimestamp),
                Oldest = (DateTime?)g.Min(x => x.StartTimestamp),
            })
            .ToListAsync(ct);

        return stats
            .Select(s => new SourceBucket(type, s.Key, s.Count, s.Count24H, s.Latest, s.Oldest, null))
            .ToList();
    }
}

/// <summary>One table of <see cref="V4RecordTables"/>: its facts, and its reads and writes by source.</summary>
internal abstract class V4RecordTable(Type entity, string name, string dataType, Type model, V4RecordKind kind)
{
    public Type Entity { get; } = entity;

    /// <summary>The context's <c>DbSet</c> property, reported as the table's deduplication phase.</summary>
    public string Name { get; } = name;

    /// <summary>The <see cref="SourceDataTypes"/> key its rows are counted under.</summary>
    public string DataType { get; } = dataType;

    /// <summary>The model type the table's rows are served as, which a write to it reports.</summary>
    public Type Model { get; } = model;

    public V4RecordKind Kind { get; } = kind;

    /// <summary>Whether <see cref="V4RecordTable{T}.Described"/> hides the table from a share.</summary>
    public abstract bool PartlyShared { get; }

    /// <summary>The table read by its rows' event time, or null when its rows carry none.</summary>
    public abstract TimedRecordTable? Timed { get; }

    /// <summary>The property that holds the rows' time as Unix milliseconds, for a table with no event time.</summary>
    public abstract string? MillsName { get; }

    /// <summary>
    /// The newest <c>SysUpdatedAt</c>, deleted rows included.
    /// </summary>
    public abstract Func<NocturneDbContext, CancellationToken, Task<DateTime?>> LastModifiedAsync { get; }

    /// <summary>How deduplication reads and writes the table, or null when it links none of its rows.</summary>
    public DeduplicatedTable? Deduplication { get; protected set; }

    /// <summary>The buckets discovery groups the table into, none for a table discovery does not list.</summary>
    public abstract Task<List<SourceBucket>> BucketsAsync(
        NocturneDbContext db, DateTime windowStart, DateTime last24HoursDate, CancellationToken ct);

    /// <summary>
    /// The buckets connections are listed by, none for a table that is a part of another's record; with
    /// <paramref name="shownOnly"/>, of the rows a read shows (<see cref="V4RecordTable{T}.Shown"/>).
    /// </summary>
    public abstract Task<List<WriterBucket>> WriterBucketsAsync(
        NocturneDbContext db, DateTime windowStart, DateTime last24HoursDate, bool shownOnly, CancellationToken ct);

    /// <summary>
    /// The last <paramref name="limit"/> rows of <paramref name="origin"/> that were stored from
    /// <paramref name="arrivedSince"/> on, the last stored first, hidden ones too.
    /// </summary>
    public abstract Task<IReadOnlyList<ArrivedRecord>> LatestArrivalsAsync(
        NocturneDbContext db, RecordOrigin origin, ReadableRecords readable, DateTime arrivedSince, int limit, CancellationToken ct);

    /// <summary>Whether a row's source column equals <paramref name="source"/> exactly.</summary>
    public abstract Task<bool> HoldsDataSourceAsync(NocturneDbContext db, string source, CancellationToken ct);

    /// <summary>The rows the source owns, or those of them timed from <paramref name="since"/> on.</summary>
    public abstract Task<long> CountAsync(
        NocturneDbContext db, string source, CancellationToken ct, DateTime? since = null);

    /// <summary>The source's latest event time, or null when it owns no row.</summary>
    public abstract Task<DateTime?> LatestAsync(NocturneDbContext db, string source, CancellationToken ct);

    /// <summary>
    /// The key of the record each row a <see cref="RecordSelector"/> names, from a time on when one is
    /// given, is a part of, for a table whose
    /// rows are parts of a record that other tables of its <see cref="DataType"/> hold parts of, or null
    /// for a table counted by its rows. A profile store becomes five rows that share a legacy id, or, when
    /// written natively, a correlation and a store name.
    /// </summary>
    public Func<NocturneDbContext, RecordSelector, DateTime?, IQueryable<string>>? RecordKeys { get; protected set; }

    /// <summary>Whether any row the source owns is live, read as a source's rows are read.</summary>
    public abstract Task<bool> HoldsOwnedRowAsync(NocturneDbContext db, string source, CancellationToken ct);

    /// <summary>
    /// Whether the table holds a live row <paramref name="source"/> owns, as tests within a query that yields the
    /// source: one for each handle, so that each is read off that handle's index.
    /// </summary>
    public abstract IEnumerable<Expression> HoldsOwnedRow(NocturneDbContext db, Expression source);

    /// <summary>
    /// Soft-deletes the rows <paramref name="selector"/> names, under its <see cref="RecordSelector.Scope"/>, and
    /// claims those a sync had deleted (<see cref="AuditedBulkDeleteExtensions.ClaimHiddenDeletesAsync{T}"/>), which are not counted.
    /// <paramref name="reopened"/> is as <see cref="AuditedBulkDeleteExtensions.AuditedSoftDeleteAsync{T}"/> takes it.
    /// </summary>
    public abstract Task<int> SoftDeleteAsync(
        NocturneDbContext db, RecordSelector selector, IAuditContext? audit, ISet<Guid> reopened, CancellationToken ct);

    /// <summary>
    /// The live rows <paramref name="selector"/> names that start from <paramref name="since"/> on, or have an end after
    /// <paramref name="now"/>, or can have one and have none.
    /// </summary>
    public abstract Task<List<Guid>> CurrentAsync(
        NocturneDbContext db, RecordSelector selector, DateTime since, DateTime now, CancellationToken ct);

    /// <summary>How many of the live rows <paramref name="selector"/> names hold a person's edit.</summary>
    public abstract Task<int> CountEditedAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct);

    /// <summary>
    /// The live rows <paramref name="selector"/> names that write-back sent or began to, as models: those a person edited,
    /// and of the others those from <paramref name="since"/> on. None for a table that deduplication does not read.
    /// </summary>
    public abstract Task<IReadOnlyList<object>> WrittenBackAsync(
        NocturneDbContext db, RecordSelector selector, DateTime since, CancellationToken ct);

    /// <summary>How many of the rows <paramref name="selector"/> names a person deleted.</summary>
    public abstract Task<int> CountDeletedByPersonAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct);

    /// <summary>Whether <paramref name="selector"/> names any live row.</summary>
    public abstract Task<bool> HoldsAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct);

    /// <summary>The UTC days on which the source has a live row stored under an id that starts with <paramref name="idPrefix"/>.</summary>
    public abstract Task<List<DateTime>> DaysOfIdsAsync(NocturneDbContext db, string source, string idPrefix, CancellationToken ct);

    /// <summary>Releases the user tombstones of the rows <paramref name="selector"/> names.</summary>
    public abstract Task<int> AllowReimportAsync(
        NocturneDbContext db, RecordSelector selector, IAuditContext? audit, CancellationToken ct);

    /// <summary>
    /// Hard-deletes the source's rows, soft-deleted ones included (<see cref="PurgeExtensions"/>).
    /// <paramref name="reopened"/> is as <see cref="AuditedBulkDeleteExtensions.AuditedSoftDeleteAsync{T}"/> takes it.
    /// </summary>
    public abstract Task<int> PurgeAsync(NocturneDbContext db, string source, ISet<Guid> reopened, CancellationToken ct);
}

/// <inheritdoc cref="V4RecordTable"/>
/// <remarks>
/// <c>ownedBy</c> selects the rows a source owns and <c>ownedParts</c> the same rows as disjoint parts,
/// which a read unions (<see cref="SourceFilter.Parts{TEntity}"/>); the first is the part an index
/// leading on the source column serves. <c>keyedBy</c> selects the rows the connections list groups under one key
/// (<see cref="SourceFilter.KeyedBy{TEntity}"/>). <c>source</c> is the column a row's source is read from.
/// <c>eventTime</c> is when a row's event happened, null for a table read by its Unix milliseconds
/// alone, and <c>newestStamp</c> reads the newest <c>SysUpdatedAt</c>, null for a table that keeps none.
/// </remarks>
internal sealed class V4RecordTable<T> : V4RecordTable
    where T : class, ITenantScoped, ISoftDeletable, IIdentified, IWriterStamped
{
    private readonly Func<string, Expression<Func<T, bool>>> _ownedBy;
    private readonly Func<string, IReadOnlyList<Expression<Func<T, bool>>>> _ownedParts;
    private readonly Func<string, IQueryable<T>, DateTime, DateTime, CancellationToken, Task<List<SourceBucket>>>? _buckets;
    private readonly Func<string, IQueryable<T>, DateTime, DateTime, CancellationToken, Task<List<WriterBucket>>>? _writerBuckets;
    private readonly Func<string, Expression<Func<T, bool>>> _keyedBy;
    private Expression<Func<T, bool>>? _shownOnly;
    private Func<T, bool>? _isShown;
    private Func<ReadableRecords, Expression<Func<T, bool>>>? _readableWhere;
    private Expression<Func<T, long>>? _mills;
    private Func<T, long>? _millsOf;
    private Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> _sourced = (rows, _) => rows;
    private Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> _attributed = (rows, _) => rows;
    private Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> _held = (rows, _) => rows;
    private bool _holdsAll = true;
    private Func<IQueryable<T>, NocturneDbContext, IQueryable<T>>? _discovered;

    public V4RecordTable(
        string dataType,
        Type model,
        V4RecordKind kind,
        Expression<Func<NocturneDbContext, DbSet<T>>> set,
        Func<T, object> toModel,
        Func<string, Expression<Func<T, bool>>> ownedBy,
        Func<string, IReadOnlyList<Expression<Func<T, bool>>>> ownedParts,
        Func<string, Expression<Func<T, bool>>> keyedBy,
        Expression<Func<T, string?>> source,
        Expression<Func<T, DateTime>>? eventTime,
        Func<IQueryable<T>, CancellationToken, Task<DateTime?>>? newestStamp,
        Func<string, IQueryable<T>, DateTime, DateTime, CancellationToken, Task<List<SourceBucket>>>? buckets,
        Func<string, IQueryable<T>, DateTime, DateTime, CancellationToken, Task<List<WriterBucket>>>? writerBuckets)
        : base(typeof(T), V4RecordTables.MemberName(set), dataType, model, kind)
    {
        Set = set.Compile();
        Source = source;
        _ownedBy = ownedBy;
        _ownedParts = ownedParts;
        _keyedBy = keyedBy;
        ToModel = toModel;
        _buckets = buckets;
        _writerBuckets = writerBuckets;
        TimedTable = eventTime is null ? null : new TimedRecordTable<T>(this, eventTime);
        LastModifiedAsync = newestStamp is null
            ? (_, _) => throw new InvalidOperationException($"{typeof(T).Name} keeps no update stamp.")
            : (db, ct) => newestStamp(Described(db), ct);
    }

    public Func<NocturneDbContext, DbSet<T>> Set { get; }

    /// <summary>A row as the model it is served as.</summary>
    public Func<T, object> ToModel { get; }

    /// <summary>
    /// Counts the table's rows by the record <paramref name="recordKey"/> names, together with the other
    /// tables of its <see cref="V4RecordTable.DataType"/> that do.
    /// </summary>
    public V4RecordTable<T> CountedBy(Expression<Func<T, string>> recordKey)
    {
        RecordKeys = (db, selector, since) => Since(Selected(db, selector), since).Select(recordKey);
        return this;
    }

    /// <summary>Times the rows by <paramref name="mills"/>, for a table whose rows carry no event time.</summary>
    public V4RecordTable<T> ReadByMills(Expression<Func<T, long>> mills)
    {
        _mills = mills;
        _millsOf = mills.Compile();
        return this;
    }

    public override string? MillsName => _mills is null ? null : V4RecordTables.MemberName(_mills);

    private IQueryable<T> Since(IQueryable<T> rows, DateTime? since)
    {
        if (since is not { } from)
            return rows;

        if (_mills is null)
        {
            var time = V4RecordTables.MemberName(ReadByEventTime.EventTime);
            return rows.Where(e => EF.Property<DateTime>(e, time) >= from);
        }

        var mills = MillsName!;
        var fromMills = new DateTimeOffset(from, TimeSpan.Zero).ToUnixTimeMilliseconds();
        return rows.Where(e => EF.Property<long>(e, mills) >= fromMills);
    }

    private TimedRecordTable<T> ReadByEventTime =>
        TimedTable ?? throw new InvalidOperationException($"{typeof(T).Name} has neither an event time nor mills to read by.");

    public Expression<Func<T, string?>> Source { get; }

    public TimedRecordTable<T>? TimedTable { get; }

    public override TimedRecordTable? Timed => TimedTable;

    public override Func<NocturneDbContext, CancellationToken, Task<DateTime?>> LastModifiedAsync { get; }

    /// <summary>
    /// Links the table into deduplication, which reads rows by their event time. Throws while the
    /// registry initialises for a table whose rows carry none.
    /// </summary>
    public V4RecordTable<T> WithDeduplication(Func<TimedRecordTable<T>, DeduplicatedTable> deduplication)
    {
        Deduplication = deduplication(
            TimedTable ?? throw new InvalidOperationException($"{typeof(T).Name} has no event time to deduplicate by."));
        return this;
    }

    /// <summary>
    /// Narrows <see cref="Shown"/> to the rows <paramref name="shown"/> keeps, for a table whose reads drop more than
    /// duplicate copies.
    /// </summary>
    public V4RecordTable<T> ShowingOnly(Expression<Func<T, bool>> shown)
    {
        _shownOnly = shown;
        _isShown = shown.Compile();
        return this;
    }

    /// <summary>Leaves the rows out that <paramref name="held"/> does not keep, for a set whose other rows are parts of other records.</summary>
    public V4RecordTable<T> Holding(Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> held)
    {
        (_held, _holdsAll) = (held, false);
        return this;
    }

    private IQueryable<T> Rows(NocturneDbContext db) => _held(Set(db), db);

    /// <summary>
    /// Reads the buckets over <paramref name="rows"/> in place of the rows <see cref="Holding"/> keeps, for rows whose
    /// status another table counts that has no buckets.
    /// </summary>
    public V4RecordTable<T> DiscoveredIn(Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> rows)
    {
        _discovered = rows;
        return this;
    }

    /// <summary>
    /// For a table that withholds the source of some rows from some readers: <paramref name="sourced"/> gives the rows
    /// with no source where it is withheld, for the counts by source, and <paramref name="attributed"/> leaves those
    /// rows out, for the reads of one source's rows. The writes by source reach every row.
    /// </summary>
    public V4RecordTable<T> WithholdingSources(
        Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> sourced,
        Func<IQueryable<T>, NocturneDbContext, IQueryable<T>> attributed)
    {
        (_sourced, _attributed) = (sourced, attributed);
        return this;
    }

    /// <summary>
    /// Lets a reader of the table see only the rows <paramref name="readable"/> keeps, for a table whose rows need
    /// different read scopes.
    /// </summary>
    public V4RecordTable<T> ReadableWhere(Func<ReadableRecords, Expression<Func<T, bool>>> readable)
    {
        _readableWhere = readable;
        return this;
    }

    /// <summary>
    /// The rows a read shows: none deduplication marked a copy of another
    /// (<see cref="ReadVisibilityFilter.ExcludeDuplicatesWhereFlagged{TEntity}"/>), and only those
    /// <see cref="ShowingOnly"/> keeps.
    /// </summary>
    public IQueryable<T> Shown(NocturneDbContext db)
    {
        var rows = Rows(db).ExcludeDuplicatesWhereFlagged();
        return _shownOnly is null ? rows : rows.Where(_shownOnly);
    }

    /// <summary>
    /// The rows whose source, number and change times the reader of <paramref name="db"/> may learn. None of a
    /// table in <see cref="ShareDataCategories.PartlySharedTables"/> for a share, which is served the bounds and kind
    /// of its rows and nothing else.
    /// </summary>
    public IQueryable<T> Described(NocturneDbContext db) =>
        db.IsShareContext && PartlyShared ? Rows(db).Where(_ => false) : _sourced(Rows(db), db);

    public override bool PartlyShared => IsPartlyShared;

    private static readonly bool IsPartlyShared =
        typeof(T).GetCustomAttribute<TableAttribute>() is { } table && ShareDataCategories.SharedRowsFor(table.Name) is not null;

    public IQueryable<T> Owned(NocturneDbContext db, string by) => Rows(db).Where(_ownedBy(by));

    /// <summary>
    /// The rows of <see cref="Owned"/> whose source the reader may know (<see cref="WithholdingSources"/>), as disjoint
    /// parts, each read off its own index.
    /// </summary>
    public IReadOnlyList<IQueryable<T>> OwnedParts(NocturneDbContext db, string by) =>
        [.. _ownedParts(by).Select(part => _attributed(Rows(db), db).Where(part))];

    /// <summary>What a read of the source's rows covers: <see cref="OwnedParts"/> unioned.</summary>
    public IQueryable<T> ReadOwned(NocturneDbContext db, string by) =>
        OwnedParts(db, by).Aggregate(Queryable.Concat);

    /// <summary>The rows <paramref name="selector"/> names, a source's read as <see cref="ReadOwned"/> reads them.</summary>
    public IQueryable<T> Selected(NocturneDbContext db, RecordSelector selector) =>
        Rows(db).Selected(selector, _ownedParts);

    /// <summary>
    /// The rows <paramref name="selector"/> names, tested on each row, for a query correlated with
    /// another row: a union of <see cref="OwnedParts"/> there would be rebuilt for every row it is tested for.
    /// </summary>
    public IQueryable<T> SelectedPerRow(NocturneDbContext db, RecordSelector selector) =>
        Rows(db).Where(SourceFilter.For(selector, _ownedBy));

    public override Task<List<SourceBucket>> BucketsAsync(
        NocturneDbContext db, DateTime windowStart, DateTime last24HoursDate, CancellationToken ct) =>
        _buckets is null
            ? Task.FromResult(new List<SourceBucket>())
            : _buckets(DataType, _sourced(_discovered?.Invoke(Set(db), db) ?? Rows(db), db), windowStart, last24HoursDate, ct);

    public override Task<List<WriterBucket>> WriterBucketsAsync(
        NocturneDbContext db, DateTime windowStart, DateTime last24HoursDate, bool shownOnly, CancellationToken ct) =>
        _writerBuckets is null
            ? Task.FromResult(new List<WriterBucket>())
            : _writerBuckets(DataType, _sourced(_discovered?.Invoke(Set(db), db) ?? (shownOnly ? Shown(db) : Rows(db)), db), windowStart, last24HoursDate, ct);

    /// <remarks>
    /// A row is never updated before it is inserted, so the bound on <c>SysUpdatedAt</c> drops no row. It is there
    /// for the index: <c>(tenant_id, sys_updated_at, id)</c> then reads only what changed since. A table without that
    /// index has one on <c>(tenant_id, sys_created_at)</c>.
    /// </remarks>
    public override async Task<IReadOnlyList<ArrivedRecord>> LatestArrivalsAsync(
        NocturneDbContext db, RecordOrigin origin, ReadableRecords readable, DateTime arrivedSince, int limit, CancellationToken ct)
    {
        var rows = _attributed(Rows(db).AsNoTracking(), db);
        if (_readableWhere is not null)
            rows = rows.Where(_readableWhere(readable));

        rows = origin switch
        {
            RecordOrigin.Credentials c => rows.Where(SourceFilter.WrittenBy<T>(c.GrantIds)),
            RecordOrigin.Handle h => rows.Where(_keyedBy(h.Key)).Where(e =>
                e.WriterGrantId == null
                || !db.OAuthGrants.Any(g => g.Id == e.WriterGrantId && OAuthGrantTypes.Connections.Contains(g.GrantType))),
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, null),
        };

        // The rows of one save share their stamp, so the time of the record decides which of a batch are the last.
        var time = _mills is null ? V4RecordTables.MemberName(ReadByEventTime.EventTime) : V4RecordTables.MemberName(_mills);
        var latest = await rows
            .Where(e => EF.Property<DateTime>(e, nameof(ISystemTimestamped.SysUpdatedAt)) >= arrivedSince
                && EF.Property<DateTime>(e, nameof(ISystemCreated.SysCreatedAt)) >= arrivedSince)
            .OrderByDescending(e => EF.Property<DateTime>(e, nameof(ISystemCreated.SysCreatedAt)))
            .ThenByDescending(e => EF.Property<object>(e, time))
            .ThenByDescending(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);

        return [.. latest.Select(e => new ArrivedRecord(e.Id, EventTimeOf(e), ArrivedAt(e), HiddenBy(e), ToModel(e)))];
    }

    private static DateTime ArrivedAt(T row) => ((ISystemCreated)row).SysCreatedAt;

    private DateTime EventTimeOf(T row) =>
        _millsOf is not null ? _millsOf(row).ToUtcDateTime() : ReadByEventTime.EventTimeOf(row);

    private RecordHiddenReason? HiddenBy(T row) =>
        row is IDuplicateFlagged { IsDuplicate: true } ? RecordHiddenReason.CopyOfAnother
        : _isShown?.Invoke(row) == false ? RecordHiddenReason.OtherStreamUsed
        : null;

    public override Task<bool> HoldsDataSourceAsync(NocturneDbContext db, string by, CancellationToken ct)
    {
        Expression<Func<string>> value = () => by;
        var matches = Expression.Lambda<Func<T, bool>>(Expression.Equal(Source.Body, value.Body), Source.Parameters);
        return _attributed(Rows(db), db).Where(matches).AnyAsync(ct);
    }

    public override Task<long> CountAsync(
        NocturneDbContext db, string by, CancellationToken ct, DateTime? since = null) =>
        Since(ReadOwned(db, by), since).LongCountAsync(ct);

    public override async Task<DateTime?> LatestAsync(NocturneDbContext db, string by, CancellationToken ct)
    {
        if (_mills is null)
            return await ReadByEventTime.EdgeAsync(db, by, latest: true, ct);

        var mills = MillsName!;
        return (await ReadOwned(db, by).MaxAsync(e => (long?)EF.Property<long>(e, mills), ct))?.ToUtcDateTime();
    }

    public override Task<bool> HoldsOwnedRowAsync(NocturneDbContext db, string by, CancellationToken ct) =>
        ReadOwned(db, by).AnyAsync(ct);

    /// <remarks>
    /// Each test asks for the first row of a range in the handle's order. For an <c>EXISTS</c> on an equality the
    /// planner expects a match early in the table, by how common the source is across the instance, and reads all of
    /// it when the tenant holds none.
    /// </remarks>
    public override IEnumerable<Expression> HoldsOwnedRow(NocturneDbContext db, Expression source)
    {
        yield return HoldsRowNamedBy(Source);
        if (typeof(ISourcedEntity).IsAssignableFrom(typeof(T)))
        {
            var row = Expression.Parameter(typeof(T), "e");
            yield return HoldsRowNamedBy(Expression.Lambda<Func<T, string?>>(
                Expression.Property(row, nameof(ISourcedEntity.Device)), row));
        }

        Expression HoldsRowNamedBy(Expression<Func<T, string?>> handle)
        {
            var order = Expression.Call(typeof(string), nameof(string.Compare), null, handle.Body, source);
            var named = Expression.Lambda<Func<T, bool>>(
                Expression.AndAlso(
                    Expression.GreaterThanOrEqual(order, Expression.Constant(0)),
                    Expression.LessThanOrEqual(order, Expression.Constant(0))),
                handle.Parameters);
            var rows = Expression.Call(
                typeof(Queryable), nameof(Queryable.Where), [typeof(T)], Rows(db).Expression, Expression.Quote(named));
            var ordered = Expression.Call(
                typeof(Queryable), nameof(Queryable.OrderBy), [typeof(T), typeof(string)], rows, Expression.Quote(handle));
            var names = Expression.Call(
                typeof(Queryable), nameof(Queryable.Select), [typeof(T), typeof(string)], ordered, Expression.Quote(handle));
            var first = Expression.Call(typeof(Queryable), nameof(Queryable.FirstOrDefault), [typeof(string)], names);
            return Expression.NotEqual(first, Expression.Constant(null, typeof(string)));
        }
    }

    /// <remarks>The claim runs first: a delete that then fails leaves live rows, by which the person finds the source again.</remarks>
    public override async Task<int> SoftDeleteAsync(
        NocturneDbContext db, RecordSelector selector, IAuditContext? audit, ISet<Guid> reopened, CancellationToken ct)
    {
        await db.ClaimHiddenDeletesAsync(Selected(db, selector), audit, selector.Scope, ct);
        return await DeleteWithholdingAsync(db, Selected(db, selector), audit, selector.Scope, reopened, ct);
    }

    /// <summary>Soft-deletes <paramref name="rows"/> and marks those v3 clients are not told of (<see cref="LoopRecords"/>).</summary>
    internal static async Task<int> DeleteWithholdingAsync(
        NocturneDbContext db, IQueryable<T> rows, IAuditContext? audit, string scope, ISet<Guid> reopened, CancellationToken ct)
    {
        if (!LoopRecords.Entities.Contains(typeof(T)))
            return await db.AuditedSoftDeleteAsync(rows, audit, scope, reopened: reopened, ct: ct);

        var (count, kept) = await db.ExecuteInTransactionJudgedByCommitAsync(
            token => DeleteMarkingAsync(db, rows, audit, scope, reopened, token), standsWithoutCheck: _ => false, ct: ct);
        await LoopRecords.WithholdCopiesAsync<T>(db, kept, CancellationToken.None);
        return count;
    }

    /// <summary>
    /// The part of <see cref="DeleteWithholdingAsync"/> its transaction holds, for a caller with one of its own, which calls
    /// <see cref="LoopRecords.WithholdCopiesAsync{T}"/> once that has committed.
    /// </summary>
    internal static async Task<(int Count, IReadOnlyList<Guid> Kept)> DeleteMarkingAsync(
        NocturneDbContext db, IQueryable<T> rows, IAuditContext? audit, string scope, ISet<Guid> reopened, CancellationToken ct)
    {
        var deleted = await db.SoftDeleteWithSummaryAsync(rows, audit, scope, DuplicateDelete.PromoteSurvivor, reopened, holds: false, ct);
        return (deleted.Count, await LoopRecords.WithholdAsync<T>(db, deleted.Entities, ct));
    }

    public override async Task<List<Guid>> CurrentAsync(
        NocturneDbContext db, RecordSelector selector, DateTime since, DateTime now, CancellationToken ct)
    {
        var rows = Selected(db, selector);
        if (rows is IQueryable<StateSpanEntity> spans)
            return await spans.Where(s => s.StartTimestamp >= since || s.EndTimestamp == null || s.EndTimestamp > now).Select(s => s.Id).ToListAsync(ct);
        if (rows is IQueryable<TempBasalEntity> temps)
            return await temps.Where(t => t.Timestamp >= since || t.EndTimestamp > now).Select(t => t.Id).ToListAsync(ct);

        var recent = await Since(rows, since).Select(e => EF.Property<Guid>(e, "Id")).ToListAsync(ct);
        if (rows is not IQueryable<ProfileActivationEntity> switches)
            return recent;

        var temporary = await switches.Where(a => a.Timestamp < since && a.RequestedDurationMs > 0)
            .Select(a => new { a.Id, a.Timestamp, a.RequestedDurationMs }).ToListAsync(ct);
        return [.. recent, .. temporary.Where(a => a.RequestedDurationMs > (now - a.Timestamp).TotalMilliseconds).Select(a => a.Id)];
    }

    public override Task<int> CountEditedAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct) =>
        typeof(IPersonEditedEntity).IsAssignableFrom(typeof(T))
            ? Selected(db, selector).CountAsync(e => EF.Property<string[]?>(e, nameof(IPersonEditedEntity.EditedFields)) != null, ct)
            : Task.FromResult(0);

    public override async Task<IReadOnlyList<object>> WrittenBackAsync(
        NocturneDbContext db, RecordSelector selector, DateTime since, CancellationToken ct)
    {
        if (!typeof(IWriteBackFingerprinted).IsAssignableFrom(typeof(T)) || Deduplication is null)
            return [];

        var time = V4RecordTables.MemberName(ReadByEventTime.EventTime);
        var written = Selected(db, selector)
            .Where(e => EF.Property<string?>(e, nameof(IWriteBackFingerprinted.WriteBackSentFingerprint)) != null);
        var ids = await (typeof(IPersonEditedEntity).IsAssignableFrom(typeof(T))
                ? written.Where(e => EF.Property<DateTime>(e, time) >= since
                    || EF.Property<string[]?>(e, nameof(IPersonEditedEntity.EditedFields)) != null)
                : written.Where(e => EF.Property<DateTime>(e, time) >= since))
            .Select(e => e.Id)
            .ToArrayAsync(ct);
        return await Deduplication.LiveModelsAsync(db, ids, ct);
    }

    public override Task<int> CountDeletedByPersonAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct) =>
        Selected(db, selector).IncludingDeleted()
            .CountAsync(e => e.DeletedAt != null && EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), ct);

    public override Task<bool> HoldsAsync(NocturneDbContext db, RecordSelector selector, CancellationToken ct) =>
        Selected(db, selector).AnyAsync(ct);

    public override async Task<List<DateTime>> DaysOfIdsAsync(NocturneDbContext db, string by, string idPrefix, CancellationToken ct)
    {
        var id = SourceFilter.RecordIdNameOf<T>();
        var named = ReadOwned(db, by).Where(e => EF.Property<string>(e, id).StartsWith(idPrefix));
        if (MillsName is { } mills)
            return [.. (await named.Select(e => EF.Property<long>(e, mills) / MillsPerDay).Distinct().ToListAsync(ct))
                .Select(day => (day * MillsPerDay).ToUtcDateTime())];

        var time = V4RecordTables.MemberName(ReadByEventTime.EventTime);
        return await named.Select(e => EF.Property<DateTime>(e, time).Date).Distinct().ToListAsync(ct);
    }

    private const long MillsPerDay = 24 * 60 * 60 * 1000;

    /// <remarks>Releases the blocks of the erased rows <paramref name="selector"/> names too (<see cref="RecreationBlockStore.ReleaseAsync{TEntity}"/>).</remarks>
    public override async Task<int> AllowReimportAsync(
        NocturneDbContext db, RecordSelector selector, IAuditContext? audit, CancellationToken ct)
    {
        var released = await db.AuditedAllowReimportAsync(Selected(db, selector), audit, selector.Scope, ct);
        await db.ReleaseAsync<T>(selector, ct);
        return released;
    }

    public override Task<int> PurgeAsync(NocturneDbContext db, string by, ISet<Guid> reopened, CancellationToken ct) =>
        _holdsAll
            ? Set(db).PurgeAsync(_ownedBy(by), reopened, ct)
            : throw new NotSupportedException($"A hard delete would take the rows of {Name} that the table leaves out too.");
}

/// <summary>
/// A <see cref="V4RecordTable"/> whose rows carry an event time: what a source's stats, its treatment
/// edges and the data overview read.
/// </summary>
internal abstract class TimedRecordTable(V4RecordTable table)
{
    public V4RecordTable Table { get; } = table;

    /// <summary>The property that holds the event time.</summary>
    public abstract string EventTimeName { get; }

    /// <summary>
    /// The source's count and the part of it from <paramref name="last24Hours"/> on, with its latest
    /// and oldest times, all from one read of its rows.
    /// </summary>
    public abstract Task<SourceTypeStats> ExtentAsync(
        NocturneDbContext db, string source, DateTime last24Hours, CancellationToken ct);

    /// <summary>The source's latest event time, or its oldest, or null when it owns no row.</summary>
    public abstract Task<DateTime?> EdgeAsync(NocturneDbContext db, string source, bool latest, CancellationToken ct);

    /// <summary>The table as the data overview reads it, attributed to its data source or not.</summary>
    public abstract IDataOverviewTable ToOverview(bool attributed);
}

/// <inheritdoc cref="TimedRecordTable"/>
internal sealed class TimedRecordTable<T>(V4RecordTable<T> table, Expression<Func<T, DateTime>> eventTime)
    : TimedRecordTable(table)
    where T : class, ITenantScoped, ISoftDeletable, IIdentified, IWriterStamped
{
    private readonly string _eventTimeName = V4RecordTables.MemberName(eventTime);

    public override string EventTimeName => _eventTimeName;

    public new V4RecordTable<T> Table => table;

    public Expression<Func<T, DateTime>> EventTime => eventTime;

    /// <summary>When the event of a row in memory happened.</summary>
    public Func<T, DateTime> EventTimeOf { get; } = eventTime.Compile();

    public override async Task<SourceTypeStats> ExtentAsync(
        NocturneDbContext db, string by, DateTime last24Hours, CancellationToken ct)
    {
        var name = _eventTimeName;
        var span = await table.ReadOwned(db, by)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.LongCount(),
                Last24H = g.Count(e => EF.Property<DateTime>(e, name) >= last24Hours),
                Latest = g.Max(e => (DateTime?)EF.Property<DateTime>(e, name)),
                Oldest = g.Min(e => (DateTime?)EF.Property<DateTime>(e, name)),
            })
            .FirstOrDefaultAsync(ct);
        return new SourceTypeStats(table.DataType, span?.Total ?? 0, span?.Last24H ?? 0, span?.Latest, span?.Oldest);
    }

    /// <remarks>
    /// Only the first part is read in time order, off the index its source column leads. A part read in
    /// time order with no index in that order is a walk of the tenant's rows by time until one matches,
    /// which for a source that holds none of them is every row. The group keeps PostgreSQL from turning
    /// the <c>max</c> or <c>min</c> over the union into that walk for every part.
    /// </remarks>
    public override Task<DateTime?> EdgeAsync(NocturneDbContext db, string by, bool latest, CancellationToken ct)
    {
        var name = _eventTimeName;
        IQueryable<DateTime?> Times(IQueryable<T> rows) => rows.Select(e => (DateTime?)EF.Property<DateTime>(e, name));

        var parts = table.OwnedParts(db, by);
        var nearest = (latest ? parts[0].OrderByDescending(eventTime) : parts[0].OrderBy(eventTime)).Take(1);
        var edges = parts.Skip(1).Select(Times).Aggregate(Times(nearest), Queryable.Concat).GroupBy(_ => 1);
        return (latest ? edges.Select(g => g.Max()) : edges.Select(g => g.Min())).FirstOrDefaultAsync(ct);
    }

    public override IDataOverviewTable ToOverview(bool attributed) =>
        new DataOverviewTable<T>(table.DataType, table.Described, eventTime, attributed ? table.Source : null);
}

/// <summary>
/// How deduplication reads and writes one table: the record info matching reads, and the duplicate
/// flag and primary stamp the group writes go through.
/// </summary>
internal abstract class DeduplicatedTable(RecordType recordType)
{
    public RecordType RecordType { get; } = recordType;

    /// <summary>The entity type of the table's rows.</summary>
    public abstract Type Entity { get; }

    /// <summary>Stamps promoted copies with the given instant.</summary>
    public abstract Func<NocturneDbContext, IReadOnlyList<Guid>, DateTime, CancellationToken, Task<int>> Touch { get; }

    /// <summary>
    /// A new full-run phase of the table. <see cref="LinkedRecordTypes.TypePhases"/> builds each once,
    /// after the registry has initialised, so the registry never calls into deduplication while it does.
    /// </summary>
    public abstract LinkedRecordTypes.TypePhase CreatePhase();

    public abstract Task<Dictionary<Guid, RecordInfo>> RecordInfoAsync(
        NocturneDbContext db, HashSet<Guid> ids, CancellationToken ct);

    public abstract Task<int> DeriveFlagsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct);

    public abstract IAsyncEnumerable<DisagreeingRow[]> DisagreeingPagesAsync(
        NocturneDbContext ctx, int pageSize, CancellationToken ct);

    public abstract Task<HashSet<Guid>> LiveIdsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct);

    /// <summary>The live rows of <paramref name="ids"/> as the models they are announced as.</summary>
    public abstract Task<IReadOnlyList<object>> LiveModelsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct);

    /// <summary>
    /// When each of <paramref name="ids"/> was stored and whether it is live and may be served, soft-deleted
    /// rows included: what a duplicate group's served identity is picked by (<see cref="DuplicateGroupServing.IdentityOf"/>).
    /// </summary>
    public abstract Task<Dictionary<Guid, GroupArrival>> ArrivalsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct);

    /// <summary>The source each of <paramref name="ids"/> names, soft-deleted rows included, as its link carries it.</summary>
    public abstract Task<Dictionary<Guid, string>> SourcesAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct);
}

/// <inheritdoc cref="DeduplicatedTable"/>
/// <remarks>
/// <c>createdAt</c> is the insert stamp <see cref="LinkedRecordTypes.SingletonLinkRetention"/> is
/// measured on. <c>spanEnd</c> is how a row ended, for a table of spans; every other row reads as the
/// default. <c>pages</c> is the walk <see cref="DuplicateGroupPrimaries.DisagreeingPagesAsync"/> takes
/// over the table, and <c>touch</c> stamps a promoted copy. <c>neverServed</c> names the live rows v1 and v3
/// never serve: such a row is neither a group's identity nor one of the copies the group is filled from.
/// </remarks>
internal sealed class DeduplicatedTable<T>(
    RecordType recordType,
    TimedRecordTable<T> timed,
    Expression<Func<T, DateTime>> createdAt,
    Func<T, MatchCriteria> criteria,
    Func<T, SpanEnd>? spanEnd,
    Func<NocturneDbContext, DbSet<T>, RecordType, int, CancellationToken, IAsyncEnumerable<DisagreeingRow[]>> pages,
    Func<IQueryable<T>, IReadOnlyList<Guid>, DateTime, CancellationToken, Task<int>> touch,
    Expression<Func<T, bool>>? neverServed = null)
    : DeduplicatedTable(recordType)
    where T : class, ITenantScoped, ISoftDeletable, ILegacyIdentified, IDuplicateFlagged, IWriterStamped
{
    private V4RecordTable<T> Table => timed.Table;

    public override Type Entity => typeof(T);

    public override Func<NocturneDbContext, IReadOnlyList<Guid>, DateTime, CancellationToken, Task<int>> Touch { get; } =
        (ctx, ids, touchAt, ct) => touch(timed.Table.Set(ctx), ids, touchAt, ct);

    public override LinkedRecordTypes.TypePhase CreatePhase() => LinkedRecordTypes.Phase(
        RecordType, Table.Name, db => Table.Set(db), timed.EventTime, static e => e.Id, createdAt,
        Table.Source.Compile(), criteria);

    public override Task<Dictionary<Guid, RecordInfo>> RecordInfoAsync(
        NocturneDbContext db, HashSet<Guid> ids, CancellationToken ct) =>
        LinkedRecordTypes.LoadAsync<T>(
            db,
            e => new RecordInfo(
                criteria(e), e.DeletedAt != null, spanEnd?.Invoke(e) ?? default, e.LegacyId,
                (e as ISyncDedupable)?.SyncIdentifier, (e as IUpstreamFingerprinted)?.UpstreamFingerprint,
                NeverServed?.Invoke(e) == true)
            {
                HeldByPerson = e is IPersonEditedEntity { EditedFields.Length: > 0 },
                StoredAt = Arrived(e),
            },
            ids, ct);

    public override Task<int> DeriveFlagsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct) =>
        DuplicateGroupPrimaries.Derive(ctx, Table.Set(ctx), RecordType, ids, ct);

    public override IAsyncEnumerable<DisagreeingRow[]> DisagreeingPagesAsync(
        NocturneDbContext ctx, int pageSize, CancellationToken ct) =>
        pages(ctx, Table.Set(ctx), RecordType, pageSize, ct);

    public override Task<HashSet<Guid>> LiveIdsAsync(NocturneDbContext ctx, Guid[] ids, CancellationToken ct) =>
        DuplicateGroupPrimaries.Live(Table.Set(ctx), ids, ct);

    public override async Task<IReadOnlyList<object>> LiveModelsAsync(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct) =>
        ids.Length == 0
            ? []
            : [.. (await Table.Set(ctx).AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(ct)).Select(Table.ToModel)];

    /// <summary>Whether v1 and v3 never serve a live row; null when they serve every one.</summary>
    public Func<T, bool>? NeverServed { get; } = neverServed?.Compile();

    /// <summary>When a row was stored, as <see cref="ArrivalsAsync"/> reads it.</summary>
    public Func<T, DateTime> Arrived { get; } = createdAt.Compile();

    /// <summary>The column <see cref="Arrived"/> reads, for a query that orders rows by arrival.</summary>
    public string ArrivedColumn { get; } = V4RecordTables.MemberName(createdAt);

    public override async Task<Dictionary<Guid, GroupArrival>> ArrivalsAsync(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        var rows = Table.Set(ctx).AsNoTracking().IncludingDeleted().Where(e => ids.Contains(e.Id));
        var unserved = neverServed is null
            ? []
            : (await rows.Where(neverServed).Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        return (await rows
                .Select(e => new { e.Id, Arrived = EF.Property<DateTime>(e, ArrivedColumn), e.DeletedAt })
                .ToListAsync(ct))
            .ToDictionary(e => e.Id, e => new GroupArrival(e.Arrived, e.DeletedAt == null && !unserved.Contains(e.Id)));
    }

    public override async Task<Dictionary<Guid, string>> SourcesAsync(
        NocturneDbContext ctx, Guid[] ids, CancellationToken ct)
    {
        var column = V4RecordTables.MemberName(Table.Source);
        return (await Table.Set(ctx).AsNoTracking().IncludingDeleted()
                .Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, Source = EF.Property<string?>(e, column) })
                .ToListAsync(ct))
            .ToDictionary(e => e.Id, e => e.Source ?? DeduplicationInput.UnknownDataSource);
    }
}
