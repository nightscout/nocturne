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

    /// <summary>A row the remote lists, as the key and the sync identifier the mirror stores it under.</summary>
    private sealed record ListedRow(string? Key, string? SyncIdentifier = null);

    /// <summary>How the rows of one kind are read from the remote.</summary>
    /// <param name="Type">The type its failures are logged as.</param>
    /// <param name="Kind">What is stored here.</param>
    /// <param name="Pages">
    ///     What the remote lists from a time, or from its first record, to another, newest first. With a category, only
    ///     that one.
    /// </param>
    /// <param name="ExistsAsync">Whether the remote has the row of a key, listed or not.</param>
    private sealed record RowSource(
        SyncDataType Type, CopiedRowKind Kind,
        Func<StateSpanCategory?, DateTime?, DateTime, CancellationToken, IAsyncEnumerable<ListedRow[]>> Pages,
        Func<string, CancellationToken, Task<bool>> ExistsAsync)
    {
        /// <summary>The longest range one list covers.</summary>
        public TimeSpan Slice { get; init; } = MonthWindow;

        /// <summary>Whether the mirror can hold too many rows to read them all at once.</summary>
        public bool IsSeries { get; init; }

        /// <summary>Whether a row was copied from the remote and its type is synced.</summary>
        public Func<CopiedRow, bool> IsFollowed { get; init; } = _ => true;

        /// <summary>Whether the remote can say what it has.</summary>
        public Func<CancellationToken, Task<bool>> IsServedAsync { get; init; } = _ => Task.FromResult(true);
    }

    /// <summary>
    ///     The kinds of <paramref name="group"/> that <paramref name="types"/> store. The activity crawl stores the spans
    ///     of its categories, sleep and heart rates too, so with their own type switched off they follow the remote all
    ///     the same.
    /// </summary>
    private IEnumerable<RowSource> RowSources(
        ComparedGroup group, IReadOnlySet<SyncDataType> types, NocturneRemoteConnectorConfiguration config)
    {
        var activity = types.Contains(SyncDataType.Activity);
        if (group == Series)
        {
            if (activity || types.Contains(SyncDataType.HeartRate))
                yield return SeriesRows<HeartRate>(
                    SyncDataType.HeartRate, CopiedRowKind.HeartRate, NocturneRemoteConstants.HeartRate,
                    NocturneRemoteConstants.HeartRateOfEverySource, heartRate => heartRate.Timestamp,
                    heartRate => new ListedRow(heartRate.Id, heartRate.SyncIdentifier), config);
            if (activity)
                yield return SeriesRows<StepCount>(
                    SyncDataType.Steps, CopiedRowKind.StepCount, StepCountEndpoint,
                    NocturneRemoteConstants.StepsOfEverySource, step => step.Timestamp,
                    step => new ListedRow(step.Id, step.SyncIdentifier), config);
            if (types.Contains(SyncDataType.DeviceStatus))
                yield return new RowSource(
                    SyncDataType.DeviceStatus, CopiedRowKind.DeviceStatus,
                    (_, from, to, ct) => Rows(
                        FetchV1DeviceStatusPagesAsync(from, to, config, ct), status => new ListedRow(status.Id)),
                    async (id, ct) => (await FetchOrFailAsync<DeviceStatus[]>(
                            $"{V1DeviceStatusEndpoint}?count=1&find[_id]={Uri.EscapeDataString(id)}", V1DeviceStatusEndpoint, config, ct))
                        .Any(status => string.Equals(status.Id, id, StringComparison.OrdinalIgnoreCase)))
                {
                    Slice = RecentWindow,
                    IsSeries = true,
                };
            yield break;
        }

        var spans = types.Contains(SyncDataType.StateSpans);
        if (spans || activity)
            yield return new RowSource(
                SyncDataType.StateSpans, CopiedRowKind.StateSpan,
                (category, from, to, ct) => Rows(
                    FetchPagesAsync<StateSpan>(
                        category is null
                            ? NocturneRemoteConstants.StateSpans
                            : $"{NocturneRemoteConstants.StateSpans}?category={category}", from, to, config, ct),
                    span => new ListedRow(ImportHelper.KeyOf(span) is { } key && ImportHelper.RemoteIdOf(key) is not null ? key : null)),
                async (key, ct) => await FindOnRemoteAsync<StateSpan>(
                    NocturneRemoteConstants.StateSpans, ImportHelper.RemoteIdOf(key)!, ct) is not null)
            {
                IsFollowed = row => ImportHelper.RemoteIdOf(row.Key) is not null
                    && (spans || row.Category is StateSpanCategory.Exercise or StateSpanCategory.Illness
                        or StateSpanCategory.Travel or StateSpanCategory.Motion),
            };

        if (activity || types.Contains(SyncDataType.Sleep))
            yield return new RowSource(
                SyncDataType.Sleep, CopiedRowKind.SleepSession,
                (_, from, to, ct) => Rows(
                    FetchPagesAsync<SleepSession>(NocturneRemoteConstants.SleepSessions, from, to, config, ct),
                    session => new ListedRow(ActivityRouting.SleepActivityId(session))),
                async (id, ct) => await FindOnRemoteAsync<SleepSession>(NocturneRemoteConstants.SleepSessions, id, ct) is not null)
            {
                // The remote finds a night by its row id alone.
                IsFollowed = row => Guid.TryParse(row.Key, out _),
            };

        if (types.Contains(SyncDataType.Food))
            yield return new RowSource(
                SyncDataType.Food, CopiedRowKind.Food,
                (_, _, _, _) => new[] { _remoteFoods.Select(id => new ListedRow(id)).ToArray() }.ToAsyncEnumerable(),
                async (id, ct) => await FindOnRemoteAsync<Food>(NocturneRemoteConstants.Foods, id, ct) is not null);
    }

    /// <remarks>
    ///     A remote without <paramref name="everySource"/> lists one source a day. The records of the others look deleted
    ///     there, so nothing is compared.
    /// </remarks>
    private RowSource SeriesRows<T>(
        SyncDataType type, CopiedRowKind kind, string endpoint, string everySource, Func<T, DateTime> timeOf, Func<T, ListedRow> listed,
        NocturneRemoteConnectorConfiguration config)
        where T : ProcessableDocumentBase =>
        new(type, kind,
            (_, from, to, ct) => Rows(FetchSeriesPagesAsync(everySource, timeOf, from, to, config, ct), listed),
            async (id, ct) => await FindOnRemoteAsync<T>(endpoint, id, ct) is not null)
        {
            Slice = RecentWindow,
            IsSeries = true,
            IsServedAsync = ct => ServesEverySourceAsync(everySource, config, ct),
        };

    private static async IAsyncEnumerable<ListedRow[]> Rows<T>(IAsyncEnumerable<T[]> pages, Func<T, ListedRow> listed)
    {
        await foreach (var page in pages)
            yield return [.. page.Select(listed)];
    }

    /// <summary>
    ///     The <see cref="Comparison{T}"/> of what is no <see cref="IV4Record"/>. It only deletes, by the same proof: the
    ///     remote lists an older row that the mirror holds too, of the same category where it is a state span, since a
    ///     token can have the right to some categories only. Whether a span has ended on either side plays no part: rows
    ///     are compared by their ids.
    /// </summary>
    private sealed class RowComparison(
        NocturneRemoteConnectorService connector, RowSource source, ICopiedRecords copied, DateTime now) : Comparison
    {
        /// <summary>How far the time in a list can be from the time stored for the same row.</summary>
        private static readonly TimeSpan Rounding = TimeSpan.FromSeconds(1);

        private readonly Dictionary<string, CopiedRow> _missing = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _shared = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _gone = [];
        private int _unsettled;

        public override SyncDataType Type => source.Type;

        public override int Missing => _missing.Count;

        public override int Unsettled => _unsettled;

        public override async Task CollectAsync(DateTime? from, DateTime? to, CancellationToken ct)
        {
            try
            {
                if (await source.IsServedAsync(ct))
                    await CollectServedAsync(from, to ?? now, ct);
            }
            catch (TokenLacksRightException)
            {
                // The crawl names the type to the person, and there is nothing to compare with.
                _missing.Clear();
            }
        }

        private async Task CollectServedAsync(DateTime? from, DateTime to, CancellationToken ct)
        {
            // Newest first, so a row that both hold is older than those that wait.
            var waiting = new Dictionary<StateSpanCategory, List<CopiedRow>>();
            var lowest = from ?? (source.IsSeries ? to - MonthWindow : DateTime.UnixEpoch);
            for (var upper = to; upper >= lowest;)
            {
                var lower = source.IsSeries ? TimeBounds.Later(lowest, upper - source.Slice) : lowest;
                var stored = (await copied.GetRowsAsync(source.Kind, connector.ConnectorSource, lower, upper, ct))
                    .Where(source.IsFollowed)
                    .OrderByDescending(row => row.At)
                    .ToList();
                while (stored.Count > 0)
                {
                    var slice = source.Kind == CopiedRowKind.Food
                        ? stored
                        : [.. stored.TakeWhile(row => row.At >= stored[0].At - source.Slice)];
                    await CompareAsync(slice, waiting, ct);
                    stored.RemoveRange(0, slice.Count);
                }

                upper = lower - TimeSpan.FromMicroseconds(1);
            }

            foreach (var (category, rows) in waiting.Where(group => group.Value.Count > 0))
            {
                if (await OlderSharedAsync(source.Kind == CopiedRowKind.StateSpan ? category : null, rows[^1].At, ct) is { } shared)
                    Confirm(rows, shared);
            }
        }

        private async Task CompareAsync(
            List<CopiedRow> stored, Dictionary<StateSpanCategory, List<CopiedRow>> waiting, CancellationToken ct)
        {
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var page in source.Pages(null, stored[^1].At - Rounding, stored[0].At + Rounding, ct))
            {
                listed.UnionWith(page.Select(row => row.Key).OfType<string>());
                identifiers.UnionWith(page.Select(row => row.SyncIdentifier).OfType<string>());
            }

            bool IsListed(CopiedRow row) =>
                listed.Contains(row.Key) || (row.SyncIdentifier is { } identifier && identifiers.Contains(identifier));

            // Foods have no time there, so any that both hold is proof for the others.
            foreach (var row in source.Kind == CopiedRowKind.Food ? stored.OrderBy(IsListed) : stored.AsEnumerable())
            {
                if (!waiting.TryGetValue(row.Category ?? default, out var rows))
                    waiting[row.Category ?? default] = rows = [];
                if (listed.Contains(row.Key))
                    Confirm(rows, row.Key);
                else if (!IsListed(row) && !row.EditedByPerson
                    && !connector._lookups.LookedUpRecently(connector.LookupSource, LookupKey(row.Key), now))
                    rows.Add(row);
            }
        }

        private void Confirm(List<CopiedRow> rows, string shared)
        {
            if (rows.Count == 0)
                return;

            _shared.Add(shared);
            foreach (var row in rows)
                _missing[row.Key] = row;
            rows.Clear();
        }

        /// <summary>The key of a row at or before <paramref name="at"/> that the remote lists and the mirror holds, or null.</summary>
        private async Task<string?> OlderSharedAsync(StateSpanCategory? category, DateTime at, CancellationToken ct)
        {
            await foreach (var page in source.Pages(category, null, at, ct))
            {
                string[] keys = [.. page.Select(row => row.Key).OfType<string>()];
                return (await copied.GetHeldRowsAsync(source.Kind, connector.ConnectorSource, keys, ct)).FirstOrDefault();
            }

            return null;
        }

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
                    failed++;
                    continue;
                }

                try
                {
                    if (await source.ExistsAsync(key, ct))
                        connector._lookups.Remember(connector.LookupSource, LookupKey(key), now + LookUpAgainAfter);
                    else
                        _gone.Add(key);
                }
                catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                {
                    connector._logger.LogWarning(ex,
                        "[{ConnectorSource}] The remote did not say whether it still has a {Kind}; keeping it",
                        connector.ConnectorSource, source.Kind);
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
                if (!await source.ExistsAsync(key, ct))
                    throw connector.FetchFailed(
                        source.Kind.ToString(), "the remote does not find a record it lists by its id", ConnectorSyncReason.AnswerUnreadable);
            }
        }

        public override void KeepMissing() => _unsettled = Missing;

        public override async Task DeleteAsync(CancellationToken ct)
        {
            if (_gone.Count == 0)
                return;

            var deleted = await copied.DeleteRowsAsync(source.Kind, connector.ConnectorSource, _gone, ct);
            connector._logger.LogInformation(
                "[{ConnectorSource}] Deleted {Deleted} {Kind} rows the remote no longer has",
                connector.ConnectorSource, deleted, source.Kind);
        }

        public override Task StoreAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
