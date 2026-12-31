using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote.Services;

public partial class NocturneRemoteConnectorService
{
    private const string StepCountEndpoint = "/api/v4/StepCount";

    /// <summary>A row the remote lists.</summary>
    /// <param name="Key">The key the mirror stores it under, or null for one it cannot find again.</param>
    /// <param name="At">Its time.</param>
    /// <param name="Until">
    ///     The time a token limited to 24 hours is judged by, which is the end of what lasts, or null for a span that has
    ///     none: it is shown however old it is.
    /// </param>
    /// <param name="SyncIdentifier">The sync identifier the mirror stores it under.</param>
    /// <param name="Record">The record to store when the mirror does not hold it, or null for one it does not take.</param>
    private sealed record ListedRow(
        string? Key, DateTime At, DateTime? Until, string? SyncIdentifier = null, object? Record = null);

    /// <summary>How the rows of one kind are read from the remote.</summary>
    /// <param name="Type">The type its failures are logged as.</param>
    /// <param name="Kind">What is stored here.</param>
    /// <param name="Pages">
    ///     What the remote lists from a time to another, newest first. With no start it goes back far enough to find an
    ///     older row. With a category, only that one.
    /// </param>
    /// <param name="ExistsAsync">
    ///     Whether the remote has the row of a key, listed or not. Null for a kind it cannot be asked for by a key: what it
    ///     does not list is then no proof of a delete, so none of it is deleted here.
    /// </param>
    private sealed record RowSource(
        SyncDataType Type, CopiedRowKind Kind,
        Func<StateSpanCategory?, DateTime?, DateTime, CancellationToken, IAsyncEnumerable<ListedRow[]>> Pages,
        Func<string, CancellationToken, Task<bool>>? ExistsAsync)
    {
        /// <summary>The longest range one list covers.</summary>
        public TimeSpan Slice { get; init; } = MonthWindow;

        /// <summary>Whether the mirror can hold too many rows to read them all at once.</summary>
        public bool IsSeries { get; init; }

        /// <summary>Whether the comparison lists more than the crawl of a range, which reads one source of a series.</summary>
        public bool ListsMoreThanTheCrawl { get; init; }

        /// <summary>Whether a row was copied from the remote and its type is synced.</summary>
        public Func<CopiedRow, bool> IsFollowed { get; init; } = _ => true;

        /// <summary>
        ///     Stores what the remote lists and the mirror lacks, or null for a kind that is not compared that way. A crawl
        ///     resumes from the newest record the mirror has, so what the remote got late lies below that point. What it
        ///     gets for more than <see cref="MonthWindow"/> ago is copied by a sync of that range.
        /// </summary>
        public Func<IReadOnlyList<object>, CancellationToken, Task<bool>>? StoreAsync { get; init; }

        /// <summary>
        ///     Those of some keys that a row here is or was stored under, where a person can have moved a row out of the
        ///     time compared or deleted it. What a person did stays, so none of these is stored again. Null for a kind that
        ///     no page edits, which is stored without the proof of an older row too.
        /// </summary>
        public Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>>? TakenAsync { get; init; }

        /// <summary>
        ///     Whether the remote still has the row of a key, and the key of the listed row it shows for it. Null for a kind
        ///     whose list shows every row.
        /// </summary>
        public Func<string, IEnumerable<ListedRow>, CancellationToken, Task<(bool Exists, string? Shown)>>? ShownForAsync { get; init; }

        /// <summary>How many records are stored at a time.</summary>
        public int StorePageSize { get; init; } = 500;

        /// <summary>Whether the remote can say what it has.</summary>
        public Func<CancellationToken, Task<bool>> IsServedAsync { get; init; } = _ => Task.FromResult(true);
    }

    /// <summary>
    ///     The kinds of <paramref name="group"/> that <paramref name="types"/> store. The activity crawl stores the spans
    ///     of its categories, sleep and heart rates too, so with their own type switched off they follow the remote all
    ///     the same.
    /// </summary>
    private IEnumerable<RowSource> RowSources(
        ComparedGroup group, IReadOnlySet<SyncDataType> types, IConnectorPublisher publisher,
        NocturneRemoteConnectorConfiguration config, DateTime now)
    {
        var activity = types.Contains(SyncDataType.Activity);
        if (group == Series)
        {
            if (activity || types.Contains(SyncDataType.HeartRate))
                yield return SeriesRows<HeartRate>(
                    SyncDataType.HeartRate, CopiedRowKind.HeartRate, NocturneRemoteConstants.HeartRate,
                    NocturneRemoteConstants.HeartRateOfEverySource, heartRate => heartRate.Timestamp,
                    ImportHelper.PrepareSeriesForImport, heartRate => heartRate.SyncIdentifier, config);
            if (activity)
                yield return SeriesRows<StepCount>(
                    SyncDataType.Steps, CopiedRowKind.StepCount, StepCountEndpoint,
                    NocturneRemoteConstants.StepsOfEverySource, step => step.Timestamp,
                    ImportHelper.PrepareSeriesForImport, step => step.SyncIdentifier, config);
            if (types.Contains(SyncDataType.DeviceStatus))
                yield return new RowSource(
                    SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus,
                    (_, from, to, ct) => Rows(
                        FetchV1DeviceStatusPagesAsync(from, to, config, ct), status => new ListedRow(
                            status.Id, DeviceStatusTime(status) ?? now, DeviceStatusTime(status),
                            Record: DeviceStatusTime(status) is null ? null : status)),
                    async (id, ct) => (await FetchOrFailAsync<DeviceStatus[]>(
                            $"{V1DeviceStatusEndpoint}?count=1&find[_id]={Uri.EscapeDataString(id)}", V1DeviceStatusEndpoint, config, ct))
                        .Any(status => string.Equals(status.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    Slice = RecentWindow,
                    IsSeries = true,
                    StoreAsync = (records, ct) => StoreLateDeviceStatusesAsync(records.Cast<DeviceStatus>().ToList(), config, now, ct),
                    // The store itself leaves out one that a person deleted.
                    TakenAsync = (keys, ct) => publisher.Copied.GetHeldRowsAsync(CopiedRowKind.DeviceStatus, ConnectorSource, keys, ct),
                };
            yield break;
        }

        var spans = types.Contains(SyncDataType.StateSpans);
        bool IsSynced(StateSpanCategory? category) =>
            spans || category is StateSpanCategory.Exercise or StateSpanCategory.Illness
                or StateSpanCategory.Travel or StateSpanCategory.Motion;

        if (spans || activity)
            yield return new RowSource(
                SyncDataType.StateSpans, CopiedRowKind.StateSpan,
                (category, from, to, ct) => Rows(
                    FetchPagesAsync<StateSpan>(
                        category is null
                            ? NocturneRemoteConstants.StateSpans
                            : $"{NocturneRemoteConstants.StateSpans}?category={category}", from, to, config, ct),
                    span => new ListedRow(
                        ImportHelper.KeyOf(span) is { } key && ImportHelper.RemoteIdOf(key) is not null ? key : null,
                        span.StartTimestamp, span.EndTimestamp,
                        // A profile is stored as its activation, under another key.
                        Record: IsSynced(span.Category) && span.Category != StateSpanCategory.Profile ? span : null)),
                async (key, ct) => await FindOnRemoteAsync<StateSpan>(
                    NocturneRemoteConstants.StateSpans, ImportHelper.RemoteIdOf(key)!, ct) is not null)
            {
                IsFollowed = row => ImportHelper.RemoteIdOf(row.Key) is not null && IsSynced(row.Category),
                StoreAsync = (records, ct) => PublishByRouteAsync(
                    ImportHelper.PrepareStateSpansForImport(records.Cast<StateSpan>()), config, ct),
                TakenAsync = publisher.Metadata.GetTakenStateSpanKeysAsync,
                ShownForAsync = SpanShownForAsync,
            };

        if (spans)
            yield return new RowSource(
                SyncDataType.StateSpans, CopiedRowKind.ProfileActivation,
                (_, from, to, ct) => ActivationRowsAsync(from ?? to - MonthWindow, to, config, ct),
                ExistsAsync: null)
            {
                StoreAsync = (records, ct) => PublishByRouteAsync(records.Cast<ProfileActivation>().ToList(), config, ct),
                // The store itself refuses a switch that a person deleted.
                TakenAsync = (keys, ct) => publisher.Copied.GetHeldRowsAsync(CopiedRowKind.ProfileActivation, ConnectorSource, keys, ct),
            };

        if (activity || types.Contains(SyncDataType.Sleep))
            yield return new RowSource(
                SyncDataType.Sleep, CopiedRowKind.SleepSession,
                (_, from, to, ct) => Rows(
                    FetchPagesAsync<SleepSession>(NocturneRemoteConstants.SleepSessions, from, to, config, ct),
                    session => new ListedRow(
                        ActivityRouting.SleepActivityId(session), session.StartTime, session.EndTime, Record: session)),
                async (id, ct) => await FindOnRemoteAsync<SleepSession>(NocturneRemoteConstants.SleepSessions, id, ct) is not null)
            {
                // The remote finds a night by its row id alone.
                IsFollowed = row => Guid.TryParse(row.Key, out _),
                StoreAsync = async (records, ct) => await PublishByRouteAsync(
                    ImportHelper.PrepareSleepForImport(
                        await WithStagesAsync(records.Cast<SleepSession>(), config, ct)), config, ct),
                // Each night is read by its id, so one the remote fails to give costs no other.
                StorePageSize = 1,
                // The store itself refuses a night that a person deleted.
                TakenAsync = (keys, ct) => publisher.Copied.GetHeldRowsAsync(CopiedRowKind.SleepSession, ConnectorSource, keys, ct),
            };

        if (types.Contains(SyncDataType.Food))
            yield return new RowSource(
                SyncDataType.Food, CopiedRowKind.Food,
                (_, _, _, _) => new[] { _remoteFoods.Select(id => new ListedRow(id, default, default(DateTime))).ToArray() }.ToAsyncEnumerable(),
                async (id, ct) => await FindOnRemoteAsync<Food>(NocturneRemoteConstants.Foods, id, ct) is not null);
    }

    /// <remarks>A remote that predates activations lists none.</remarks>
    private async IAsyncEnumerable<ListedRow[]> ActivationRowsAsync(
        DateTime from, DateTime to, NocturneRemoteConnectorConfiguration config, [EnumeratorCancellation] CancellationToken ct)
    {
        if (await FetchAppliedProfileActivationsAsync(from, to, config, ct) is { } activations)
            yield return
            [
                .. activations.Select(ToProfileActivation).Select(activation => new ListedRow(
                    activation.SyncIdentifier, activation.StartTimestamp, activation.EndTimestamp, Record: activation)),
            ];
    }

    /// <summary>
    ///     Stores what the crawl went past. A status can hold nothing that is stored, which the publish of recent ones
    ///     leaves out, and one from before <see cref="BaseConnectorService{TConfig}.LiveSpan"/> is news to no client.
    /// </summary>
    private async Task<bool> StoreLateDeviceStatusesAsync(
        List<DeviceStatus> statuses, NocturneRemoteConnectorConfiguration config, DateTime now, CancellationToken ct)
    {
        foreach (var part in statuses.GroupBy(status => DeviceStatusTime(status) >= now - LiveSpan))
        {
            if (await PublishRecentByRouteAsync(part.ToList(), config, ct, part.Key ? null : WriteOrigin.Backfill) is null)
                return false;
        }

        return true;
    }

    /// <summary>The listed span that another source sent of the same event, as the deduplication of an instance joins spans.</summary>
    private async Task<(bool Exists, string? Shown)> SpanShownForAsync(string key, IEnumerable<ListedRow> listed, CancellationToken ct)
    {
        if (ImportHelper.RemoteIdOf(key) is not { } id
            || await FindOnRemoteAsync<StateSpan>(NocturneRemoteConstants.StateSpans, id, ct) is not { } found)
            return (false, null);

        TimeSpan Apart(ListedRow row) => (row.At - found.StartTimestamp).Duration();
        return (true, listed
            .Where(row => row.Record is StateSpan span && span.Category == found.Category
                && string.Equals(span.State, found.State, StringComparison.OrdinalIgnoreCase)
                && span.Metadata.IsSamePresetAs(found.Metadata)
                && Apart(row) <= DuplicateMatchingWindow.Width)
            .MinBy(Apart)?.Key);
    }

    /// <remarks>
    ///     A remote without <paramref name="everySource"/> lists one source a day. The records of the others look deleted
    ///     there, so nothing is compared.
    /// </remarks>
    private RowSource SeriesRows<T>(
        SyncDataType type, CopiedRowKind kind, string endpoint, string everySource, Func<T, DateTime> timeOf, Func<T, T> prepare,
        Func<T, string?> syncIdentifierOf,
        NocturneRemoteConnectorConfiguration config)
        where T : ProcessableDocumentBase =>
        new(type, kind,
            (_, from, to, ct) => Rows(FetchSeriesPagesAsync(everySource, timeOf, from, to, config, ct), record =>
            {
                prepare(record);
                return new ListedRow(record.Id, timeOf(record), timeOf(record), syncIdentifierOf(record), record);
            }),
            async (id, ct) => await FindOnRemoteAsync<T>(endpoint, id, ct) is not null)
        {
            Slice = RecentWindow,
            IsSeries = true,
            ListsMoreThanTheCrawl = true,
            IsServedAsync = ct => ServesEverySourceAsync(everySource, config, ct),
            StoreAsync = (records, ct) => PublishByRouteAsync(records.Cast<T>().ToList(), config, ct),
        };

    private static async IAsyncEnumerable<ListedRow[]> Rows<T>(IAsyncEnumerable<T[]> pages, Func<T, ListedRow> listed)
    {
        await foreach (var page in pages)
            yield return [.. page.Select(listed)];
    }

    /// <summary>
    ///     The <see cref="Comparison{T}"/> of what is no <see cref="IV4Record"/>. It deletes by the same proof: the
    ///     remote lists an older row that the mirror holds too, of the same category where it is a state span, since a
    ///     token can have the right to some categories only. What lasts must have ended there before the missing row
    ///     started, since a token limited to 24 hours sees it for as long as its end is in them, and an open one always.
    /// </summary>
    private sealed class RowComparison(
        NocturneRemoteConnectorService connector, RowSource source, ICopiedRecords copied, DateTime now) : Comparison
    {
        /// <summary>How far the time in a list can be from the time stored for the same row.</summary>
        private static readonly TimeSpan Rounding = TimeSpan.FromSeconds(1);

        private readonly Dictionary<string, CopiedRow> _missing = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _shared = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _gone = [];
        private readonly Dictionary<string, ListedRow> _uncopied = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<CopiedRow> _staying = [];
        private int _unsettled;

        /// <summary>The time of the oldest row met that the remote lists and the mirror holds.</summary>
        private DateTime? _oldestShared;

        public override SyncDataType Type => source.Type;

        public override int Missing => _missing.Count;

        public override int Unsettled => _unsettled;

        public override async Task CollectAsync(DateTime? from, DateTime? to, CancellationToken ct)
        {
            try
            {
                if (await source.IsServedAsync(ct))
                    await CollectServedAsync(from, to ?? now, stores: source.ListsMoreThanTheCrawl || to is null, ct);
            }
            catch (TokenLacksRightException)
            {
                // The crawl names the type to the person, and there is nothing to compare with.
                _missing.Clear();
                _uncopied.Clear();
            }
        }

        /// <param name="from">The oldest time compared, or null for the first row.</param>
        /// <param name="to">The newest time compared.</param>
        /// <param name="stores">
        ///     Whether what the mirror lacks is stored. The crawl of a range has just read all of it but for the sources of
        ///     a series, which it reads by a list of their own.
        /// </param>
        /// <param name="ct">Cancels the comparison.</param>
        private async Task CollectServedAsync(DateTime? from, DateTime to, bool stores, CancellationToken ct)
        {
            stores &= source.StoreAsync is not null;
            if (!stores && source.ExistsAsync is null)
                return;

            var missing = new List<CopiedRow>();
            var proofs = new Dictionary<StateSpanCategory, (string Key, DateTime Until)>();
            var lowest = from ?? (source.IsSeries ? to - MonthWindow : DateTime.UnixEpoch);
            for (var upper = to; upper >= lowest;)
            {
                var lower = source.IsSeries ? TimeBounds.Later(lowest, upper - source.Slice) : lowest;
                var stored = (await copied.GetRowsAsync(source.Kind, connector.ConnectorSource, lower, upper, ct))
                    .Where(source.IsFollowed)
                    .OrderByDescending(row => row.At)
                    .ToList();
                if (stores)
                {
                    await CompareAsync(stored, lower, upper, stores, missing, proofs, ct);
                    stored = [];
                }

                while (stored.Count > 0)
                {
                    var slice = source.Kind == CopiedRowKind.Food
                        ? stored
                        : [.. stored.TakeWhile(row => row.At >= stored[0].At - source.Slice)];
                    await CompareAsync(slice, slice[^1].At, slice[0].At, stores, missing, proofs, ct);
                    stored.RemoveRange(0, slice.Count);
                }

                upper = lower - TimeSpan.FromMicroseconds(1);
            }

            if (source.TakenAsync is not null)
                await RequireOlderSharedToStoreAsync(ct);

            foreach (var group in missing.GroupBy(row => row.Category))
            {
                var rows = group.OrderByDescending(row => row.At).ToList();
                if (proofs.TryGetValue(group.Key ?? default, out var proof))
                    Confirm(rows.Where(row => proof.Until <= row.At), proof.Key);
                rows.RemoveAll(row => _missing.ContainsKey(row.Key));
                if (rows.Count > 0 && await OlderSharedAsync(group.Key, rows[^1].At, ct) is { } older)
                    Confirm(rows, older);
            }
        }

        private async Task CompareAsync(
            List<CopiedRow> stored, DateTime from, DateTime to, bool stores, List<CopiedRow> missing,
            Dictionary<StateSpanCategory, (string Key, DateTime Until)> proofs, CancellationToken ct)
        {
            var listed = new Dictionary<string, ListedRow>(StringComparer.OrdinalIgnoreCase);
            await foreach (var page in source.Pages(null, from - Rounding, to + Rounding, ct))
            {
                foreach (var row in page.Where(row => row.Key is not null))
                    listed[row.Key!] = row;
            }

            var identifiers = listed.Values.Select(row => row.SyncIdentifier).OfType<string>().ToHashSet(StringComparer.Ordinal);
            foreach (var row in stored)
            {
                if (listed.TryGetValue(row.Key, out var there))
                {
                    if (_oldestShared is null || there.At < _oldestShared)
                        _oldestShared = there.At;
                    if (there.Until is { } until
                        && (!proofs.TryGetValue(row.Category ?? default, out var proof) || until < proof.Until))
                        proofs[row.Category ?? default] = (row.Key, until);
                }
                else if (source.ExistsAsync is not null && !row.EditedByPerson
                    && (row.SyncIdentifier is not { } identifier || !identifiers.Contains(identifier))
                    && !connector._lookups.LookedUpRecently(connector.LookupSource, LookupKey(row.Key), now))
                    missing.Add(row);
            }

            if (!stores)
                return;

            var held = stored.Select(row => row.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var heldIdentifiers = stored.Select(row => row.SyncIdentifier).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var lacking = new Dictionary<string, ListedRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, row) in listed)
            {
                if (row.Record is not null && row.At >= from && row.At <= to && !held.Contains(key)
                    && (row.SyncIdentifier is not { } identifier || !heldIdentifiers.Contains(identifier))
                    && !connector._lookups.LookedUpRecently(connector.LookupSource, StoredAs(key), now))
                    lacking[key] = row;
            }

            if (lacking.Count > 0 && source.TakenAsync is { } takenAsync)
            {
                foreach (var key in await takenAsync(lacking.Keys, ct))
                    lacking.Remove(key);
                await LeaveOutReplacementsAsync(lacking, listed, ct);
            }

            foreach (var (key, row) in lacking)
                _uncopied[key] = row;
        }

        /// <summary>
        ///     Leaves out what the remote has from before every row both hold. It is stored on the same proof as a record:
        ///     the address can name another instance now.
        /// </summary>
        private async Task RequireOlderSharedToStoreAsync(CancellationToken ct)
        {
            if (_uncopied.Count == 0)
                return;

            var lowest = _uncopied.Values.Min(row => row.At);
            if (_oldestShared <= lowest || await OlderSharedAsync(null, lowest, ct, over: false) is not null)
                return;

            foreach (var (key, row) in _uncopied.ToList())
                if (_oldestShared is not { } shared || row.At < shared)
                    _uncopied.Remove(key);
        }

        /// <summary>
        ///     As <see cref="WithoutReplacementsAsync"/>, for what is no <see cref="IV4Record"/>. When the remote does not say
        ///     what it shows, what can stand for the changed row waits for a comparison where it does.
        /// </summary>
        private async Task LeaveOutReplacementsAsync(
            Dictionary<string, ListedRow> lacking, Dictionary<string, ListedRow> listed, CancellationToken ct)
        {
            if (lacking.Count == 0)
                return;

            var changed = await copied.GetRowsChangedByPersonAsync(
                source.Kind, connector.ConnectorSource, lacking.Values.Min(row => row.At) - DuplicateMatchingWindow.Width,
                lacking.Values.Max(row => row.At) + DuplicateMatchingWindow.Width, ct);
            var failed = 0;
            foreach (var row in changed.Where(row => !listed.ContainsKey(row.Key)))
            {
                var near = lacking
                    .Where(other => (other.Value.At - row.At).Duration() <= DuplicateMatchingWindow.Width
                        && IsOfOneKind(row, other.Value.Record!))
                    .Select(other => other.Key)
                    .ToList();
                if (near.Count == 0)
                    continue;

                var standsFor = near.Find(key => RecordTime.AtMillisecond(lacking[key].At) == RecordTime.AtMillisecond(row.At));
                if (source.ShownForAsync is { } shownForAsync)
                {
                    var answered = false;
                    try
                    {
                        if (failed <= MaxFailedLookups)
                        {
                            if (await shownForAsync(row.Key, listed.Values, ct) is { Exists: true } found)
                                standsFor = found.Shown;
                            answered = true;
                        }
                    }
                    catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                    {
                        connector._logger.LogWarning(ex,
                            "[{ConnectorSource}] The remote did not say whether it still has a {Kind} a person changed here",
                            connector.ConnectorSource, source.Kind);
                        failed++;
                    }

                    if (!answered)
                    {
                        near.ForEach(key => lacking.Remove(key));
                        continue;
                    }
                }

                if (standsFor is not null && lacking.Remove(standsFor))
                    connector._logger.LogInformation(
                        "[{ConnectorSource}] Left out a {Kind} the remote has in place of one a person changed here",
                        connector.ConnectorSource, source.Kind);
            }
        }

        private void Confirm(IEnumerable<CopiedRow> rows, string shared)
        {
            foreach (var row in rows)
            {
                _shared.Add(shared);
                _missing[row.Key] = row;
            }
        }

        /// <summary>The key of a row from before <paramref name="at"/>, which the remote lists and the mirror holds, or null.</summary>
        /// <param name="category">The category of the row, or null for any.</param>
        /// <param name="at">The latest time of the row.</param>
        /// <param name="ct">Cancels the read.</param>
        /// <param name="over">
        ///     Whether the row must have ended by then, as the proof of a delete needs. That the remote is the instance the
        ///     mirror copied is shown by one that still runs too, such as the switch a temporary one was set over.
        /// </param>
        private async Task<string?> OlderSharedAsync(StateSpanCategory? category, DateTime at, CancellationToken ct, bool over = true)
        {
            await foreach (var page in source.Pages(category, null, at, ct))
            {
                string[] keys = [.. page.Where(row => over ? row.Until <= at : row.At <= at).Select(row => row.Key).OfType<string>()];
                return (await copied.GetHeldRowsAsync(source.Kind, connector.ConnectorSource, keys, ct)).FirstOrDefault();
            }

            return null;
        }

        private string StoredAs(string key) => $"stored:{LookupKey(key)}";

        private string LookupKey(string key) => $"{source.Kind}:{key}";

        public override Task<DateTime?> CollectStretchAsync(DateTime? from, DateTime? top, CancellationToken ct) =>
            throw new NotSupportedException($"The history of {source.Kind} is not walked.");

        /// <remarks>As for a record: shared rows are asked for before the others and again after them.</remarks>
        public override async Task AskAsync(CancellationToken ct)
        {
            if (_missing.Count == 0)
                return;

            _unsettled = Missing;
            await RequireSharedAsync(ct);
            var failed = 0;
            foreach (var key in _missing.Keys)
            {
                if (failed > MaxFailedLookups)
                {
                    _staying.Add(_missing[key]);
                    failed++;
                    continue;
                }

                try
                {
                    if (await source.ExistsAsync!(key, ct))
                        connector._lookups.Remember(connector.LookupSource, LookupKey(key), now + LookUpAgainAfter);
                    else
                        _gone.Add(key);
                }
                catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                {
                    connector._logger.LogWarning(ex,
                        "[{ConnectorSource}] The remote did not say whether it still has a {Kind}; keeping it",
                        connector.ConnectorSource, source.Kind);
                    _staying.Add(_missing[key]);
                    failed++;
                }
            }

            await RequireSharedAsync(ct);
            _unsettled = failed;
        }

        private async Task RequireSharedAsync(CancellationToken ct)
        {
            foreach (var key in _shared)
            {
                if (!await source.ExistsAsync!(key, ct))
                    throw connector.FetchFailed(
                        source.Kind.ToString(), "the remote does not find a record it lists by its id", ConnectorSyncReason.AnswerUnreadable);
            }
        }

        public override void KeepMissing()
        {
            _unsettled = Missing;
            _staying.AddRange(_missing.Values);
        }

        public override async Task DeleteAsync(CancellationToken ct)
        {
            if (_gone.Count == 0)
                return;

            var deleted = await copied.DeleteRowsAsync(source.Kind, connector.ConnectorSource, _gone, ct);
            connector._logger.LogInformation(
                "[{ConnectorSource}] Deleted {Deleted} {Kind} rows the remote no longer has",
                connector.ConnectorSource, deleted, source.Kind);
        }

        /// <remarks>
        ///     A record of the source or category and the time of a row that stays because the remote did not say is left
        ///     out: it can be the same one under a new id.
        /// </remarks>
        public override async Task StoreAsync(CancellationToken ct)
        {
            if (source.StoreAsync is not { } store)
                return;

            var staying = _staying.ToLookup(row => RecordTime.AtMillisecond(row.At));
            var stored = _uncopied.Where(row => !staying[RecordTime.AtMillisecond(row.Value.At)]
                .Any(old => IsOfOneKind(old, row.Value.Record!)));
            var failed = 0;
            foreach (var page in stored.Chunk(source.StorePageSize))
            {
                try
                {
                    if (connector.BackfillBudgetSpent || !await store([.. page.Select(row => row.Value.Record!)], ct))
                        return;
                }
                catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                {
                    connector._logger.LogWarning(ex,
                        "[{ConnectorSource}] The remote did not give a {Kind} it lists; asking again at the next comparison",
                        connector.ConnectorSource, source.Kind);
                    if (++failed > MaxFailedLookups)
                        return;
                    continue;
                }

                foreach (var (key, _) in page)
                    connector._lookups.Remember(connector.LookupSource, StoredAs(key), now + LookUpAgainAfter);
            }
        }

        private static bool IsOfOneKind(CopiedRow old, object record) => record switch
        {
            StateSpan span => old.Category == span.Category,
            HeartRate heartRate => old.OriginSource is null || old.OriginSource == heartRate.OriginSource,
            StepCount step => old.OriginSource is null || old.OriginSource == step.OriginSource,
            _ => true,
        };
    }
}
