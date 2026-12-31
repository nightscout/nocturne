using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// How a stored row takes the time its source now reads for its record: the times and the offset move to
/// the record's, and nothing else the row holds changes. A time a person set stays
/// (<see cref="IPersonEditable"/>). <see cref="Connectors.Tandem.TandemRedate"/> and a sync's re-date
/// (<see cref="ConnectorPublisherBase"/>) both read, move and write rows by it.
/// </summary>
internal static class StoredRedate
{
    /// <summary>How many legacy ids one lookup names.</summary>
    internal const int LookupChunk = 1000;

    /// <summary>How many moved rows a sync's re-date writes in one transaction.</summary>
    internal const int WriteChunk = 500;

    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool Record<T>(T stored, T mapped) where T : IV4Record
    {
        var timestamp = stored is IPersonEditable edits && edits.HoldsEdit(nameof(stored.Timestamp)) ? stored.Timestamp : mapped.Timestamp;
        if (stored.Timestamp == timestamp && stored.UtcOffset == mapped.UtcOffset)
            return false;

        stored.Timestamp = timestamp;
        stored.UtcOffset = mapped.UtcOffset;
        return true;
    }

    /// <summary>
    /// <see cref="Record{T}"/> for a span, with its end. The origin and its evidence follow the record's, to be settled
    /// again for the new start (<see cref="ReportedTempBasals.SettleAsync"/>). With <paramref name="keepLength"/>
    /// the span keeps its stored length, so its end moves by what its start moves, because what ends the
    /// span lies beyond the events read. A stored span with no end keeps none. A start or a length that a person set stays.
    /// </summary>
    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool Span(TempBasal stored, TempBasal span, bool keepLength)
    {
        IPersonEditable edits = stored;
        var start = edits.HoldsEdit(nameof(IV4Record.Timestamp)) ? stored.StartTimestamp : span.StartTimestamp;
        var length = keepLength || edits.HoldsEdit(nameof(TempBasal.EndTimestamp))
            ? stored.EndTimestamp - stored.StartTimestamp
            : span.EndTimestamp - span.StartTimestamp;
        var end = start + length;
        if (stored.StartTimestamp == start && stored.EndTimestamp == end && stored.UtcOffset == span.UtcOffset)
            return false;

        stored.StartTimestamp = start;
        stored.EndTimestamp = end;
        stored.UtcOffset = span.UtcOffset;
        stored.Origin = span.Origin;
        stored.OriginEvidence = span.OriginEvidence;
        return true;
    }

    /// <summary>
    /// Gives a stored span that starts where <paramref name="span"/> does its end, and changes nothing else. An unknown
    /// end replaces no known one, and an end that a person set stays.
    /// </summary>
    /// <returns>Whether <paramref name="stored"/> took another end.</returns>
    public static bool End(TempBasal stored, TempBasal span)
    {
        if (span.EndTimestamp is not { } end || stored.EndTimestamp == end || stored.StartTimestamp != span.StartTimestamp
            || ((IPersonEditable)stored).HoldsEdit(nameof(TempBasal.EndTimestamp)))
            return false;

        stored.EndTimestamp = end;
        return true;
    }

    /// <summary>
    /// <see cref="Span"/> for a stored span that is still at <paramref name="from"/>. It keeps its length and what a
    /// person made of it: only an origin that <see cref="ReportedTempBasals.SettleAsync"/> gave is settled again.
    /// </summary>
    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool SpanFrom(TempBasal stored, TempBasal span, DateTime from)
    {
        if (stored.StartTimestamp != from || span.StartTimestamp == from)
            return false;

        stored.EndTimestamp += span.StartTimestamp - from;
        stored.StartTimestamp = span.StartTimestamp;
        stored.UtcOffset = span.UtcOffset;
        if (stored.Origin == TempBasalOrigin.Algorithm && span.Origin == TempBasalOrigin.Scheduled)
            stored.Origin = TempBasalOrigin.Scheduled;
        return true;
    }

    /// <summary><see cref="Record{T}"/> for a pump snapshot, with the pump's clock it read then.</summary>
    /// <returns>Whether <paramref name="stored"/> moved.</returns>
    public static bool Snapshot(PumpSnapshot stored, PumpSnapshot snapshot)
    {
        if (!Record(stored, snapshot))
            return false;

        stored.Clock = snapshot.Clock;
        return true;
    }

    /// <summary>The last of <paramref name="records"/> for each legacy id. A record without one is left out.</summary>
    public static Dictionary<string, T> ByLegacyId<T>(IEnumerable<T> records) where T : IV4Record =>
        records
            .Where(record => record.LegacyId is not null)
            .GroupBy(record => record.LegacyId!)
            .ToDictionary(group => group.Key, group => group.Last());

    /// <summary>The live rows of <paramref name="source"/> holding one of <paramref name="legacyIds"/>, by legacy id.</summary>
    public static async Task<Dictionary<string, T>> ReadAsync<T>(
        ILegacyKeyedRepository<T> repository, IEnumerable<string> legacyIds, string source, CancellationToken ct)
        where T : class, IV4Record
    {
        var stored = new Dictionary<string, T>();
        foreach (var ids in legacyIds.Chunk(LookupChunk))
            foreach (var row in await repository.GetByLegacyIdsAsync(ids, ct))
                if (row.DataSource == source && row.LegacyId is { } id)
                    stored[id] = row;
        return stored;
    }

    /// <summary>
    /// The live rows of <paramref name="source"/> that <paramref name="records"/> name, each with its record: the row that
    /// holds the record's sync key in <paramref name="keyed"/>, when given, and the one with its legacy id. A row two
    /// records name is that of the sync key.
    /// </summary>
    public static async Task<IReadOnlyCollection<(T Row, T Record)>> ReadNamedAsync<T>(
        ILegacyKeyedRepository<T> repository, ISyncKeyedRepository<T>? keyed, IEnumerable<T> records, string source,
        CancellationToken ct)
        where T : class, IV4Record
    {
        var list = records.ToList();
        var byLegacyId = ByLegacyId(list);
        var named = new Dictionary<Guid, (T Row, T Record)>();
        foreach (var (id, row) in await ReadAsync(repository, byLegacyId.Keys, source, ct))
            named[row.Id] = (row, byLegacyId[id]);
        if (keyed is null)
            return named.Values;

        var bySyncKey = list
            .Select(record => (Key: (record as ISyncIdentified)?.SyncIdentifier ?? record.LegacyId, Record: record))
            .Where(record => !string.IsNullOrEmpty(record.Key))
            .GroupBy(record => record.Key!, record => record.Record, StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => same.Last(), StringComparer.Ordinal);
        foreach (var keys in bySyncKey.Keys.Chunk(LookupChunk))
            foreach (var row in await keyed.GetLiveBySyncIdentifierAsync(source, keys, ct))
                if (row is ISyncIdentified { SyncIdentifier: { } key } && bySyncKey.TryGetValue(key, out var record))
                    named[row.Id] = (row, record);
        return named.Values;
    }

    /// <summary>
    /// Writes <paramref name="rows"/>, moved in place, by id: <paramref name="beforeWrite"/> runs on them
    /// first. It only updates, so a row deleted since it was read stays deleted and is counted skipped. Once
    /// <paramref name="stop"/> is cancelled, no further row is written. <paramref name="changed"/> takes each row written,
    /// also one whose write failed after its commit.
    /// </summary>
    public static async Task<StoredWrite> WriteAsync<T>(
        ILegacyKeyedRepository<T> repository, List<T> rows, Func<List<T>, CancellationToken, Task>? beforeWrite,
        CancellationToken stop, CancellationToken ct, ICollection<T>? changed = null)
        where T : class, IV4Record
    {
        if (beforeWrite is not null && rows.Count > 0)
            await beforeWrite(rows, ct);

        var written = 0;
        var skipped = 0;
        foreach (var row in rows)
        {
            if (stop.IsCancellationRequested)
                return new StoredWrite(written, skipped, Stopped: true);
            try
            {
                var stored = await repository.UpdateAsync(row.Id, row, WriteOrigin.Backfill, ct);
                changed?.Add(stored);
                written++;
            }
            catch (KeyNotFoundException)
            {
                skipped++;
            }
            catch (Exception ex) when (CommittedWrite.TryGet<BulkWrite<T>>(ex, out var committed))
            {
                foreach (var stored in committed.Updated)
                    changed?.Add(stored);
                throw;
            }
        }

        return new StoredWrite(written, skipped, Stopped: false);
    }
}

/// <summary>What a write of moved rows did.</summary>
/// <param name="Written">Rows updated.</param>
/// <param name="Skipped">Rows deleted since they were read, left deleted.</param>
/// <param name="Stopped">Whether the write stopped before its last row.</param>
internal sealed record StoredWrite(int Written, int Skipped, bool Stopped);
