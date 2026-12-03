using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>What <see cref="TandemRedate.RunAsync"/> is asked to do.</summary>
/// <param name="PumpSerial">The pump to read, or null for the one the connector syncs.</param>
/// <param name="From">The first pump date to read, or null for the day before the oldest stored row.</param>
/// <param name="To">The last pump date to read, or null for the day after today or the newest stored row.</param>
/// <param name="Apply">Whether to write, rather than only report what a write would change.</param>
internal sealed record TandemRedateOptions(string? PumpSerial, DateOnly? From, DateOnly? To, bool Apply);

/// <summary>One table's part in a re-date.</summary>
/// <param name="Table">The table's name.</param>
/// <param name="Mapped">Records the pump's log maps to.</param>
/// <param name="Stored">Of those, the ones a live row holds.</param>
/// <param name="Changed">Of those, the ones whose stored time differs from the pump's clock.</param>
/// <param name="Restorable">Of the rest, the ones a system deletion holds, which an apply restores and re-dates.</param>
/// <param name="UserDeleted">Of the rest, the ones a person deleted, which are left deleted.</param>
/// <param name="NotStored">The rest: never stored, so nothing to re-date.</param>
/// <param name="AheadBefore">Stored rows timed later than now allows, or null where not counted.</param>
/// <param name="AheadAfter">How many of those the re-date leaves later than now allows.</param>
/// <param name="First">The earliest changed row's stored and new time.</param>
/// <param name="Last">The latest changed row's stored and new time.</param>
/// <param name="Written">Rows an apply wrote.</param>
internal sealed record TandemRedateTable(
    string Table,
    int Mapped,
    int Stored,
    int Changed,
    int Restorable,
    int UserDeleted,
    int NotStored,
    int? AheadBefore,
    int? AheadAfter,
    TandemRedateMove? First,
    TandemRedateMove? Last,
    int Written);

/// <summary>A row's stored time and the time the pump's clock gives it.</summary>
internal sealed record TandemRedateMove(DateTime Stored, DateTime Redated);

/// <summary>What a re-date found, and what an apply wrote.</summary>
/// <param name="Applied">Whether it wrote.</param>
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
/// <param name="Tables">Each table's part.</param>
internal sealed record TandemRedateReport(
    bool Applied,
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

/// <summary>A re-date's report, or why it could not run.</summary>
internal sealed record TandemRedateOutcome(TandemRedateReport? Report, string? Problem);

/// <summary>
/// Re-dates a tenant's stored Tandem rows to the times the pump's clock changes give them
/// (<see cref="TandemPumpClock"/>): reads the pump's log again, maps it as a sync does, and writes
/// each stored row's time in place by the id a sync stores it under. Nothing is created or deleted;
/// a row a system sweep deleted is restored before it is re-dated, and one a person deleted is left.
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
    IBasalRateResolver basalRates,
    TimeProvider time)
{
    private const int LookupChunk = 1000;
    private const int WriteChunk = 500;
    private const int AheadLimit = 10_000;

    private static readonly string Source =
        ConnectorRegistrationAttribute.DeclaredOn(typeof(TandemConnectorConfiguration)).DataSourceId!;

    public async Task<TandemRedateOutcome> RunAsync(TandemRedateOptions options, CancellationToken ct)
    {
        var config = await configurations.LoadForTenantAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        if (await PumpDatesAsync(options, now, ct) is not { } pumpDates)
            return new(null, "No Tandem rows are stored for this tenant, and no --from and --to were given.");

        if (await connector.ReadPumpHistoryAsync(config, options.PumpSerial, [pumpDates], ct) is not { } history)
            return new(null, "Tandem Source refused the sign-in, or the account has no such pump.");

        var bound = DeviceClockSkew.LatestCredible(now);
        var plans = await PlanAsync(history, bound, ct);

        var restored = 0;
        var conflicts = 0;
        var written = new Dictionary<string, int>();
        if (options.Apply)
        {
            foreach (var plan in plans)
            {
                var (done, held) = await plan.RestoreAsync(ct);
                restored += done;
                conflicts += held;
            }

            var settled = restored > 0 ? await PlanAsync(history, bound, ct) : plans;
            foreach (var plan in settled)
                written[plan.Summary.Table] = await plan.WriteAsync(ct);
        }

        var tables = plans
            .Select(plan => plan.Summary with { Written = written.GetValueOrDefault(plan.Summary.Table) })
            .ToList();

        return new(new TandemRedateReport(
            options.Apply,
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
            tables,
            restored,
            conflicts), null);
    }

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

    private async Task<List<TablePlan>> PlanAsync(TandemPumpHistory history, DateTime bound, CancellationToken ct)
    {
        var records = history.Records;
        var plans = new List<TablePlan>
        {
            await PlanLegacyAsync("sensor_glucose", sensorGlucose, records.SensorGlucose ?? [],
                r => r.Timestamp, Redate, bound, ct),
            await PlanLegacyAsync("boluses", boluses, records.Boluses?.Boluses ?? [],
                r => r.Timestamp, Redate, bound, ct),
            await PlanLegacyAsync("carb_intakes", carbIntakes, records.Boluses?.CarbIntakes ?? [],
                r => r.Timestamp, Redate, bound, ct),
            await PlanLegacyAsync("bolus_calculations", bolusCalculations, records.Boluses?.BolusCalculations ?? [],
                r => r.Timestamp, Redate, bound, ct),
            await PlanTempBasalsAsync(records.Basals?.Spans ?? [], bound, ct),
            await PlanLegacyAsync("device_events", deviceEvents, records.DeviceEvents,
                r => r.Timestamp, Redate, bound, ct),
            await PlanPumpSnapshotsAsync(history.DailyStatuses, bound, ct),
            await PlanSystemEventsAsync(records.SystemEvents, bound, ct),
            await PlanStateSpansAsync(records.ExerciseSpans ?? [], ct),
        };
        return plans;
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
        Func<T, DateTime> at, Func<T, T, bool> redate, DateTime bound, CancellationToken ct,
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

        var restorable = new List<Guid>();
        var userDeleted = 0;
        foreach (var id in deleted)
        {
            var tombstones = await repository.GetTombstonesAsync(id, ct);
            if (tombstones.Count == 0)
                continue;
            if (tombstones.Any(tombstone => tombstone.DeletedByUser))
                userDeleted++;
            else
                restorable.Add(tombstones[0].Id);
        }

        var keyed = stored.Select(pair => (Row: pair.Value, Mapped: wanted[pair.Key]));
        var changed = new List<(T Row, TandemRedateMove Move)>();
        var moved = new Dictionary<Guid, DateTime>();
        foreach (var (row, record) in keyed.Concat(unkeyed ?? []))
        {
            var before = at(row);
            if (!redate(row, record))
                continue;
            changed.Add((row, new TandemRedateMove(before, at(row))));
            moved[row.Id] = at(row);
        }

        var ahead = (await repository.GetAsync(bound, null, null, Source, AheadLimit, 0, false, ct))
            .Where(row => at(row) > bound)
            .ToList();
        var aheadAfter = ahead.Count(row => (moved.TryGetValue(row.Id, out var redated) ? redated : at(row)) > bound);

        var unkeyedIds = (unkeyed ?? []).Select(pair => pair.Row.Id).ToHashSet();
        var ordered = changed.OrderBy(change => change.Move.Redated).ToList();
        var summary = new TandemRedateTable(
            table,
            wanted.Count + (unkeyed?.Count ?? 0),
            stored.Count + (unkeyed?.Count ?? 0),
            changed.Count,
            restorable.Count,
            userDeleted,
            absent.Count - restorable.Count - userDeleted,
            ahead.Count,
            aheadAfter,
            ordered.Count > 0 ? ordered[0].Move : null,
            ordered.Count > 0 ? ordered[^1].Move : null,
            0);

        return new TablePlan(
            summary,
            async token =>
            {
                if (restorable.Count == 0)
                    return (0, 0);
                var result = await repository.BulkRestoreAsync(restorable, WriteOrigin.Backfill, token);
                return (result.Restored.Count, result.Conflicts.Count);
            },
            async token =>
            {
                var rows = changed.Select(change => change.Row).ToList();
                if (beforeWrite is not null && rows.Count > 0)
                    await beforeWrite(rows, token);

                foreach (var row in rows.Where(row => unkeyedIds.Contains(row.Id)))
                    await repository.UpdateAsync(row.Id, row, WriteOrigin.Backfill, token);

                foreach (var batch in rows.Where(row => !unkeyedIds.Contains(row.Id)).Chunk(WriteChunk))
                    await repository.BulkUpsertAsync(batch, WriteOrigin.Backfill, token);

                return rows.Count;
            });
    }

    /// <summary>
    /// The basal spans, each ended where the next begins by the pump's sequence. The last span keeps
    /// its stored end: what ends it lies beyond the log read, and a sync closes it. A moved span's
    /// programmed rate and origin are settled again for its new start, as a sync settles them.
    /// </summary>
    private Task<TablePlan> PlanTempBasalsAsync(IReadOnlyList<TempBasal> mapped, DateTime bound, CancellationToken ct)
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

        return PlanLegacyAsync("temp_basals", tempBasals, mapped, span => span.StartTimestamp, RedateSpan, bound, ct,
            beforeWrite: async (rows, token) => await ReportedTempBasals.SettleAsync(basalRates, rows, token));
    }

    /// <summary>
    /// The pump snapshots of the daily statuses: by legacy id, then by the id without the pump, else,
    /// for a snapshot stored before statuses carried an id, by its source and the time the zone alone
    /// gives it.
    /// </summary>
    private async Task<TablePlan> PlanPumpSnapshotsAsync(
        IReadOnlyList<TandemDailyStatus> statuses, DateTime bound, CancellationToken ct)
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
        foreach (var (daily, snapshot) in mapped)
        {
            if (snapshot.LegacyId is { } id && keyed.Contains(id))
                continue;

            var candidates = await pumpSnapshots.GetAsync(
                daily.ZoneTime, daily.ZoneTime, null, Source, 5, 0, false, ct);
            if (candidates.FirstOrDefault(row => row.LegacyId is null && row.Timestamp == daily.ZoneTime && claimed.Add(row.Id))
                is { } row)
                unkeyed.Add((row, snapshot));
        }

        var matchedUnkeyed = unkeyed.Select(pair => pair.Mapped.LegacyId).OfType<string>().ToHashSet();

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
            row => row.Timestamp, RedateSnapshot, bound, ct, unkeyed: unkeyed);
    }

    private async Task<TablePlan> PlanSystemEventsAsync(
        IReadOnlyList<SystemEvent> mapped, DateTime bound, CancellationToken ct)
    {
        var changed = new List<(SystemEvent Row, TandemRedateMove Move)>();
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
            changed.Add((row, new TandemRedateMove(before, record.Mills.ToUtcDateTime())));
            moved[id] = record.Mills;
        }

        var boundMills = bound.ToMills();
        var ahead = (await systemEvents.GetSystemEventsAsync(from: boundMills + 1, source: Source, count: AheadLimit, cancellationToken: ct))
            .ToList();
        var aheadAfter = ahead.Count(row =>
            (row.OriginalId is { } id && moved.TryGetValue(id, out var redated) ? redated : row.Mills) > boundMills);

        var ordered = changed.OrderBy(change => change.Move.Redated).ToList();
        var mappedCount = mapped.Count(record => record.OriginalId is not null);
        return new TablePlan(
            new TandemRedateTable(
                "system_events", mappedCount, stored, changed.Count, 0, 0, mappedCount - stored,
                ahead.Count, aheadAfter,
                ordered.Count > 0 ? ordered[0].Move : null,
                ordered.Count > 0 ? ordered[^1].Move : null,
                0),
            _ => Task.FromResult((0, 0)),
            async token =>
            {
                if (changed.Count > 0)
                    await systemEvents.BulkUpsertAsync(changed.Select(change => change.Row), token);
                return changed.Count;
            });
    }

    private async Task<TablePlan> PlanStateSpansAsync(IReadOnlyList<StateSpan> mapped, CancellationToken ct)
    {
        var changed = new List<(StateSpan Row, TandemRedateMove Move)>();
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
            changed.Add((row, new TandemRedateMove(before, span.StartTimestamp)));
        }

        var ordered = changed.OrderBy(change => change.Move.Redated).ToList();
        var mappedCount = mapped.Count(span => span.OriginalId is not null);
        return new TablePlan(
            new TandemRedateTable(
                "state_spans", mappedCount, stored, changed.Count, 0, 0, mappedCount - stored,
                null, null,
                ordered.Count > 0 ? ordered[0].Move : null,
                ordered.Count > 0 ? ordered[^1].Move : null,
                0),
            _ => Task.FromResult((0, 0)),
            async token =>
            {
                if (changed.Count > 0)
                    await stateSpans.UpdateStateSpansAsync([.. changed.Select(change => change.Row)], token);
                return changed.Count;
            });
    }

    private sealed record TablePlan(
        TandemRedateTable Summary,
        Func<CancellationToken, Task<(int Restored, int Conflicts)>> RestoreAsync,
        Func<CancellationToken, Task<int>> WriteAsync);
}
