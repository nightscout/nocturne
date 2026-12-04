using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>What <see cref="TandemRedate.RunAsync"/> is asked to do.</summary>
/// <param name="PumpSerial">The serial the operator expects the followed pump to have, or null.</param>
/// <param name="From">The first pump date to read, or null for the day before the oldest stored row.</param>
/// <param name="To">The last pump date to read, or null for the day after today or the newest stored row.</param>
/// <param name="Apply">Whether to write, rather than only report what a write would change.</param>
internal sealed record TandemRedateOptions(string? PumpSerial, DateOnly? From, DateOnly? To, bool Apply)
{
    /// <summary>Whether the operator bounded the pump dates read.</summary>
    public bool Bounded => From is not null && To is not null;
}

/// <summary>One table's part in a re-date.</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Mapped">Records the pump's log maps to.</param>
/// <param name="Stored">Stored rows those records match.</param>
/// <param name="Changed">Of those, the ones whose stored time differs from the pump's clock.</param>
/// <param name="OutsideRuns">
/// Of the changed, the ones whose new time lies outside every run of the log that holds a clock change in use.
/// </param>
/// <param name="Restorable">
/// Records every deleted row of which a system actor deleted, and which the re-date would move. An apply
/// restores the newest of those rows and re-dates it.
/// </param>
/// <param name="UserDeleted">Records with a row a person deleted, which are left deleted.</param>
/// <param name="Unattributed">
/// Records with no row a person deleted but one deleted before the mutation audit log's horizon, so who
/// deleted it cannot be told. They are left deleted.
/// </param>
/// <param name="NotStored">The rest: no live row, and none to restore.</param>
/// <param name="Unmatched">Stored rows in the dates read that no record matched, or null where not counted.</param>
/// <param name="AheadBefore">Stored rows timed later than now allows, or null where not counted.</param>
/// <param name="AheadAfter">How many of those the re-date leaves later than now allows.</param>
/// <param name="First">The earliest changed row's stored and new time.</param>
/// <param name="Last">The latest changed row's stored and new time.</param>
/// <param name="Written">Rows an apply wrote.</param>
/// <param name="Skipped">Changed rows an apply did not write because no live row held them by then.</param>
internal sealed record TandemRedateTable(
    string Table,
    int Mapped,
    int Stored,
    int Changed,
    int OutsideRuns,
    int Restorable,
    int UserDeleted,
    int Unattributed,
    int NotStored,
    int? Unmatched,
    int? AheadBefore,
    int? AheadAfter,
    TandemRedateMove? First,
    TandemRedateMove? Last,
    int Written,
    int Skipped);

/// <summary>A row's stored time and the time the pump's clock gives it.</summary>
internal sealed record TandemRedateMove(DateTime Stored, DateTime Redated);

/// <summary>What a re-date found, and what an apply wrote.</summary>
/// <param name="Applied">Whether it wrote.</param>
/// <param name="Stopped">Whether the apply stopped before its last write.</param>
/// <param name="PumpSerial">The pump read.</param>
/// <param name="AssignmentId">The pump's assignment to the account, which its log is read by.</param>
/// <param name="Zone">The zone the newest stretch of the log is read in, and where it was taken from.</param>
/// <param name="PumpDates">The pump dates read.</param>
/// <param name="ClockChanges">The pump's clock changes in the log read.</param>
/// <param name="Runs">The runs of contiguous sequence numbers in the log read, each timed on its own.</param>
/// <param name="Readings">How many events each way of reading the pump's clock timed.</param>
/// <param name="EgvRejected">CGM readings whose sensor time lay ahead of their pump time, so the pump time was kept.</param>
/// <param name="Restored">Rows an apply restored from a system deletion.</param>
/// <param name="RestoreConflicts">Rows an apply left deleted because a live row holds their key.</param>
/// <param name="Tables">Each table's part, from the plan an apply wrote by.</param>
internal sealed record TandemRedateReport(
    bool Applied,
    bool Stopped,
    string? PumpSerial,
    string AssignmentId,
    string Zone,
    IReadOnlyList<(DateOnly From, DateOnly To)> PumpDates,
    IReadOnlyList<TandemClockChange> ClockChanges,
    IReadOnlyList<TandemSequenceRun> Runs,
    IReadOnlyDictionary<TandemClockReading, int> Readings,
    int EgvRejected,
    IReadOnlyList<TandemRedateTable> Tables,
    int Restored,
    int RestoreConflicts);

/// <summary>A re-date's report, or why it could not run or would not write.</summary>
/// <param name="Report">What was found, when the log was read.</param>
/// <param name="Problem">Why it could not run, or why an apply wrote nothing.</param>
/// <param name="Refused">Whether the problem lies in what was asked rather than in what could be read.</param>
internal sealed record TandemRedateOutcome(TandemRedateReport? Report, string? Problem, bool Refused = false);

/// <summary>
/// Re-dates a tenant's stored Tandem rows to the times the pump's clock changes give them
/// (<see cref="TandemPumpClock"/>): reads the pump's log again, maps it as a sync does, and writes
/// each stored row's time in place by the id a sync stores it under. It only updates rows: a row a
/// system actor deleted is restored first when the re-date moves it, and one a person deleted, or one
/// whose deleter cannot be told (<see cref="IDeletionAttribution"/>), is left.
/// </summary>
/// <remarks>
/// Runs in a <see cref="Nocturne.Infrastructure.Data.Services.TenantJobScope"/> of the tenant. A second
/// run over the same log changes nothing.
/// </remarks>
internal sealed class TandemRedate(
    TandemConnectorService connector,
    IConnectorConfigurationLoader<TandemConnectorConfiguration> configurations,
    ISensorGlucoseRepository sensorGlucose,
    IBolusRepository boluses,
    ICarbIntakeRepository carbIntakes,
    IBolusCalculationRepository bolusCalculations,
    ITempBasalRepository tempBasals,
    IDeviceEventRepository deviceEvents,
    IPumpSnapshotRepository pumpSnapshots,
    ISystemEventRepository systemEvents,
    IStateSpanRepository stateSpans,
    IDeletionAttribution deletions,
    MutationAuditHorizon auditHorizon,
    IBasalRateResolver basalRates,
    TimeProvider time)
{
    private const int LookupChunk = 1000;
    private const int AheadLimit = 10_000;
    private const string TimestampColumn = "timestamp";

    private static readonly string Source =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TandemConnectorConfiguration)).DataSourceId!;

    /// <param name="options">What to do.</param>
    /// <param name="stop">Once cancelled, an apply writes nothing more and reports what it wrote.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<TandemRedateOutcome> RunAsync(TandemRedateOptions options, CancellationToken stop, CancellationToken ct)
    {
        var config = await configurations.LoadForTenantAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        if (await PumpDatesAsync(options, now, ct) is not { } pumpDates)
            return new(null, "No Tandem rows are stored for this tenant, and no --from and --to were given.");

        if (await connector.ReadPumpHistoryAsync(config, [pumpDates], ct) is not { } history)
            return new(null, "Tandem Source refused the sign-in, or the account has no such pump.");

        if (options.PumpSerial is { } expected && !string.Equals(expected, history.Pump.SerialNumber, StringComparison.Ordinal))
            return new(null,
                $"The connector follows the pump with serial {history.Pump.SerialNumber}, not {expected}. Nothing was written.",
                Refused: true);

        var context = new PlanContext(
            DeviceClockSkew.LatestCredible(now), ClockChangeSpans(history),
            pumpDates.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1),
            pumpDates.To.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(2),
            await auditHorizon.CompleteSinceAsync(ct));
        var plans = await PlanAsync(history, context, ct);
        var report = Report(history, pumpDates, plans, applied: false, stopped: false, restored: 0, conflicts: 0);

        if (!options.Apply)
            return new(report, null);

        if (!options.Bounded && plans.Sum(plan => plan.Summary.OutsideRuns) is var outside and > 0)
            return new(report,
                $"{outside} rows would move outside the runs of the log that hold a clock change in use. " +
                "Give --from and --to around the misdated dates to apply. Nothing was written.",
                Refused: true);

        var restored = 0;
        var conflicts = 0;
        foreach (var plan in plans)
        {
            if (stop.IsCancellationRequested)
                return new(Report(history, pumpDates, plans, applied: true, stopped: true, restored, conflicts), null);
            var (done, held) = await plan.RestoreAsync(ct);
            restored += done;
            conflicts += held;
        }

        var settled = restored > 0 ? await PlanAsync(history, context, ct) : plans;
        var written = new List<TablePlan>();
        var stopped = false;
        foreach (var plan in settled)
        {
            var write = stopped ? new TableWrite(0, 0, Stopped: true) : await plan.WriteAsync(stop, ct);
            stopped = write.Stopped;
            written.Add(plan with { Summary = plan.Summary with { Written = write.Written, Skipped = write.Skipped } });
        }

        return new(Report(history, pumpDates, written, applied: true, stopped, restored, conflicts), null);
    }

    private static TandemRedateReport Report(
        TandemPumpHistory history, (DateOnly From, DateOnly To) pumpDates,
        IReadOnlyList<TablePlan> plans, bool applied, bool stopped, int restored, int conflicts) =>
        new(
            applied,
            stopped,
            history.Pump.SerialNumber,
            history.Pump.AssignmentId,
            $"{history.Clock.Zone.ResolvedZone.Id} ({history.Clock.Zone.ResolvedZone.Source})",
            [pumpDates],
            history.Clock.Changes,
            history.Clock.Runs,
            history.Events
                .GroupBy(history.Clock.ReadingOf)
                .ToDictionary(group => group.Key, group => group.Count()),
            history.Events.Count(e =>
                TandemEventClasses.ForEvent(e) == TandemEventClass.CgmReading
                && TandemCgmMapper.ReadingAt(e, history.Clock).EgvRejected),
            [.. plans.Select(plan => plan.Summary)],
            restored,
            conflicts);

    /// <summary>
    /// The pump dates to read: those given, else from the day before the oldest stored Tandem row to
    /// the day after today or the newest stored row, whichever is later. A day either side covers
    /// the pump's offset from UTC.
    /// </summary>
    private async Task<(DateOnly From, DateOnly To)?> PumpDatesAsync(
        TandemRedateOptions options, DateTime now, CancellationToken ct)
    {
        if (options is { From: { } from, To: { } to })
            return (from, to);

        var stored = new List<DateTime>();
        foreach (var descending in new[] { false, true })
        {
            stored.AddRange((await sensorGlucose.GetAsync(null, null, null, Source, 1, 0, descending, ct)).Select(r => r.Timestamp));
            stored.AddRange((await boluses.GetAsync(null, null, null, Source, 1, 0, descending, ct)).Select(r => r.Timestamp));
            stored.AddRange((await tempBasals.GetAsync(null, null, null, Source, 1, 0, descending, ct)).Select(r => r.StartTimestamp));
            stored.AddRange((await deviceEvents.GetAsync(null, null, null, Source, 1, 0, descending, ct)).Select(r => r.Timestamp));
        }

        var today = DateOnly.FromDateTime(now).AddDays(1);
        if (stored.Count == 0)
            return options.From is { } given ? (given, options.To ?? today) : null;

        var first = DateOnly.FromDateTime(stored.Min()).AddDays(-1);
        var last = DateOnly.FromDateTime(stored.Max()).AddDays(1);
        return (options.From ?? first, options.To ?? (last > today ? last : today));
    }

    /// <summary>
    /// The time each run of the log that holds a clock change in use spans, widened by
    /// <see cref="DeviceClockSkew.Tolerance"/> for a CGM reading timed by its sensor. The sets themselves
    /// are left out: each is logged on the clock it replaced, so its own time can lie a month away.
    /// </summary>
    private static List<(DateTime From, DateTime To)> ClockChangeSpans(TandemPumpHistory history) =>
    [
        .. history.Clock.Runs
            .Select(run => history.Events
                .Where(e => e.SequenceGroup == run.SequenceGroup && e.SeqNum >= run.First && e.SeqNum <= run.Last
                    && !history.Clock.Changes.Any(c => c.SequenceGroup == e.SequenceGroup && c.SequenceNumber == e.SeqNum))
                .ToList())
            .Where(events => events.Any(e => history.Clock.ReadingOf(e) == TandemClockReading.ClockChange))
            .Select(events => (
                events.Min(history.Clock.ToUtc) - DeviceClockSkew.Tolerance,
                events.Max(history.Clock.ToUtc) + DeviceClockSkew.Tolerance)),
    ];

    private async Task<List<TablePlan>> PlanAsync(TandemPumpHistory history, PlanContext context, CancellationToken ct)
    {
        var records = history.Records;
        return
        [
            await PlanLegacyAsync("sensor_glucose", sensorGlucose, records.SensorGlucose ?? [],
                r => r.Timestamp, TimestampColumn, Redate, context, ct),
            await PlanLegacyAsync("boluses", boluses, records.Boluses?.Boluses ?? [],
                r => r.Timestamp, TimestampColumn, Redate, context, ct),
            await PlanLegacyAsync("carb_intakes", carbIntakes, records.Boluses?.CarbIntakes ?? [],
                r => r.Timestamp, TimestampColumn, Redate, context, ct),
            await PlanLegacyAsync("bolus_calculations", bolusCalculations, records.Boluses?.BolusCalculations ?? [],
                r => r.Timestamp, TimestampColumn, Redate, context, ct),
            await PlanTempBasalsAsync(records.Basals?.Spans ?? [], context, ct),
            await PlanLegacyAsync("device_events", deviceEvents, records.DeviceEvents,
                r => r.Timestamp, TimestampColumn, Redate, context, ct),
            await PlanPumpSnapshotsAsync(history.DailyStatuses, context, ct),
            await PlanSystemEventsAsync(records.SystemEvents, context, ct),
            await PlanStateSpansAsync(records.ExerciseSpans ?? [], context, ct),
        ];
    }

    private static bool Redate<T>(T stored, T mapped) where T : IV4Record
    {
        if (stored.Timestamp == mapped.Timestamp && stored.UtcOffset == mapped.UtcOffset)
            return false;

        stored.Timestamp = mapped.Timestamp;
        stored.UtcOffset = mapped.UtcOffset;
        return true;
    }

    /// <summary>
    /// Plans a table a sync writes by legacy id. A row is changed by <paramref name="redate"/>, which
    /// moves the stored row's time to the mapped record's and says whether it moved.
    /// </summary>
    private async Task<TablePlan> PlanLegacyAsync<T>(
        string table, ILegacyKeyedRepository<T> repository, IReadOnlyList<T> mapped,
        Func<T, DateTime> at, string timeColumn, Func<T, T, bool> redate, PlanContext context, CancellationToken ct,
        Func<List<T>, CancellationToken, Task>? beforeWrite = null,
        IReadOnlyList<(T Row, T Mapped)>? unkeyed = null)
        where T : class, IV4Record
    {
        var wanted = mapped
            .Where(record => record.LegacyId is not null)
            .GroupBy(record => record.LegacyId!)
            .ToDictionary(group => group.Key, group => group.Last());

        var stored = new Dictionary<string, T>();
        foreach (var ids in wanted.Keys.Chunk(LookupChunk))
            foreach (var row in await repository.GetByLegacyIdsAsync(ids, ct))
                if (row.LegacyId is { } id)
                    stored[id] = row;

        var absent = wanted.Keys.Where(id => !stored.ContainsKey(id)).ToList();
        var deleted = new List<string>();
        foreach (var ids in absent.Chunk(LookupChunk))
            deleted.AddRange(await repository.GetDeletedLegacyIdsAsync(ids, ct));

        var tombstones = new Dictionary<Guid, string>();
        foreach (var id in deleted)
            foreach (var tombstone in await repository.GetTombstonesAsync(id, ct))
                tombstones[tombstone.Id] = id;

        var attributed = await deletions.AttributeAsync(table, timeColumn, tombstones.Keys, context.AuditedSince, ct);
        var byLegacyId = attributed
            .GroupBy(pair => tombstones[pair.Key])
            .ToDictionary(group => group.Key, group => group.ToList());
        // Disjoint: any Person tombstone makes a record user-deleted, else any Unknown makes it unattributed, else it is restorable.
        var restorable = byLegacyId.Values
            .Where(rows => rows.All(pair => pair.Value.Actor == DeletionActor.System))
            .Select(rows => rows.OrderByDescending(pair => pair.Value.DeletedAt).ThenByDescending(pair => pair.Key).First())
            .Where(pair => pair.Value.At != at(wanted[tombstones[pair.Key]]))
            .Select(pair => pair.Key)
            .ToList();
        var userDeleted = byLegacyId.Count(pair => pair.Value.Any(row => row.Value.Actor == DeletionActor.Person));
        var unattributed = byLegacyId.Count(pair => pair.Value.Any(row => row.Value.Actor == DeletionActor.Unknown)
            && pair.Value.All(row => row.Value.Actor != DeletionActor.Person));

        var matched = stored.Select(pair => (Row: pair.Value, Mapped: wanted[pair.Key])).Concat(unkeyed ?? []).ToList();
        var plan = Changes(matched, at, redate, context);

        var ahead = (await repository.GetAsync(context.Bound, null, null, Source, AheadLimit, 0, false, ct))
            .Where(row => at(row) > context.Bound)
            .ToList();
        var aheadAfter = ahead.Count(row => (plan.Moved.TryGetValue(row.Id, out var redated) ? redated : at(row)) > context.Bound);

        var inRange = await repository.CountAsync(context.RangeFrom, context.RangeTo, null, Source, ct);
        var matchedInRange = matched.Count(pair =>
            (plan.Before.TryGetValue(pair.Row.Id, out var before) ? before : at(pair.Row)) is var stamp
            && stamp >= context.RangeFrom && stamp <= context.RangeTo);

        var summary = plan.Summary(table) with
        {
            Mapped = wanted.Count + (unkeyed?.Count ?? 0),
            Stored = matched.Count,
            Restorable = restorable.Count,
            UserDeleted = userDeleted,
            Unattributed = unattributed,
            NotStored = absent.Count - restorable.Count - userDeleted - unattributed,
            Unmatched = Math.Max(0, inRange - matchedInRange),
            AheadBefore = ahead.Count,
            AheadAfter = aheadAfter,
        };

        return new TablePlan(
            summary,
            async token =>
            {
                if (restorable.Count == 0)
                    return (0, 0);
                var result = await repository.BulkRestoreAsync(restorable, WriteOrigin.Backfill, token);
                return (result.Restored.Count, result.Conflicts.Count);
            },
            async (stop, token) =>
            {
                var rows = plan.Rows;
                if (beforeWrite is not null && rows.Count > 0)
                    await beforeWrite(rows, token);

                var written = 0;
                var skipped = 0;
                foreach (var row in rows)
                {
                    if (stop.IsCancellationRequested)
                        return new TableWrite(written, skipped, Stopped: true);
                    try
                    {
                        await repository.UpdateAsync(row.Id, row, WriteOrigin.Backfill, token);
                        written++;
                    }
                    catch (KeyNotFoundException)
                    {
                        skipped++;
                    }
                }

                return new TableWrite(written, skipped, Stopped: false);
            });
    }

    /// <summary>The rows of <paramref name="matched"/> that <paramref name="redate"/> moves, and where they go.</summary>
    private static Changeset<T> Changes<T>(
        IReadOnlyList<(T Row, T Mapped)> matched, Func<T, DateTime> at, Func<T, T, bool> redate, PlanContext context)
        where T : class, IV4Record
    {
        var changes = new Changeset<T>();
        foreach (var (row, record) in matched)
        {
            var before = at(row);
            if (!redate(row, record))
                continue;
            changes.Add(row, row.Id, new TandemRedateMove(before, at(row)), context);
        }

        return changes;
    }

    /// <summary>
    /// The basal spans, each ended where the next begins by the pump's sequence. The last span keeps
    /// its stored end: what ends it lies beyond the log read, and a sync closes it. A moved span's
    /// programmed rate and origin are settled again for its new start, as a sync settles them.
    /// </summary>
    private Task<TablePlan> PlanTempBasalsAsync(IReadOnlyList<TempBasal> mapped, PlanContext context, CancellationToken ct)
    {
        var lastStart = mapped.Count > 0 ? mapped.Max(span => span.StartTimestamp) : (DateTime?)null;

        bool RedateSpan(TempBasal stored, TempBasal span)
        {
            var end = span.StartTimestamp == lastStart ? stored.EndTimestamp : span.EndTimestamp;
            if (stored.StartTimestamp == span.StartTimestamp && stored.EndTimestamp == end
                && stored.UtcOffset == span.UtcOffset)
                return false;

            stored.StartTimestamp = span.StartTimestamp;
            stored.EndTimestamp = end;
            stored.UtcOffset = span.UtcOffset;
            stored.Origin = span.Origin;
            return true;
        }

        return PlanLegacyAsync("temp_basals", tempBasals, mapped, span => span.StartTimestamp, "start_timestamp",
            RedateSpan, context, ct,
            beforeWrite: async (rows, token) => await ReportedTempBasals.SettleAsync(basalRates, rows, token));
    }

    /// <summary>
    /// The pump snapshots of the daily statuses: by legacy id, then by the id without the pump, else
    /// every snapshot stored without an id at the time the zone alone gives the status. A sync that
    /// stored statuses without ids stored one such row per run, so a status can match thousands.
    /// </summary>
    private async Task<TablePlan> PlanPumpSnapshotsAsync(
        IReadOnlyList<TandemDailyStatus> statuses, PlanContext context, CancellationToken ct)
    {
        var keyed = new HashSet<string>();
        foreach (var ids in statuses.SelectMany(daily => new[] { daily.Status.Id, daily.IdWithoutPump })
                     .OfType<string>().Distinct().Chunk(LookupChunk))
            foreach (var row in await pumpSnapshots.GetByLegacyIdsAsync(ids, ct))
                if (row.LegacyId is { } id)
                    keyed.Add(id);

        var mapped = statuses.Select(daily => (Daily: daily, Snapshot: new PumpSnapshot
        {
            LegacyId = daily.Status.Id is { } id && !keyed.Contains(id) && keyed.Contains(daily.IdWithoutPump)
                ? daily.IdWithoutPump
                : daily.Status.Id,
            Timestamp = daily.Status.Mills.ToUtcDateTime(),
            UtcOffset = daily.Status.UtcOffset,
            Clock = daily.Status.Pump?.Clock,
        })).ToList();

        var unkeyed = new List<(PumpSnapshot Row, PumpSnapshot Mapped)>();
        var claimed = new HashSet<Guid>();
        var matchedUnkeyed = new HashSet<string>();
        foreach (var (daily, snapshot) in mapped)
        {
            for (var skip = 0; ; skip += LookupChunk)
            {
                var page = (await pumpSnapshots.GetAsync(
                    daily.ZoneTime, daily.ZoneTime, null, Source, LookupChunk, skip, false, ct)).ToList();
                foreach (var row in page.Where(row => row.LegacyId is null && row.Timestamp == daily.ZoneTime && claimed.Add(row.Id)))
                {
                    unkeyed.Add((row, snapshot));
                    if (snapshot.LegacyId is { } legacyId && !keyed.Contains(legacyId))
                        matchedUnkeyed.Add(legacyId);
                }

                if (page.Count < LookupChunk)
                    break;
            }
        }

        static bool RedateSnapshot(PumpSnapshot stored, PumpSnapshot snapshot)
        {
            if (stored.Timestamp == snapshot.Timestamp && stored.UtcOffset == snapshot.UtcOffset)
                return false;

            stored.Timestamp = snapshot.Timestamp;
            stored.UtcOffset = snapshot.UtcOffset;
            stored.Clock = snapshot.Clock;
            return true;
        }

        return await PlanLegacyAsync(
            "pump_snapshots", pumpSnapshots,
            mapped.Select(pair => pair.Snapshot).Where(s => s.LegacyId is null || !matchedUnkeyed.Contains(s.LegacyId)).ToList(),
            row => row.Timestamp, TimestampColumn, RedateSnapshot, context, ct, unkeyed: unkeyed);
    }

    private async Task<TablePlan> PlanSystemEventsAsync(
        IReadOnlyList<SystemEvent> mapped, PlanContext context, CancellationToken ct)
    {
        var changes = new Changeset<SystemEvent>();
        var stored = 0;
        var moved = new Dictionary<string, long>();
        foreach (var record in mapped)
        {
            if (record.OriginalId is not { } id || await systemEvents.GetSystemEventByIdAsync(id, ct) is not { } row)
                continue;

            stored++;
            if (row.Mills == record.Mills)
                continue;

            var before = row.Mills.ToUtcDateTime();
            row.Mills = record.Mills;
            changes.Add(row, Guid.Empty, new TandemRedateMove(before, record.Mills.ToUtcDateTime()), context);
            moved[id] = record.Mills;
        }

        var boundMills = context.Bound.ToMills();
        var ahead = (await systemEvents.GetSystemEventsAsync(from: boundMills + 1, source: Source, count: AheadLimit, cancellationToken: ct))
            .ToList();
        var aheadAfter = ahead.Count(row =>
            (row.OriginalId is { } id && moved.TryGetValue(id, out var redated) ? redated : row.Mills) > boundMills);

        var mappedCount = mapped.Count(record => record.OriginalId is not null);
        return new TablePlan(
            changes.Summary("system_events") with
            {
                Mapped = mappedCount,
                Stored = stored,
                NotStored = mappedCount - stored,
                AheadBefore = ahead.Count,
                AheadAfter = aheadAfter,
            },
            _ => Task.FromResult((0, 0)),
            async (stop, token) =>
            {
                if (changes.Rows.Count == 0)
                    return new TableWrite(0, 0, Stopped: false);
                if (stop.IsCancellationRequested)
                    return new TableWrite(0, 0, Stopped: true);
                var written = await systemEvents.UpdateStoredAsync(changes.Rows, token);
                return new TableWrite(written, changes.Rows.Count - written, Stopped: false);
            });
    }

    private async Task<TablePlan> PlanStateSpansAsync(IReadOnlyList<StateSpan> mapped, PlanContext context, CancellationToken ct)
    {
        var changes = new Changeset<StateSpan>();
        var stored = 0;
        foreach (var span in mapped)
        {
            if (span.OriginalId is not { } id || await stateSpans.GetStateSpanByIdAsync(id, ct) is not { } row)
                continue;

            stored++;
            if (row.StartTimestamp == span.StartTimestamp && row.EndTimestamp == span.EndTimestamp)
                continue;

            var before = row.StartTimestamp;
            row.StartTimestamp = span.StartTimestamp;
            row.EndTimestamp = span.EndTimestamp;
            changes.Add(row, Guid.Empty, new TandemRedateMove(before, span.StartTimestamp), context);
        }

        var mappedCount = mapped.Count(span => span.OriginalId is not null);
        return new TablePlan(
            changes.Summary("state_spans") with { Mapped = mappedCount, Stored = stored, NotStored = mappedCount - stored },
            _ => Task.FromResult((0, 0)),
            async (stop, token) =>
            {
                if (changes.Rows.Count == 0)
                    return new TableWrite(0, 0, Stopped: false);
                if (stop.IsCancellationRequested)
                    return new TableWrite(0, 0, Stopped: true);
                var updated = await stateSpans.UpdateStateSpansAsync([.. changes.Rows], token);
                var written = updated.Count(span => span is not null);
                return new TableWrite(written, changes.Rows.Count - written, Stopped: false);
            });
    }

    /// <param name="Bound">The latest time a row may be dated at (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ClockChangeSpans">The times the runs holding a clock change in use span.</param>
    /// <param name="RangeFrom">The earliest stored time the pump dates read can account for.</param>
    /// <param name="RangeTo">The latest stored time the pump dates read can account for.</param>
    /// <param name="AuditedSince">The earliest time from which the mutation audit log is complete (<see cref="MutationAuditHorizon"/>).</param>
    private sealed record PlanContext(
        DateTime Bound, IReadOnlyList<(DateTime From, DateTime To)> ClockChangeSpans, DateTime RangeFrom, DateTime RangeTo,
        DateTime? AuditedSince)
    {
        public bool InsideClockChangeRun(DateTime at) => ClockChangeSpans.Any(span => at >= span.From && at <= span.To);
    }

    /// <summary>The rows a plan moves, with each move, counted for the table's summary.</summary>
    private sealed class Changeset<T>
    {
        private readonly List<TandemRedateMove> _moves = [];
        private int _outside;

        public List<T> Rows { get; } = [];

        /// <summary>Each moved row's new time, by id.</summary>
        public Dictionary<Guid, DateTime> Moved { get; } = [];

        /// <summary>Each moved row's stored time, by id.</summary>
        public Dictionary<Guid, DateTime> Before { get; } = [];

        public void Add(T row, Guid id, TandemRedateMove move, PlanContext context)
        {
            Rows.Add(row);
            _moves.Add(move);
            if (id != Guid.Empty)
            {
                Moved[id] = move.Redated;
                Before[id] = move.Stored;
            }

            if (!context.InsideClockChangeRun(move.Redated))
                _outside++;
        }

        public TandemRedateTable Summary(string table)
        {
            var ordered = _moves.OrderBy(move => move.Redated).ToList();
            return new TandemRedateTable(
                table, 0, 0, Rows.Count, _outside, 0, 0, 0, 0, null, null, null,
                ordered.Count > 0 ? ordered[0] : null,
                ordered.Count > 0 ? ordered[^1] : null,
                0, 0);
        }
    }

    private sealed record TableWrite(int Written, int Skipped, bool Stopped);

    private sealed record TablePlan(
        TandemRedateTable Summary,
        Func<CancellationToken, Task<(int Restored, int Conflicts)>> RestoreAsync,
        Func<CancellationToken, CancellationToken, Task<TableWrite>> WriteAsync);
}
