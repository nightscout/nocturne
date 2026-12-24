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
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote.Services;

public partial class NocturneRemoteConnectorService
{
    /// <summary>How far below now every sync checks the stored records of a type, so a dose deleted there soon stops counting.</summary>
    internal static readonly TimeSpan CheckedEverySync = TimeSpan.FromDays(1);

    /// <summary>
    ///     The records of one type a sync asks the remote for by id. The rest wait for the next sync, which finds
    ///     them still missing.
    /// </summary>
    internal const int LookupsPerType = 50;

    /// <summary>
    ///     When a record is looked up, or sent to the store, again after that changed nothing: the remote holds one it
    ///     does not list, such as a copy it hides behind another source's, or the store refused one it lists.
    /// </summary>
    private static readonly TimeSpan LookUpAgainAfter = TimeSpan.FromHours(6);

    /// <summary>The records of the types whose deletes are followed, in the order of <see cref="WatermarkResumed"/>.</summary>
    private static readonly SyncDataType[] FollowsDeletes =
    [
        SyncDataType.Glucose, SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.BasalInjections,
        SyncDataType.CarbIntake, SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents,
    ];

    /// <summary>
    ///     How often the whole stored history of a type is checked. Glucose has hundreds of records a day, so its
    ///     walk costs as much as a first sync.
    /// </summary>
    private static TimeSpan WalkEvery(SyncDataType type) => TimeSpan.FromDays(type == SyncDataType.Glucose ? 7 : 1);

    private static string WalkedDownToKey(SyncDataType type) => $"{type}DeletesWalkedDownTo";

    private static string WalkedKey(SyncDataType type) => $"{type}DeletesWalked";

    /// <inheritdoc />
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        FollowsDeletes
            .SelectMany(type => new[] { (Key: WalkedDownToKey(type), Type: type), (Key: WalkedKey(type), Type: type) })
            .ToDictionary(stamp => stamp.Key, stamp => (IReadOnlyCollection<SyncDataType>)[stamp.Type]);

    private RecordLookupSource LookupSource => new(_tenant.TenantId, ServiceName, _resolvedBaseUrl ?? string.Empty);

    /// <summary>
    ///     Deletes the stored records of <paramref name="type"/> that the remote no longer has, and stores those it
    ///     lists beside them that were never copied: an edit there can replace a record by one with a new id at the old
    ///     time, below where the crawl resumes. Every sync checks <see cref="CheckedEverySync"/>, and one more stretch
    ///     of the whole history, which starts again after <see cref="WalkEvery"/>.
    /// </summary>
    /// <remarks>
    ///     The remote does not say what it deleted: a list of it is kept from a credential that may only read. So the
    ///     mirror compares what it stored with what the remote lists, and asks for each record that is missing.
    ///     Neither answer is proof by itself. A credential limited to 24 hours, and an address that now names
    ///     another instance, list none of the older records and answer that they do not exist. A record is
    ///     therefore deleted, or stored, only when the remote lists an older one the mirror also holds, and the read
    ///     by id is trusted only once it finds a record both hold.
    ///     <para>
    ///     A remote that fails to answer deletes nothing, and leaves the sync's result alone: the crawl before it has
    ///     read what is new.
    ///     </para>
    /// </remarks>
    private async Task FollowDeletesAsync<T>(
        SyncDataType type, string endpoint, NocturneRemoteConnectorConfiguration config, SyncResult result,
        CancellationToken ct) where T : class, IV4Record
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return;

        var now = Clock.GetUtcNow().UtcDateTime;
        var check = new DeleteCheck<T>(type, endpoint, publisher.Copied, config, result, now);
        try
        {
            if (!await CheckRecentAsync(check, ct) || BackfillBudgetSpent)
                return;

            var walkedDownTo = await ResumeStampAsync(WalkedDownToKey(type), ct);
            if (walkedDownTo is null
                && !FullWalkSchedule.IsDue(await ResumeStampAsync(WalkedKey(type), ct), WalkEvery(type), Clock.GetUtcNow()))
                return;

            var (done, next) = await WalkStretchAsync(check, walkedDownTo, ct);
            if (done && next is null)
                await SetResumeStampsAsync(
                    new Dictionary<string, DateTime?> { [WalkedDownToKey(type)] = null, [WalkedKey(type)] = now }, ct);
            else if (done)
                await SetResumeStampAsync(WalkedDownToKey(type), next, ct);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] The remote did not say which {Type} records it still has; following no more deletes in this sync",
                ConnectorSource, type);
        }
    }

    private sealed class DeleteCheck<T>(
        SyncDataType type, string endpoint, ICopiedRecords copied, NocturneRemoteConnectorConfiguration config,
        SyncResult result, DateTime now)
    {
        public SyncDataType Type => type;
        public string Endpoint => endpoint;
        public ICopiedRecords Copied => copied;
        public NocturneRemoteConnectorConfiguration Config => config;
        public SyncResult Result => result;
        public DateTime Now => now;

        public int LookupsLeft { get; set; } = LookupsPerType;

        /// <summary>Whether a read by id has found a record both sides hold.</summary>
        public bool LookupTrusted { get; set; }
    }

    /// <returns>Whether every stored record of the last <see cref="CheckedEverySync"/> was checked.</returns>
    private async Task<bool> CheckRecentAsync<T>(DeleteCheck<T> check, CancellationToken ct) where T : class, IV4Record
    {
        var floor = check.Now - CheckedEverySync;
        DateTime? top = null;
        while (true)
        {
            var stored = await check.Copied.GetNewestAsync<T>(ConnectorSource, top, check.Config.MaxCount, ct);
            var recent = stored.TakeWhile(record => record.At >= floor).ToList();
            if (recent.Count == 0)
                return true;
            if (!await CheckStretchAsync(check, recent, top, ct))
                return false;
            if (recent.Count < check.Config.MaxCount)
                return true;
            top = Below(recent);
        }
    }

    /// <summary>
    ///     Checks the newest stored records at or before <paramref name="top"/>: a page of them, or those within the
    ///     widest range one list request may ask for.
    /// </summary>
    /// <returns>Whether all of them were checked, and where the next stretch starts, or null when none is left.</returns>
    private async Task<(bool Done, DateTime? Next)> WalkStretchAsync<T>(
        DeleteCheck<T> check, DateTime? top, CancellationToken ct) where T : class, IV4Record
    {
        var stored = await check.Copied.GetNewestAsync<T>(ConnectorSource, top, check.Config.MaxCount, ct);
        if (stored.Count == 0)
            return (true, null);

        var floor = stored[0].At - TimeSpan.FromDays(V4ApiLimits.MaxDateSpanDays);
        var stretch = stored.TakeWhile(record => record.At > floor).ToList();
        var done = await CheckStretchAsync(check, stretch, top, ct);
        return (done, stretch.Count == stored.Count && stored.Count < check.Config.MaxCount ? null : Below(stretch));
    }

    /// <summary>
    ///     Where the records after <paramref name="stretch"/> are read from: its oldest time, which more records than
    ///     it holds can share, unless all of it is at that time.
    /// </summary>
    private static DateTime Below(List<CopiedRecord> stretch) =>
        stretch[^1].At < stretch[0].At ? stretch[^1].At : stretch[^1].At - TimeSpan.FromMilliseconds(1);

    /// <param name="check">The check this stretch is part of.</param>
    /// <param name="stored">Stored records, newest first, with none left out between them.</param>
    /// <param name="top">The newest time the remote is asked for, or null for now.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns>Whether each missing record was looked up, and the store took what it lacked.</returns>
    private async Task<bool> CheckStretchAsync<T>(
        DeleteCheck<T> check, List<CopiedRecord> stored, DateTime? top, CancellationToken ct) where T : class, IV4Record
    {
        var oldest = stored[^1].At;
        var listed = new Dictionary<string, T>(StringComparer.Ordinal);
        await foreach (var page in FetchPagesAsync<T>(
            check.Endpoint, oldest, top ?? TimeBounds.Later(check.Now, stored[0].At), check.Config, ct))
        {
            foreach (var record in page)
                listed[record.Id.ToString()] = record;
        }

        var missing = stored
            .Where(record => !record.EditedByPerson && !listed.ContainsKey(record.LegacyId)
                && !_lookups.LookedUpRecently(LookupSource, record.LegacyId, check.Now))
            .ToList();
        var uncopied = await UncopiedAsync(check, stored, listed, ct);
        if (missing.Count == 0 && uncopied.Count == 0)
            return true;

        var shared = stored.LastOrDefault(record => listed.ContainsKey(record.LegacyId));
        var lowest = missing.Select(record => record.At).Concat(uncopied.Select(record => record.Timestamp)).Min();
        if ((shared is null || lowest < shared.At) && await OlderSharedAsync(check, oldest, ct) is { } older)
            shared = new CopiedRecord(older, DateTime.MinValue, EditedByPerson: false);
        if (shared is null)
            return true;

        missing.RemoveAll(record => record.At < shared.At);
        uncopied.RemoveAll(record => record.Timestamp < shared.At);
        var allLookedUp = missing.Count <= check.LookupsLeft;
        if (missing.Count > 0 && !await DeleteGoneAsync(check, [.. missing.Take(check.LookupsLeft)], shared.LegacyId, ct))
            return false;

        return await StoreAsync(check, uncopied, ct) && allLookedUp;
    }

    /// <summary>The id of a record at or before <paramref name="at"/> that the remote lists and the mirror holds, or null.</summary>
    private async Task<string?> OlderSharedAsync<T>(DeleteCheck<T> check, DateTime at, CancellationToken ct)
        where T : class, IV4Record
    {
        var page = await FetchOrFailAsync<PaginatedResponse<T>>(
            BuildPaginatedUrl(check.Endpoint, null, at, check.Config.MaxCount, 0), check.Endpoint, check.Config, ct);
        string[] ids = [.. (page.Data ?? []).Select(record => record.Id.ToString())];
        if (ids.Length == 0)
            return null;

        var held = await check.Copied.GetHeldAsync<T>(ids, ct);
        return ids.FirstOrDefault(held.Held.Contains);
    }

    /// <summary>Deletes those of <paramref name="missing"/> that the remote answers it does not have.</summary>
    /// <param name="check">The check the records are part of.</param>
    /// <param name="missing">Stored records the remote did not list.</param>
    /// <param name="shared">A record the remote listed, which its read by id has to find.</param>
    /// <param name="ct">Cancels the lookups.</param>
    /// <returns>False when the read by id cannot be trusted.</returns>
    private async Task<bool> DeleteGoneAsync<T>(
        DeleteCheck<T> check, IReadOnlyList<CopiedRecord> missing, string shared, CancellationToken ct)
        where T : class, IV4Record
    {
        if (!check.LookupTrusted && !await RemoteHasAsync(check.Endpoint, shared, ct))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] The remote does not find a {Type} record it lists by its id; deleting none",
                ConnectorSource, check.Type);
            return false;
        }

        check.LookupTrusted = true;
        var gone = new List<string>();
        try
        {
            foreach (var record in missing)
            {
                check.LookupsLeft--;
                // Also of a lookup that fails, so one that always does cannot keep the records after it from their turn.
                _lookups.Remember(LookupSource, record.LegacyId, check.Now + LookUpAgainAfter);
                if (!await RemoteHasAsync(check.Endpoint, record.LegacyId, ct))
                    gone.Add(record.LegacyId);
            }
        }
        finally
        {
            if (gone.Count > 0 && !ct.IsCancellationRequested)
            {
                var deleted = await check.Copied.DeleteAsync<T>(ConnectorSource, gone, ct);
                _logger.LogInformation(
                    "[{ConnectorSource}] Deleted {Deleted} {Type} records the remote no longer has",
                    ConnectorSource, deleted, check.Type);
            }
        }

        return true;
    }

    /// <summary>
    ///     Whether the remote has the record <paramref name="id"/>, deleted ones not counted. Any answer but the record
    ///     or that it does not exist is a failure.
    /// </summary>
    private async Task<bool> RemoteHasAsync(string endpoint, string id, CancellationToken ct)
    {
        using var response = await GetWithHeadersAsync(
            BuildAbsoluteUrl($"{endpoint}/{Uri.EscapeDataString(id)}"), _authHeaders, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        response.EnsureSuccessStatusCode();
        return true;
    }

    private static string StoredAs(string id) => $"stored:{id}";

    /// <summary>What the remote lists and no record here holds, live or deleted by a person.</summary>
    private async Task<List<T>> UncopiedAsync<T>(
        DeleteCheck<T> check, List<CopiedRecord> stored, Dictionary<string, T> listed, CancellationToken ct)
        where T : class, IV4Record
    {
        var copied = stored.Select(record => record.LegacyId).ToHashSet(StringComparer.Ordinal);
        string[] ids =
        [
            .. listed.Keys.Where(id => !copied.Contains(id) && !_lookups.LookedUpRecently(LookupSource, StoredAs(id), check.Now)),
        ];
        if (ids.Length == 0)
            return [];

        var held = await check.Copied.GetHeldAsync<T>(ids, ct);
        return [.. ids.Where(id => !held.Held.Contains(id)).Select(id => listed[id])];
    }

    /// <returns>Whether the store took <paramref name="uncopied"/>.</returns>
    private async Task<bool> StoreAsync<T>(DeleteCheck<T> check, List<T> uncopied, CancellationToken ct)
        where T : class, IV4Record
    {
        if (uncopied.Count == 0)
            return true;

        var prepared = ImportHelper.PrepareForImport(uncopied);
        var landed = await PublishByRouteAsync(prepared, check.Config, ct);
        RecordPublishOutcome(check.Result, check.Type, prepared.Count, landed);
        if (landed)
            foreach (var record in prepared)
                _lookups.Remember(LookupSource, StoredAs(record.LegacyId!), check.Now + LookUpAgainAfter);
        return landed;
    }
}
