using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote.Services;

public partial class NocturneRemoteConnectorService
{
    /// <summary>What a comparison covers every hour.</summary>
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromDays(3);

    /// <summary>What a comparison covers once a day.</summary>
    internal static readonly TimeSpan MonthWindow = TimeSpan.FromDays(30);

    /// <summary>
    ///     The most records, of all types together, one comparison deletes. With more missing it deletes none: a remote
    ///     restored from an old backup lacks as many as one that was cleaned up.
    /// </summary>
    internal const int MaxDeletes = 100;

    /// <summary>When a record the remote still has but does not list is asked for again.</summary>
    private static readonly TimeSpan LookUpAgainAfter = TimeSpan.FromHours(6);

    /// <summary>
    ///     How far apart the remote's list may hold two sources' records of one event, of which it shows one: the widest
    ///     window its deduplication matches in.
    /// </summary>
    private static readonly TimeSpan CopyWindow = TimeSpan.FromMinutes(10);

    private const string ComparedRecentKey = "ComparedRecent";
    private const string ComparedMonthKey = "ComparedMonth";
    private const string HeldRecentKey = "DeletesHeldRecent";
    private const string HeldMonthKey = "DeletesHeldMonth";

    private static readonly string[] HeldKeys = [HeldRecentKey, HeldMonthKey, HeldHistoryKey];

    /// <summary>The types whose deletes and corrections are followed.</summary>
    private static readonly SyncDataType[] Compared =
    [
        SyncDataType.Glucose, SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.TempBasals,
        SyncDataType.BasalInjections, SyncDataType.CarbIntake, SyncDataType.BolusCalculations, SyncDataType.Notes,
        SyncDataType.DeviceEvents,
    ];

    private const string HeldHistoryKey = "DeletesHeldHistory";

    /// <summary>The vendor state that keeps a <see cref="HistoryWalk"/>.</summary>
    private const string HistoryWalkKey = "HistoryWalk";

    private static string HistoryComparedKey(SyncDataType type) => $"{type}HistoryCompared";

    /// <inheritdoc />
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        ((string[])[ComparedRecentKey, ComparedMonthKey, .. HeldKeys])
            .Select(key => (Key: key, Types: Compared))
            .Concat(Compared.Select(type => (Key: HistoryComparedKey(type), Types: new[] { type })))
            .ToDictionary(stamp => stamp.Key, stamp => (IReadOnlyCollection<SyncDataType>)stamp.Types);

    private RecordLookupSource LookupSource => new(_tenant.TenantId, ServiceName, _resolvedBaseUrl ?? string.Empty);

    /// <summary>
    ///     Makes the stored records of the crawled types what the remote lists: deletes those it no longer has, stores
    ///     those it stored in their place, and takes over corrections. A sync of a range compares that range. Any other
    ///     compares <see cref="RecentWindow"/> every hour and <see cref="MonthWindow"/> every day, and the stored treatments
    ///     as a whole once, for what was deleted before a mirror compared.
    /// </summary>
    /// <remarks>
    ///     The remote does not say what it deleted: a list of it is kept from a credential that may only read. So the
    ///     mirror compares what it stored with what the remote lists, and asks for each record that is missing.
    ///     Neither answer is proof by itself. A credential limited to 24 hours, and an address that now names
    ///     another instance, list none of the older records and answer that they do not exist. A record is
    ///     therefore deleted, or stored, only when the remote lists an older one the mirror also holds, and the read
    ///     by id is trusted only while it finds a record both hold.
    ///     <para>
    ///     A remote that fails to answer changes nothing but corrections, and leaves the sync's result alone: the crawl
    ///     before it has read what is new.
    ///     </para>
    /// </remarks>
    /// <param name="crawled">The types whose crawl succeeded and that had records stored before it.</param>
    /// <param name="request">The request of the run.</param>
    /// <param name="config">The configuration of the run.</param>
    /// <param name="result">Takes what is stored and, with too many missing, the failure.</param>
    /// <param name="ct">Cancels the comparison.</param>
    private async Task CompareAsync(
        IReadOnlyCollection<SyncDataType> crawled, SyncRequest request, NocturneRemoteConnectorConfiguration config,
        SyncResult result, CancellationToken ct)
    {
        if (Recorrecting || crawled.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return;

        var now = Clock.GetUtcNow().UtcDateTime;
        try
        {
            if (request.To is { } to)
            {
                var range = Comparisons(crawled, publisher, config, result, now);
                foreach (var type in range)
                    await type.CollectAsync(request.From, to, ct);
                if (!await SettleAsync(range, ct))
                    RecordHeldDeletes(result);
                return;
            }

            await CompareWindowAsync(crawled, publisher, config, result, now, ct);
            if (!BackfillBudgetSpent && await ResumeStampAsync(HeldMonthKey, ct) is null)
                await CompareHistoryAsync(crawled, publisher, config, result, now, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] The remote did not say which records it still has; comparing no more in this sync",
                ConnectorSource);
        }

        foreach (var key in HeldKeys)
        {
            if (await ResumeStampAsync(key, ct) is not null)
            {
                RecordHeldDeletes(result);
                return;
            }
        }
    }

    private void RecordHeldDeletes(SyncResult result) =>
        RecordNamedFailure(
            result, ConnectorSyncReason.RemoteDeletesHeld,
            $"More than {MaxDeletes} stored records are missing from the remote Nocturne instance, so none was deleted.");

    /// <remarks>
    ///     The hourly stamp is written before the comparison, so a remote that fails each one is asked once an hour. The
    ///     daily one is written after it.
    /// </remarks>
    private async Task CompareWindowAsync(
        IReadOnlyCollection<SyncDataType> crawled, IConnectorPublisher publisher, NocturneRemoteConnectorConfiguration config,
        SyncResult result, DateTime now, CancellationToken ct)
    {
        async Task<bool> IsDueAsync(string key, TimeSpan every) =>
            FullWalkSchedule.IsDue(await ResumeStampAsync(key, ct), every, new DateTimeOffset(now));

        if (!await IsDueAsync(ComparedRecentKey, TimeSpan.FromHours(1)))
            return;

        await SetResumeStampAsync(ComparedRecentKey, now, ct);
        var month = await IsDueAsync(ComparedMonthKey, TimeSpan.FromDays(1));
        var types = Comparisons(crawled, publisher, config, result, now);
        foreach (var type in types)
            await type.CollectAsync(now - (month ? MonthWindow : RecentWindow), null, ct);

        DateTime? held = await SettleAsync(types, ct) ? null : now;
        await SetResumeStampsAsync(
            month
                ? new Dictionary<string, DateTime?> { [ComparedMonthKey] = now, [HeldMonthKey] = held, [HeldRecentKey] = null }
                : new Dictionary<string, DateTime?> { [HeldRecentKey] = held },
            ct);
    }

    /// <summary>How far the one comparison of the whole stored history got.</summary>
    /// <param name="DownTo">Where the next stretch of each type starts; a type that is done has none.</param>
    /// <param name="Done">The types this pass has read to their end.</param>
    /// <param name="Missing">How many missing records the first pass has counted.</param>
    /// <param name="Counted">Whether the first pass is over, which deletes nothing.</param>
    private sealed record HistoryWalk(
        Dictionary<SyncDataType, DateTime> DownTo, HashSet<SyncDataType> Done, int Missing, bool Counted)
    {
        public static HistoryWalk Start(int missing = 0, bool counted = false) => new([], [], missing, counted);
    }

    /// <summary>
    ///     Compares one more stretch of the whole history of each treatment type that has not been compared yet. The
    ///     history does not fit one sync, and the limit on deletes is for all of it, so a first pass only counts, and a
    ///     second one deletes when the count allows it. A history with too many missing is counted again a week later.
    /// </summary>
    private async Task CompareHistoryAsync(
        IReadOnlyCollection<SyncDataType> crawled, IConnectorPublisher publisher, NocturneRemoteConnectorConfiguration config,
        SyncResult result, DateTime now, CancellationToken ct)
    {
        var types = new List<SyncDataType>();
        foreach (var type in crawled.Where(type => type != SyncDataType.Glucose))
        {
            if (await ResumeStampAsync(HistoryComparedKey(type), ct) is null)
                types.Add(type);
        }

        if (types.Count == 0
            || !FullWalkSchedule.IsDue(await ResumeStampAsync(HeldHistoryKey, ct), TimeSpan.FromDays(7), new DateTimeOffset(now)))
            return;

        var walk = await VendorStateAsync<HistoryWalk>(HistoryWalkKey, ct) ?? HistoryWalk.Start();
        var comparisons = Comparisons(types.Where(type => !walk.Done.Contains(type)), publisher, config, result, now);
        foreach (var comparison in comparisons)
        {
            DateTime? top = walk.DownTo.TryGetValue(comparison.Type, out var at) ? at : null;
            if (await comparison.CollectStretchAsync(null, top, ct) is { } next)
                walk.DownTo[comparison.Type] = next;
            else
                walk.Done.Add(comparison.Type);
        }

        var held = false;
        if (!walk.Counted)
        {
            walk = walk with { Missing = walk.Missing + comparisons.Sum(comparison => comparison.Missing) };
            held = walk.Missing > MaxDeletes;
        }
        else if (!await SettleAsync(comparisons, ct))
        {
            held = true;
        }

        var done = !held && types.All(walk.Done.Contains);
        var changes = new Dictionary<string, DateTime?> { [HeldHistoryKey] = held ? now : null };
        if (done && walk.Counted)
            foreach (var type in types)
                changes[HistoryComparedKey(type)] = now;

        await SetVendorStateAsync(
            HistoryWalkKey,
            held || (done && walk.Counted) ? null : done ? HistoryWalk.Start(walk.Missing, counted: true) : walk,
            ct);
        await SetResumeStampsAsync(changes, ct);
    }

    /// <summary>
    ///     Deletes what <paramref name="types"/> found gone, then stores what the remote has in its place, so no moment
    ///     counts both. Neither happens before the remote has answered for every missing record of every type.
    /// </summary>
    /// <returns>False when more than <see cref="MaxDeletes"/> are missing, and nothing was done.</returns>
    private async Task<bool> SettleAsync(IReadOnlyList<Comparison> types, CancellationToken ct)
    {
        var missing = types.Sum(type => type.Missing);
        if (missing > MaxDeletes)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] {Missing} stored records are missing from the remote; deleting none", ConnectorSource, missing);
            return false;
        }

        foreach (var type in types)
            await type.AskAsync(ct);
        foreach (var type in types)
            await type.DeleteAsync(ct);
        foreach (var type in types)
            await type.StoreAsync(ct);
        return true;
    }

    private List<Comparison> Comparisons(
        IEnumerable<SyncDataType> types, IConnectorPublisher publisher, NocturneRemoteConnectorConfiguration config,
        SyncResult result, DateTime now)
    {
        Comparison Of<T>(SyncDataType type, string endpoint) where T : class, IV4Record =>
            new Comparison<T>(this, type, endpoint, publisher.Copied, config, result, now);

        return
        [
            .. types.Select(type => type switch
            {
                SyncDataType.Glucose => Of<SensorGlucose>(type, NocturneRemoteConstants.SensorGlucose),
                SyncDataType.ManualBG => Of<BGCheck>(type, NocturneRemoteConstants.BGChecks),
                SyncDataType.Boluses => Of<Bolus>(type, NocturneRemoteConstants.Boluses),
                SyncDataType.TempBasals => Of<TempBasal>(type, NocturneRemoteConstants.TempBasals),
                SyncDataType.BasalInjections => Of<BasalInjection>(type, NocturneRemoteConstants.BasalInjections),
                SyncDataType.CarbIntake => Of<CarbIntake>(type, NocturneRemoteConstants.CarbIntake),
                SyncDataType.BolusCalculations => Of<BolusCalculation>(type, NocturneRemoteConstants.BolusCalculations),
                SyncDataType.Notes => Of<Note>(type, NocturneRemoteConstants.Notes),
                SyncDataType.DeviceEvents => Of<DeviceEvent>(type, NocturneRemoteConstants.DeviceEvents),
                _ => throw new NotSupportedException($"{ServiceName} does not compare {type}."),
            }),
        ];
    }

    /// <summary>
    ///     The records of <paramref name="page"/> but those the remote stored in place of one a person edited or deleted
    ///     here, which stays as they left it. Such a record has the time of the one it replaces, which the remote no
    ///     longer lists beside it.
    /// </summary>
    private async Task<List<T>> WithoutReplacementsAsync<T>(
        IReadOnlyCollection<T> page, IReadOnlySet<string> listed, ICopiedRecords copied, CancellationToken ct)
        where T : class, IV4Record
    {
        if (page.Count == 0)
            return [];

        var changed = await copied.GetChangedByPersonAsync<T>(
            ConnectorSource, page.Min(record => record.Timestamp), page.Max(record => record.Timestamp), ct);
        var kept = changed.Where(row => !listed.Contains(row.Key)).Select(row => RecordTime.AtMillisecond(row.Value)).ToHashSet();
        return [.. page.Where(record => changed.ContainsKey(record.Id.ToString()) || !kept.Contains(RecordTime.AtMillisecond(record.Timestamp)))];
    }

    /// <inheritdoc cref="WithoutReplacementsAsync{T}(IReadOnlyCollection{T}, IReadOnlySet{string}, ICopiedRecords, CancellationToken)"/>
    private async Task<IReadOnlyCollection<T>> WithoutReplacementsAsync<T>(IReadOnlyCollection<T> page, CancellationToken ct)
        where T : class, IV4Record =>
        Publisher is { IsAvailable: true } publisher
            ? await WithoutReplacementsAsync(
                page, page.Select(record => record.Id.ToString()).ToHashSet(StringComparer.Ordinal), publisher.Copied, ct)
            : page;

    /// <summary>
    ///     Whether the remote has the record <paramref name="id"/>, deleted ones not counted, and as it is now. Any answer
    ///     but the record or that it does not exist is a failure.
    /// </summary>
    private async Task<T?> FindOnRemoteAsync<T>(string endpoint, string id, CancellationToken ct) where T : class
    {
        using var response = await GetWithHeadersAsync(
            BuildAbsoluteUrl($"{endpoint}/{Uri.EscapeDataString(id)}"), _authHeaders, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await DeserializeResponseAsync<T>(response, ct)
            ?? throw FetchFailed(endpoint, "the record read by id was empty", ConnectorSyncReason.AnswerUnreadable);
    }

    /// <summary>One type's part of a comparison, which is settled together with the others'.</summary>
    private abstract class Comparison
    {
        public abstract SyncDataType Type { get; }

        /// <summary>How many stored records the remote did not list and is to be asked for.</summary>
        public abstract int Missing { get; }

        /// <summary>Compares each stored record between the bounds, a null one being open.</summary>
        public abstract Task CollectAsync(DateTime? from, DateTime? to, CancellationToken ct);

        /// <summary>
        ///     Compares the newest stored records at or before <paramref name="top"/>: a page of them, or those within
        ///     the widest range one list request may ask for.
        /// </summary>
        /// <returns>Where the next stretch starts, or null when nothing is left above <paramref name="from"/>.</returns>
        public abstract Task<DateTime?> CollectStretchAsync(DateTime? from, DateTime? top, CancellationToken ct);

        public abstract Task AskAsync(CancellationToken ct);

        public abstract Task DeleteAsync(CancellationToken ct);

        public abstract Task StoreAsync(CancellationToken ct);
    }

    private sealed class Comparison<T>(
        NocturneRemoteConnectorService connector, SyncDataType type, string endpoint, ICopiedRecords copied,
        NocturneRemoteConnectorConfiguration config, SyncResult result, DateTime now) : Comparison
        where T : class, IV4Record
    {
        private readonly Dictionary<string, DateTime> _missing = new(StringComparer.Ordinal);
        private readonly Dictionary<string, T> _uncopied = new(StringComparer.Ordinal);
        private List<string> _gone = [];

        /// <summary>A record the remote lists and the mirror holds.</summary>
        private string? _shared;

        public override SyncDataType Type => type;

        public override int Missing => _missing.Count;

        public override async Task CollectAsync(DateTime? from, DateTime? to, CancellationToken ct)
        {
            do
            {
                to = await CollectStretchAsync(from, to, ct);
            } while (to is not null);
        }

        public override async Task<DateTime?> CollectStretchAsync(DateTime? from, DateTime? top, CancellationToken ct)
        {
            var stored = await copied.GetNewestAsync<T>(connector.ConnectorSource, top, config.MaxCount, ct);
            if (stored.Count == 0)
                return null;

            var floor = stored[0].At - TimeSpan.FromDays(V4ApiLimits.MaxDateSpanDays);
            if (from > floor)
                floor = from.Value;
            var stretch = stored.TakeWhile(record => record.At >= floor).ToList();
            if (stretch.Count == 0)
                return null;

            await CompareAsync(stretch, top, ct);
            var last = stretch.Count == stored.Count ? stored.Count < config.MaxCount : floor == from;
            return last ? null : Below(stretch);
        }

        /// <summary>
        ///     Where the records after <paramref name="stretch"/> are read from: its oldest time, which more records
        ///     than it holds can share, unless all of it is at that time.
        /// </summary>
        private static DateTime Below(List<CopiedRecord> stretch) =>
            stretch[^1].At < stretch[0].At ? stretch[^1].At : stretch[^1].At - TimeSpan.FromMilliseconds(1);

        /// <param name="stored">Stored records, newest first, with none left out between them.</param>
        /// <param name="top">The newest time the remote is asked for, or null for now.</param>
        /// <param name="ct">Cancels the comparison.</param>
        private async Task CompareAsync(List<CopiedRecord> stored, DateTime? top, CancellationToken ct)
        {
            var oldest = stored[^1].At;
            var listed = new Dictionary<string, T>(StringComparer.Ordinal);
            await foreach (var page in connector.FetchPagesAsync<T>(
                endpoint, oldest, top ?? TimeBounds.Later(now, stored[0].At), config, ct))
            {
                foreach (var record in page)
                    listed[record.Id.ToString()] = record;
            }

            var missing = stored
                .Where(record => !record.EditedByPerson && !listed.ContainsKey(record.LegacyId)
                    && !connector._lookups.LookedUpRecently(connector.LookupSource, record.LegacyId, now))
                .ToList();
            var uncopied = await UncopiedAsync(stored, listed, ct);
            var shared = stored.LastOrDefault(record => listed.ContainsKey(record.LegacyId));
            if (missing.Count > 0 || uncopied.Count > 0)
            {
                var lowest = missing.Select(record => record.At).Concat(uncopied.Select(record => record.Timestamp)).Min();
                if ((shared is null || lowest < shared.At) && await OlderSharedAsync(oldest, ct) is { } older)
                    shared = new CopiedRecord(older, DateTime.MinValue, EditedByPerson: false);
            }

            if (shared is null)
                return;

            _shared = shared.LegacyId;
            foreach (var record in missing.Where(record => record.At >= shared.At))
                _missing[record.LegacyId] = record.At;
            foreach (var record in uncopied.Where(record => record.Timestamp >= shared.At))
                _uncopied[record.Id.ToString()] = record;
            await CorrectAsync([.. stored.Select(record => listed.GetValueOrDefault(record.LegacyId)).OfType<T>()], ct);
        }

        /// <summary>The id of a record at or before <paramref name="at"/> that the remote lists and the mirror holds, or null.</summary>
        private async Task<string?> OlderSharedAsync(DateTime at, CancellationToken ct)
        {
            var page = await connector.FetchOrFailAsync<PaginatedResponse<T>>(
                BuildPaginatedUrl(endpoint, null, at, config.MaxCount, 0), endpoint, config, ct);
            string[] ids = [.. (page.Data ?? []).Select(record => record.Id.ToString())];
            if (ids.Length == 0)
                return null;

            var held = await copied.GetHeldAsync<T>(ids, ct);
            return ids.FirstOrDefault(held.Held.Contains);
        }

        private static string StoredAs(string id) => $"stored:{id}";

        /// <summary>
        ///     What the remote lists and no record here holds, live or deleted by a person, less what the store refused a
        ///     short time ago.
        /// </summary>
        private async Task<List<T>> UncopiedAsync(
            List<CopiedRecord> stored, Dictionary<string, T> listed, CancellationToken ct)
        {
            var copies = stored.Select(record => record.LegacyId).ToHashSet(StringComparer.Ordinal);
            string[] ids =
            [
                .. listed.Keys.Where(id => !copies.Contains(id)
                    && !connector._lookups.LookedUpRecently(connector.LookupSource, StoredAs(id), now)),
            ];
            if (ids.Length == 0)
                return [];

            var held = await copied.GetHeldAsync<T>(ids, ct);
            return await connector.WithoutReplacementsAsync(
                [.. ids.Where(id => !held.Held.Contains(id)).Select(id => listed[id])],
                listed.Keys.ToHashSet(StringComparer.Ordinal), copied, ct);
        }

        private async Task CorrectAsync(IReadOnlyCollection<T> served, CancellationToken ct)
        {
            if (served.Count > 0
                && !await copied.CorrectAsync(ImportHelper.PrepareForImport(served), connector.ConnectorSource, ct))
                connector.RecordPublishOutcome(result, type, 0, success: false);
        }

        /// <summary>
        ///     Asks the remote for each missing record by its id. One it no longer has is gone, and so is one it has but
        ///     shows another source's copy of instead: the mirror stores that copy, and would count both. One that only
        ///     moved is corrected.
        /// </summary>
        /// <remarks>
        ///     A shared record is asked for before the others and again after them, since a remote that is starting can
        ///     answer for a while that nothing exists.
        /// </remarks>
        public override async Task AskAsync(CancellationToken ct)
        {
            if (_missing.Count == 0)
                return;

            await RequireSharedAsync(ct);
            var gone = new List<string>();
            foreach (var id in _missing.Keys)
            {
                if (await connector.FindOnRemoteAsync<T>(endpoint, id, ct) is not { } found || await IsReplacedAsync(found, ct))
                    gone.Add(id);
                else
                    connector._lookups.Remember(connector.LookupSource, id, now + LookUpAgainAfter);
            }

            await RequireSharedAsync(ct);
            _gone = gone;
        }

        private async Task RequireSharedAsync(CancellationToken ct)
        {
            if (await connector.FindOnRemoteAsync<T>(endpoint, _shared!, ct) is null)
                throw connector.FetchFailed(
                    endpoint, "the remote does not find a record it lists by its id", ConnectorSyncReason.AnswerUnreadable);
        }

        /// <remarks>
        ///     Of the glucose streams a remote shows one, and which one can change for a whole stretch, so a reading it
        ///     has is never taken for replaced.
        /// </remarks>
        private async Task<bool> IsReplacedAsync(T found, CancellationToken ct)
        {
            var around = new List<T>();
            await foreach (var page in connector.FetchPagesAsync<T>(
                endpoint, found.Timestamp - CopyWindow, found.Timestamp + CopyWindow, config, ct))
                around.AddRange(page);

            if (around.Any(record => record.Id == found.Id))
            {
                await CorrectAsync([found], ct);
                return false;
            }

            return type != SyncDataType.Glucose && around.Count > 0;
        }

        public override async Task DeleteAsync(CancellationToken ct)
        {
            if (_gone.Count == 0)
                return;

            var deleted = await copied.DeleteAsync<T>(connector.ConnectorSource, _gone, ct);
            connector._logger.LogInformation(
                "[{ConnectorSource}] Deleted {Deleted} {Type} records the remote no longer has",
                connector.ConnectorSource, deleted, type);
        }

        public override async Task StoreAsync(CancellationToken ct)
        {
            if (_uncopied.Count == 0)
                return;

            var records = ImportHelper.PrepareForImport(_uncopied.Values);
            var landed = await connector.PublishByRouteAsync(
                records, config, ct,
                publish: records is List<TempBasal>
                    ? (publisher, _, source, origin, token) => publisher.Treatments.PublishTempBasalsAsync(
                        records.Cast<TempBasal>(), source, origin, token, reconcile: false)
                    : null);
            connector.RecordPublishOutcome(result, type, records.Count, landed);
            if (!landed)
                return;

            foreach (var record in records)
                connector._lookups.Remember(connector.LookupSource, StoredAs(record.LegacyId!), now + LookUpAgainAfter);
        }

    }
}
