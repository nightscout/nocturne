using Nocturne.Core.Contracts.Treatments;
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
/// <param name="Rezone">Whether to move zone moves too (<see cref="TandemRedateTable.Zone"/>).</param>
internal sealed record TandemRedateOptions(string? PumpSerial, DateOnly? From, DateOnly? To, bool Apply, bool Rezone = false);

/// <summary>One table's part in a re-date.</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Mapped">Records the pump's log maps to.</param>
/// <param name="Stored">Stored rows those records match.</param>
/// <param name="Clock">
/// Stored rows whose time differs from the pump's clock, where the clock reads their record otherwise
/// than the zone alone does: moved by a clock change.
/// </param>
/// <param name="Zone">
/// Stored rows whose time differs from the pump's clock, where the clock reads their record as the zone
/// does: stored at another time than the zone gives, as a sync that read the pump's times as UTC stored
/// them. An apply moves them only when asked to.
/// </param>
/// <param name="Restorable">
/// Records whose every deleted row a system actor deleted, and which the re-date would move by a clock
/// change. An apply restores the newest of those rows and re-dates it.
/// </param>
/// <param name="RestorableZone">
/// Records whose every deleted row a system actor deleted, and which the re-date would move only as a
/// zone move. An apply restores them only with <see cref="TandemRedateOptions.Rezone"/>.
/// </param>
/// <param name="UserDeleted">Records with a row a person deleted, which are left deleted.</param>
/// <param name="Unattributed">
/// Records with no row a person deleted but one deleted before the mutation audit log's horizon, so who
/// deleted it cannot be told. They are left deleted.
/// </param>
/// <param name="NotStored">The rest: no live row, and none to restore.</param>
/// <param name="Unmatched">Stored rows in the dates read that no record matched, or null where not counted.</param>
/// <param name="AheadBefore">Stored rows timed later than now allows, or null where not counted.</param>
/// <param name="AheadAfter">
/// How many of those the re-date leaves later than now allows, by the moves an apply writes: without
/// <see cref="TandemRedateOptions.Rezone"/>, the zone moves leave their rows where they are.
/// </param>
/// <param name="Written">Rows an apply wrote.</param>
/// <param name="Skipped">Changed rows an apply did not write because no live row held them by then.</param>
/// <param name="HeldElsewhere">
/// Records whose legacy id a live row of another source or category holds, which is left as it is.
/// </param>
/// <param name="Ended">
/// Stored spans at the time their record is read at, with another end: the end of what a sync had read when each
/// was the newest span. An apply gives them the end the pump's log holds.
/// </param>
internal sealed record TandemRedateTable(
    string Table,
    int Mapped,
    int Stored,
    TandemRedateMoves Clock,
    TandemRedateMoves Zone,
    int Restorable,
    int RestorableZone,
    int UserDeleted,
    int Unattributed,
    int NotStored,
    int? Unmatched,
    int? AheadBefore,
    int? AheadAfter,
    int Written,
    int Skipped,
    int HeldElsewhere = 0,
    int Ended = 0)
{
    /// <summary>Stored rows whose time differs from the pump's clock.</summary>
    public int Changed => Clock.Count + Zone.Count;
}

/// <summary>One class of a table's moves.</summary>
/// <param name="Count">How many rows move.</param>
/// <param name="First">The move that lands earliest.</param>
/// <param name="Last">The move that lands latest.</param>
internal sealed record TandemRedateMoves(int Count, TandemRedateMove? First, TandemRedateMove? Last)
{
    public static readonly TandemRedateMoves None = new(0, null, null);
}

/// <summary>A row's stored time and the time the pump's clock gives it.</summary>
internal sealed record TandemRedateMove(DateTime Stored, DateTime Redated);

/// <summary>What a re-date found, and what an apply wrote.</summary>
/// <param name="Applied">Whether it wrote.</param>
/// <param name="Stopped">Whether the apply stopped before its last write.</param>
/// <param name="PumpSerial">The pump read.</param>
/// <param name="AssignmentId">The pump's assignment to the account, which its log is read by.</param>
/// <param name="Zone">The zone the newest stretch of the log is read in, and where it was taken from.</param>
/// <param name="Rezone">Whether zone moves were asked for.</param>
/// <param name="ZoneSkipped">Zone moves an apply did not write because they were not asked for.</param>
/// <param name="ZoneLeftDeleted">
/// Records an apply left deleted that a system actor deleted and only a zone move would restore, because
/// zone moves were not asked for.
/// </param>
/// <param name="PumpDates">The pump dates read.</param>
/// <param name="Unanswered">The windows of them that were not answered. An apply is refused while there is one.</param>
/// <param name="ClockChanges">The pump's clock changes in the log read.</param>
/// <param name="Unlisted">The clock changes the events held and the pump's clock changes did not (<see cref="TandemPumpClock.Unlisted"/>).</param>
/// <param name="AfterNewest">The clock changes after the newest event read (<see cref="TandemPumpClock.AfterNewest"/>).</param>
/// <param name="Stretches">The events read between each two clock changes, and how each was read.</param>
/// <param name="Readings">How many events each way of reading the pump's clock timed.</param>
/// <param name="EgvRejected">CGM readings whose sensor time lay ahead of their pump time, so the pump time was kept.</param>
/// <param name="Restored">Rows an apply restored from a system deletion.</param>
/// <param name="RestoreConflicts">Rows an apply left deleted because a live row holds their key.</param>
/// <param name="Tables">Each table's part, from the plan an apply wrote by.</param>
internal sealed record TandemRedateReport(
    bool Applied,
    bool Stopped,
    bool Rezone,
    int ZoneSkipped,
    int ZoneLeftDeleted,
    string? PumpSerial,
    string AssignmentId,
    string Zone,
    IReadOnlyList<(DateOnly From, DateOnly To)> PumpDates,
    IReadOnlyList<TandemUnansweredWindow> Unanswered,
    IReadOnlyList<TandemClockChange> ClockChanges,
    IReadOnlyList<TandemClockChange> Unlisted,
    IReadOnlyList<TandemClockChange> AfterNewest,
    IReadOnlyList<TandemClockStretch> Stretches,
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
/// whose deleter cannot be told (<see cref="IDeletionAttribution"/>), is left. No time a person set is moved. A row the clock reads as
/// the zone does, but stored at another time, moves only with <see cref="TandemRedateOptions.Rezone"/>:
/// the move is not the pump clock's. An apply is refused while a clock change lies after the newest event
/// read (<see cref="TandemPumpClock.AfterNewest"/>), and while a window of the pump dates was not answered,
/// since a record beside it can be put together without an event it holds.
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
    ITreatmentService treatments,
    TimeProvider time)
{
    private const int AheadLimit = 10_000;
    private const string TimestampColumn = "timestamp";

    internal static readonly string Source =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TandemConnectorConfiguration)).DataSourceId!;

    /// <param name="options">What to do.</param>
    /// <param name="windowRead">Told of each window of pump dates as it is read.</param>
    /// <param name="stop">Once cancelled, an apply writes nothing more and reports what it wrote.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<TandemRedateOutcome> RunAsync(
        TandemRedateOptions options, Action<TandemWindowRead>? windowRead, CancellationToken stop, CancellationToken ct)
    {
        var config = await configurations.LoadForTenantAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        if (await PumpDatesAsync(options, now, ct) is not { } pumpDates)
            return new(null, "No Tandem rows are stored for this tenant, and no --from and --to were given.");

        if (await connector.ReadPumpHistoryAsync(config, [pumpDates], windowRead, ct) is not { } history)
            return new(null, "Tandem Source refused the sign-in, or the account has no such pump.");

        if (options.PumpSerial is { } expected && !string.Equals(expected, history.Pump.SerialNumber, StringComparison.Ordinal))
            return new(null,
                $"The connector follows the pump with serial {history.Pump.SerialNumber}, not {expected}. Nothing was written.",
                Refused: true);

        var context = new PlanContext(
            DeviceClockSkew.LatestCredible(now), options.Rezone,
            pumpDates.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1),
            pumpDates.To.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(2),
            await auditHorizon.CompleteSinceAsync(ct));
        var plans = await PlanAsync(history, context, ct);
        var report = Report(history, options, plans, applied: false, stopped: false, restored: 0, conflicts: 0);

        if (!options.Apply)
            return new(report, null);

        if (history.Unanswered.Count > 0)
            return new(report, "Tandem Source did not answer for some of the pump dates. Try again later. Nothing was written.");

        if (history.Clock.AfterNewest.Count > 0)
            return new(report,
                "The pump's clock was set after the newest event read, so the events before that set would be " +
                "read as if it had not been made. Read up to a later --to. Nothing was written.",
                Refused: true);

        var restored = 0;
        var conflicts = 0;
        foreach (var plan in plans)
        {
            if (stop.IsCancellationRequested)
                return new(Report(history, options, plans, applied: true, stopped: true, restored, conflicts), null);
            var (done, held) = await plan.RestoreAsync(ct);
            restored += done;
            conflicts += held;
        }

        var settled = restored > 0 ? await PlanAsync(history, context, ct) : plans;
        var written = new List<TablePlan>();
        var stopped = false;
        foreach (var plan in settled)
        {
            var write = stopped ? new StoredWrite(0, 0, Stopped: true) : await plan.WriteAsync(stop, ct);
            stopped = write.Stopped;
            written.Add(plan with { Summary = plan.Summary with { Written = write.Written, Skipped = write.Skipped } });
        }

        return new(Report(history, options, written, applied: true, stopped, restored, conflicts), null);
    }

    private static TandemRedateReport Report(
        TandemPumpHistory history, TandemRedateOptions options,
        IReadOnlyList<TablePlan> plans, bool applied, bool stopped, int restored, int conflicts) =>
        new(
            applied,
            stopped,
            options.Rezone,
            applied && !options.Rezone ? plans.Sum(plan => plan.Summary.Zone.Count) : 0,
            applied && !options.Rezone ? plans.Sum(plan => plan.Summary.RestorableZone) : 0,
            history.Pump.SerialNumber,
            history.Pump.AssignmentId,
            $"{history.Clock.Zone.ResolvedZone.Id} ({history.Clock.Zone.ResolvedZone.Source})",
            history.PumpDates,
            history.Unanswered,
            history.Clock.Changes,
            history.Clock.Unlisted,
            history.Clock.AfterNewest,
            history.Clock.Stretches,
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

    private async Task<List<TablePlan>> PlanAsync(TandemPumpHistory history, PlanContext context, CancellationToken ct)
    {
        var records = history.Records;
        var zone = history.ZoneRecords;
        return
        [
            await PlanLegacyAsync("sensor_glucose", sensorGlucose, records.SensorGlucose ?? [],
                TandemClockReads.Of(zone.SensorGlucose, r => r.LegacyId, r => (r.Timestamp, null)),
                r => r.Timestamp, TimestampColumn, StoredRedate.Record, context, ct),
            await PlanLegacyAsync("boluses", boluses, records.Boluses?.Boluses ?? [],
                TandemClockReads.Of(zone.Boluses?.Boluses, r => r.LegacyId, r => (r.Timestamp, null)),
                r => r.Timestamp, TimestampColumn, StoredRedate.Record, context, ct),
            await PlanLegacyAsync("carb_intakes", carbIntakes, records.Boluses?.CarbIntakes ?? [],
                TandemClockReads.Of(zone.Boluses?.CarbIntakes, r => r.LegacyId, r => (r.Timestamp, null)),
                r => r.Timestamp, TimestampColumn, StoredRedate.Record, context, ct),
            await PlanLegacyAsync("bolus_calculations", bolusCalculations, records.Boluses?.BolusCalculations ?? [],
                TandemClockReads.Of(zone.Boluses?.BolusCalculations, r => r.LegacyId, r => (r.Timestamp, null)),
                r => r.Timestamp, TimestampColumn, StoredRedate.Record, context, ct),
            await PlanTempBasalsAsync(records.Basals, zone.Basals?.Spans, context, ct),
            await PlanLegacyAsync("device_events", deviceEvents, records.DeviceEvents,
                TandemClockReads.Of(zone.DeviceEvents, r => r.LegacyId, r => (r.Timestamp, null)),
                r => r.Timestamp, TimestampColumn, StoredRedate.Record, context, ct,
                beforeWrite: (rows, token) => treatments.MovePumpSuspensionsAsync(rows, WriteOrigin.Backfill, token)),
            await PlanPumpSnapshotsAsync(history.DailyStatuses, context, ct),
            await PlanSystemEventsAsync(records.SystemEvents,
                TandemClockReads.Of(zone.SystemEvents, r => r.OriginalId, r => (r.Mills.ToUtcDateTime(), null)), context, ct),
            await PlanStateSpansAsync(records.ExerciseSpans ?? [],
                TandemClockReads.Of(zone.ExerciseSpans, r => r.OriginalId, r => (r.StartTimestamp, r.EndTimestamp)), context.Rezone, ct),
        ];
    }

    /// <summary>
    /// Plans a table a sync writes by legacy id. A row is changed by <paramref name="redate"/>, which
    /// moves the stored row's time to the mapped record's and says whether it moved; the move is the
    /// clock's when <paramref name="clockReads"/> says so of the mapped record. A row that does not move is
    /// changed by <paramref name="end"/>, which gives it the mapped record's end and says whether that differed.
    /// </summary>
    private async Task<TablePlan> PlanLegacyAsync<T>(
        string table, ILegacyKeyedRepository<T> repository, IReadOnlyList<T> mapped, Func<T, bool> clockReads,
        Func<T, DateTime> at, string timeColumn, Func<T, T, bool> redate, PlanContext context, CancellationToken ct,
        Func<List<T>, CancellationToken, Task>? beforeWrite = null,
        IReadOnlyList<(T Row, T Mapped)>? unkeyed = null, Func<T, T, bool>? end = null)
        where T : class, IV4Record
    {
        var wanted = StoredRedate.ByLegacyId(mapped);
        var stored = await StoredRedate.ReadAsync(repository, wanted.Keys, Source, ct);

        var unheld = wanted.Keys.Where(id => !stored.ContainsKey(id)).ToList();
        var heldElsewhere = new HashSet<string>();
        foreach (var ids in unheld.Chunk(StoredRedate.LookupChunk))
            heldElsewhere.UnionWith((await repository.GetByLegacyIdsAsync(ids, ct)).Select(row => row.LegacyId).OfType<string>());

        var absent = unheld.Where(id => !heldElsewhere.Contains(id)).ToList();
        var deleted = new List<string>();
        foreach (var ids in absent.Chunk(StoredRedate.LookupChunk))
            deleted.AddRange(await repository.GetDeletedLegacyIdsAsync(ids, ct));

        var tombstones = new Dictionary<Guid, string>();
        foreach (var id in deleted)
            foreach (var tombstone in await repository.GetTombstonesAsync(id, ct))
                tombstones[tombstone.Id] = id;

        var attributed = await deletions.AttributeAsync(table, timeColumn, tombstones.Keys, context.AuditedSince, ct);
        var byLegacyId = attributed
            .Where(pair => pair.Value.Source == Source)
            .GroupBy(pair => tombstones[pair.Key])
            .ToDictionary(group => group.Key, group => group.ToList());
        // Disjoint: any Person tombstone makes a record user-deleted, else any Unknown makes it unattributed, else it is restorable.
        var moved = byLegacyId.Values
            .Where(rows => rows.All(pair => pair.Value.Actor == DeletionActor.System))
            .Select(rows => rows.OrderByDescending(pair => pair.Value.DeletedAt).ThenByDescending(pair => pair.Key).First())
            .Where(pair => !pair.Value.TimeByPerson && pair.Value.At != at(wanted[tombstones[pair.Key]]))
            .ToLookup(pair => clockReads(wanted[tombstones[pair.Key]]), pair => pair.Key);
        List<Guid> restorable = [.. moved[true], .. context.Rezone ? moved[false] : []];
        var userDeleted = byLegacyId.Count(pair => pair.Value.Any(row => row.Value.Actor == DeletionActor.Person));
        var unattributed = byLegacyId.Count(pair => pair.Value.Any(row => row.Value.Actor == DeletionActor.Unknown)
            && pair.Value.All(row => row.Value.Actor != DeletionActor.Person));

        var matched = stored.Select(pair => (Row: pair.Value, Mapped: wanted[pair.Key])).Concat(unkeyed ?? []).ToList();
        var plan = Changes(matched, at, redate, clockReads, end);

        var ahead = (await repository.GetAsync(context.Bound, null, null, Source, AheadLimit, 0, false, ct))
            .Where(row => at(row) > context.Bound)
            .ToList();
        var written = plan.Moved(context.Rezone);
        var aheadAfter = ahead.Count(row => (written.TryGetValue(row.Id, out var redated) ? redated : at(row)) > context.Bound);

        var inRange = await repository.CountAsync(context.RangeFrom, context.RangeTo, null, Source, ct);
        var matchedInRange = matched.Count(pair =>
            (plan.Before.TryGetValue(pair.Row.Id, out var before) ? before : at(pair.Row)) is var stamp
            && stamp >= context.RangeFrom && stamp <= context.RangeTo);

        var summary = plan.Summary(table) with
        {
            Mapped = wanted.Count + (unkeyed?.Count ?? 0),
            Stored = matched.Count,
            Restorable = moved[true].Count(),
            RestorableZone = moved[false].Count(),
            UserDeleted = userDeleted,
            Unattributed = unattributed,
            NotStored = absent.Count - moved[true].Count() - moved[false].Count() - userDeleted - unattributed,
            Unmatched = Math.Max(0, inRange - matchedInRange),
            AheadBefore = ahead.Count,
            AheadAfter = aheadAfter,
            HeldElsewhere = heldElsewhere.Count,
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
                List<T> changed = [];
                try
                {
                    var moves = await StoredRedate.WriteAsync(repository, plan.Writes(context.Rezone), beforeWrite, stop, token, changed);
                    if (moves.Stopped)
                        return moves;
                    var ends = await StoredRedate.WriteAsync(repository, plan.Ended, null, stop, token, changed);
                    return new StoredWrite(moves.Written + ends.Written, moves.Skipped + ends.Skipped, ends.Stopped);
                }
                finally
                {
                    // What was written stays, whatever ended the run.
                    foreach (var rows in changed.Chunk(StoredRedate.WriteChunk))
                        await treatments.ChangingByConnectorAsync<T>(
                            () => Task.FromResult<IReadOnlyCollection<Guid>>([.. rows.Select(row => row.Id)]),
                            () => Task.FromResult<IReadOnlyList<T>>(rows));
                }
            });
    }

    /// <summary>
    /// The rows of <paramref name="matched"/> that <paramref name="redate"/> moves, and where they go, and of the others
    /// those that <paramref name="end"/> ends.
    /// </summary>
    private static Changeset<T> Changes<T>(
        IReadOnlyList<(T Row, T Mapped)> matched, Func<T, DateTime> at, Func<T, T, bool> redate, Func<T, bool> clockReads,
        Func<T, T, bool>? end)
        where T : class, IV4Record
    {
        var changes = new Changeset<T>();
        foreach (var (row, record) in matched)
        {
            var before = at(row);
            if (!redate(row, record))
            {
                if (end?.Invoke(row, record) == true)
                    changes.Ended.Add(row);
                continue;
            }

            changes.Add(row, row.Id, new TandemRedateMove(before, at(row)), clockReads(record));
        }

        return changes;
    }

    /// <summary>
    /// The basal spans, each ended where the next begins by the pump's sequence. The span of
    /// <see cref="TandemBasalSpans.Newest"/>, and each of <see cref="TandemBasalSpans.EndUnknown"/>, keeps its stored
    /// length: what ends it is not in the log read, so its end moves with its start. A span
    /// the clock reads as the zone does, stored at its start, is not moved: only its end can differ, and
    /// that end is the one the sync's fetch bound gave it when it was the newest span, so it is replaced whatever
    /// <see cref="TandemRedateOptions.Rezone"/> says. A span whose start a person moved is not told
    /// from a zone move. A moved span's programmed rate and origin are settled again for its new start, as a sync
    /// settles them.
    /// </summary>
    private Task<TablePlan> PlanTempBasalsAsync(
        TandemBasalSpans? basals, IReadOnlyList<TempBasal>? zone, PlanContext context, CancellationToken ct)
    {
        List<TempBasal> mapped = basals?.Spans ?? [];
        var clockReads = TandemClockReads.Of(zone, span => span.LegacyId, span => (span.StartTimestamp, span.EndTimestamp));

        bool KeepsLength(TempBasal span) =>
            basals is { } read && (span.LegacyId == read.Newest || read.EndUnknown.Contains(span.LegacyId!));

        bool RedateSpan(TempBasal stored, TempBasal span) =>
            (clockReads(span) || stored.StartTimestamp != span.StartTimestamp)
            && StoredRedate.Span(stored, span, KeepsLength(span));

        return PlanLegacyAsync("temp_basals", tempBasals, mapped, clockReads,
            span => span.StartTimestamp, "start_timestamp",
            RedateSpan, context, ct,
            beforeWrite: async (rows, token) => await ReportedTempBasals.SettleAsync(basalRates, rows, token),
            end: (stored, span) => !KeepsLength(span) && StoredRedate.End(stored, span));
    }

    /// <summary>
    /// The pump snapshots of the daily statuses: by legacy id, then by the id without the pump, else
    /// every snapshot stored without an id at the time the zone alone gives the status. A sync that
    /// stored statuses without ids stored one such row per run, so a status can match thousands. The
    /// last two are the bare-key pump's alone: a status with no id without the pump belongs to a pump
    /// that never wrote either.
    /// </summary>
    private async Task<TablePlan> PlanPumpSnapshotsAsync(
        IReadOnlyList<TandemDailyStatus> statuses, PlanContext context, CancellationToken ct)
    {
        var keyed = (await StoredRedate.ReadAsync(
                pumpSnapshots,
                statuses.SelectMany(daily => new[] { daily.Status.Id, daily.IdWithoutPump }).OfType<string>().Distinct(),
                Source, ct))
            .Keys.ToHashSet();

        var mapped = statuses.Select(daily => (Daily: daily, Snapshot: new PumpSnapshot
        {
            LegacyId = daily.Status.Id is { } id && !keyed.Contains(id) && daily.IdWithoutPump is { } bare && keyed.Contains(bare)
                ? bare
                : daily.Status.Id,
            Timestamp = daily.Status.Mills.ToUtcDateTime(),
            UtcOffset = daily.Status.UtcOffset,
            Clock = daily.Status.Pump?.Clock,
        })).ToList();

        var clockRead = new HashSet<PumpSnapshot>(
            mapped.Where(pair => pair.Snapshot.Timestamp != pair.Daily.ZoneTime).Select(pair => pair.Snapshot),
            ReferenceEqualityComparer.Instance);
        var unkeyed = new List<(PumpSnapshot Row, PumpSnapshot Mapped)>();
        var claimed = new HashSet<Guid>();
        var matchedUnkeyed = new HashSet<string>();
        foreach (var (daily, snapshot) in mapped)
        {
            if (daily.IdWithoutPump is null)
                continue;

            for (var skip = 0; ; skip += StoredRedate.LookupChunk)
            {
                var page = (await pumpSnapshots.GetAsync(
                    daily.ZoneTime, daily.ZoneTime, null, Source, StoredRedate.LookupChunk, skip, false, ct)).ToList();
                foreach (var row in page.Where(row => row.LegacyId is null && row.Timestamp == daily.ZoneTime && claimed.Add(row.Id)))
                {
                    unkeyed.Add((row, snapshot));
                    if (snapshot.LegacyId is { } legacyId && !keyed.Contains(legacyId))
                        matchedUnkeyed.Add(legacyId);
                }

                if (page.Count < StoredRedate.LookupChunk)
                    break;
            }
        }

        return await PlanLegacyAsync(
            "pump_snapshots", pumpSnapshots,
            mapped.Select(pair => pair.Snapshot).Where(s => s.LegacyId is null || !matchedUnkeyed.Contains(s.LegacyId)).ToList(),
            clockRead.Contains,
            row => row.Timestamp, TimestampColumn, StoredRedate.Snapshot, context, ct, unkeyed: unkeyed);
    }

    private async Task<TablePlan> PlanSystemEventsAsync(
        IReadOnlyList<SystemEvent> mapped, Func<SystemEvent, bool> clockReads, PlanContext context, CancellationToken ct)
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
            var clock = clockReads(record);
            changes.Add(row, Guid.Empty, new TandemRedateMove(before, record.Mills.ToUtcDateTime()), clock);
            if (clock || context.Rezone)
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
                var rows = changes.Writes(context.Rezone);
                if (rows.Count == 0)
                    return new StoredWrite(0, 0, Stopped: false);
                if (stop.IsCancellationRequested)
                    return new StoredWrite(0, 0, Stopped: true);
                var written = await systemEvents.UpdateStoredAsync(rows, token);
                return new StoredWrite(written, rows.Count - written, Stopped: false);
            });
    }

    private async Task<TablePlan> PlanStateSpansAsync(
        IReadOnlyList<StateSpan> mapped, Func<StateSpan, bool> clockReads, bool rezone, CancellationToken ct)
    {
        var changes = new Changeset<StateSpan>();
        var stored = 0;
        var heldElsewhere = 0;
        foreach (var span in mapped)
        {
            if (span.OriginalId is not { } id || await stateSpans.GetStateSpanByIdAsync(id, ct) is not { } row)
                continue;

            if (row.Source != Source || row.Category != span.Category)
            {
                heldElsewhere++;
                continue;
            }

            stored++;
            var end = span.EndTimestamp ?? row.EndTimestamp + (span.StartTimestamp - row.StartTimestamp);
            if (row.StartTimestamp == span.StartTimestamp && row.EndTimestamp == end)
                continue;

            var before = row.StartTimestamp;
            row.StartTimestamp = span.StartTimestamp;
            row.EndTimestamp = end;
            changes.Add(row, Guid.Empty, new TandemRedateMove(before, span.StartTimestamp), clockReads(span));
        }

        var mappedCount = mapped.Count(span => span.OriginalId is not null);
        return new TablePlan(
            changes.Summary("state_spans") with
            {
                Mapped = mappedCount,
                Stored = stored,
                NotStored = mappedCount - stored - heldElsewhere,
                HeldElsewhere = heldElsewhere,
            },
            _ => Task.FromResult((0, 0)),
            async (stop, token) =>
            {
                var rows = changes.Writes(rezone);
                if (rows.Count == 0)
                    return new StoredWrite(0, 0, Stopped: false);
                if (stop.IsCancellationRequested)
                    return new StoredWrite(0, 0, Stopped: true);
                var updated = await stateSpans.UpdateStateSpansAsync(rows, WriteOrigin.Backfill, token);
                var written = updated.Count(span => span is not null);
                return new StoredWrite(written, rows.Count - written, Stopped: false);
            });
    }

    /// <param name="Bound">The latest time a row may be dated at (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="Rezone">Whether zone moves are asked for: then an apply writes them, and restores a row a system actor deleted for one.</param>
    /// <param name="RangeFrom">The earliest stored time the pump dates read can account for.</param>
    /// <param name="RangeTo">The latest stored time the pump dates read can account for.</param>
    /// <param name="AuditedSince">The earliest time from which the mutation audit log is complete (<see cref="MutationAuditHorizon"/>).</param>
    private sealed record PlanContext(
        DateTime Bound, bool Rezone, DateTime RangeFrom, DateTime RangeTo, DateTime? AuditedSince);

    /// <summary>The rows a plan moves, with each move, counted for the table's summary.</summary>
    private sealed class Changeset<T>
    {
        private readonly List<TandemRedateMove> _clock = [];
        private readonly List<TandemRedateMove> _zone = [];
        private readonly List<(T Row, bool Clock)> _rows = [];
        private readonly Dictionary<Guid, (DateTime Redated, bool Clock)> _moved = [];

        /// <summary>The rows that take another end and do not move.</summary>
        public List<T> Ended { get; } = [];

        /// <summary>Each moved row's stored time, by id.</summary>
        public Dictionary<Guid, DateTime> Before { get; } = [];

        /// <summary>The rows an apply writes: the clock's moves, and the zone moves too when <paramref name="rezone"/>.</summary>
        public List<T> Writes(bool rezone) => [.. _rows.Where(row => rezone || row.Clock).Select(row => row.Row)];

        /// <summary>The new time of each row <see cref="Writes"/> holds that has an id, by id.</summary>
        public Dictionary<Guid, DateTime> Moved(bool rezone) =>
            _moved.Where(pair => rezone || pair.Value.Clock).ToDictionary(pair => pair.Key, pair => pair.Value.Redated);

        public void Add(T row, Guid id, TandemRedateMove move, bool clock)
        {
            _rows.Add((row, clock));
            (clock ? _clock : _zone).Add(move);
            if (id != Guid.Empty)
            {
                _moved[id] = (move.Redated, clock);
                Before[id] = move.Stored;
            }
        }

        public TandemRedateTable Summary(string table) =>
            new(table, 0, 0, Moves(_clock), Moves(_zone), 0, 0, 0, 0, 0, null, null, null, 0, 0, Ended: Ended.Count);

        private static TandemRedateMoves Moves(List<TandemRedateMove> moves)
        {
            if (moves.Count == 0)
                return TandemRedateMoves.None;
            var ordered = moves.OrderBy(move => move.Redated).ToList();
            return new TandemRedateMoves(ordered.Count, ordered[0], ordered[^1]);
        }
    }

    private sealed record TablePlan(
        TandemRedateTable Summary,
        Func<CancellationToken, Task<(int Restored, int Conflicts)>> RestoreAsync,
        Func<CancellationToken, CancellationToken, Task<StoredWrite>> WriteAsync);
}
