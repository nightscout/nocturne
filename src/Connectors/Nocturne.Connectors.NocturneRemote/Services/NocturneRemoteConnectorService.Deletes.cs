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

    /// <summary>The types whose deletes and corrections are followed.</summary>
    private static readonly SyncDataType[] Compared =
    [
        SyncDataType.Glucose, SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.TempBasals,
        SyncDataType.BasalInjections, SyncDataType.CarbIntake, SyncDataType.BolusCalculations, SyncDataType.Notes,
        SyncDataType.DeviceEvents,
    ];

    /// <summary>Types whose deletes share one limit, with the times of their comparisons and holds.</summary>
    private sealed record ComparedGroup(IReadOnlyList<SyncDataType> Types, string Name = "")
    {
        public string RecentKey => $"Compared{Name}Recent";
        public string MonthKey => $"Compared{Name}Month";
        public string HeldRecentKey => $"DeletesHeld{Name}Recent";
        public string HeldMonthKey => $"DeletesHeld{Name}Month";
        public string[] Stamps => [RecentKey, MonthKey, HeldRecentKey, HeldMonthKey];
    }

    /// <summary>The treatments and glucose, whose corrections are followed too, with everything a person enters.</summary>
    private static readonly ComparedGroup Entered = new(
        [.. Compared, SyncDataType.StateSpans, SyncDataType.Activity, SyncDataType.Sleep, SyncDataType.Food]);

    /// <summary>
    ///     What devices send by the thousand. The delete of one source of it passes the limit, which must not keep a
    ///     deleted dose, so it has a limit of its own. While the others are held none of it is deleted.
    /// </summary>
    private static readonly ComparedGroup Series = new(
        [SyncDataType.HeartRate, SyncDataType.Activity, SyncDataType.DeviceStatus], "Series");

    private static readonly string[] HeldKeys =
        [Entered.HeldRecentKey, Entered.HeldMonthKey, HeldHistoryKey, Series.HeldRecentKey, Series.HeldMonthKey];

    private const string HeldHistoryKey = "DeletesHeldHistory";

    /// <summary>When the comparison of the history last failed.</summary>
    private const string HistoryFailedKey = "HistoryFailed";

    /// <summary>How many lookups of one type may fail before the rest are left for the next comparison.</summary>
    private const int MaxFailedLookups = 3;

    /// <summary>
    ///     How long the comparison of the history waits for a record or a type the remote fails to answer for, before it
    ///     goes on without it.
    /// </summary>
    private static readonly TimeSpan HistoryPatience = TimeSpan.FromDays(1);

    /// <summary>When a hold on deletes is looked at again without what the remote fails to answer for.</summary>
    private static readonly TimeSpan HoldPatience = TimeSpan.FromDays(7);

    /// <summary>The vendor state that keeps a <see cref="HistoryWalk"/>.</summary>
    private const string HistoryWalkKey = "HistoryWalk";

    private static string HistoryComparedKey(SyncDataType type) => $"{type}HistoryCompared";

    /// <inheritdoc />
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        ((string[])[HistoryFailedKey, HeldHistoryKey])
            .Select(key => (Key: key, Types: (IReadOnlyCollection<SyncDataType>)Compared))
            .Concat(Entered.Stamps.Select(key => (Key: key, Types: (IReadOnlyCollection<SyncDataType>)Entered.Types)))
            .Concat(Series.Stamps.Select(key => (Key: key, Types: (IReadOnlyCollection<SyncDataType>)Series.Types)))
            .Concat(Compared.Select(type => (Key: HistoryComparedKey(type), Types: (IReadOnlyCollection<SyncDataType>)new[] { type })))
            .ToDictionary(stamp => stamp.Key, stamp => stamp.Types);

    /// <summary>A type whose crawl succeeded in this run.</summary>
    /// <param name="Type">The type.</param>
    /// <param name="IsFirst">Whether nothing of it was stored before, so the remote can have deleted nothing since.</param>
    private sealed record CrawledType(SyncDataType Type, bool IsFirst);

    private RecordLookupSource LookupSource => new(_tenant.TenantId, ServiceName, _resolvedBaseUrl ?? string.Empty);

    /// <summary>
    ///     Makes the stored records of the crawled types what the remote lists: deletes those it no longer has, stores
    ///     those it stored in their place, and takes over corrections. A sync of a range compares that range. Any other
    ///     compares <see cref="RecentWindow"/> every hour and <see cref="MonthWindow"/> every day, and the stored treatments
    ///     as a whole once, for what was deleted before a mirror compared. A run for only some of the types compares
    ///     nothing: the limit on deletes and the times of the comparisons are for all types together.
    /// </summary>
    /// <remarks>
    ///     The remote does not say what it deleted: a list of it is kept from a credential that may only read. So the
    ///     mirror compares what it stored with what the remote lists, and asks for each record that is missing.
    ///     Neither answer is proof by itself. A credential limited to 24 hours, and an address that now names
    ///     another instance, list none of the older records and answer that they do not exist. A record is
    ///     therefore deleted, or stored, only when the remote lists an older one the mirror also holds, and the read
    ///     by id is trusted only while it finds a record both hold.
    ///     <para>
    ///     A record the remote fails to answer for stays, with what would take its place left out. The sync's result is
    ///     left alone: the crawl before it has read what is new.
    ///     </para>
    /// </remarks>
    /// <param name="crawled">The types whose crawl succeeded.</param>
    /// <param name="active">Every type the run syncs.</param>
    /// <param name="request">The request of the run.</param>
    /// <param name="links">What the records of the run refer to.</param>
    /// <param name="config">The configuration of the run.</param>
    /// <param name="result">Takes what is stored and, with too many missing, the failure.</param>
    /// <param name="ct">Cancels the comparison.</param>
    private async Task CompareAsync(
        IReadOnlyCollection<CrawledType> crawled, IReadOnlySet<SyncDataType> active, SyncRequest request,
        PatientLinks links, NocturneRemoteConnectorConfiguration config, SyncResult result, CancellationToken ct)
    {
        // The foods are read whole each time, so they say nothing about whether the run is a first one.
        var resumed = crawled.Any(type => type.Type != SyncDataType.Food)
            ? crawled.Any(type => type.Type != SyncDataType.Food && !type.IsFirst)
            : crawled.Count > 0;
        if (Recorrecting || !resumed || Publisher is not { IsAvailable: true } publisher)
            return;

        var now = Clock.GetUtcNow().UtcDateTime;
        try
        {
            if (request.To is { } to)
            {
                foreach (var group in new[] { Entered, Series })
                {
                    var range = await ListedAsync(
                        Comparisons(group, crawled.Select(type => type.Type), publisher, links, config, result, now),
                        type => type.CollectAsync(request.From, to, ct), ct);
                    if (await SettleAsync(range, MaxDeletes, ct) is not null)
                        continue;

                    RecordHeldDeletes(result);
                    return;
                }

                return;
            }

            if (active.SetEquals(ResolveActiveTypes(new SyncRequest(), config)))
            {
                await CompareWindowAsync(Entered, crawled, active, publisher, links, config, result, now, ct);
                if (!BackfillBudgetSpent
                    && await ResumeStampAsync(Entered.HeldMonthKey, ct) is null
                    && await ResumeStampAsync(Entered.HeldRecentKey, ct) is null)
                {
                    await CompareWindowAsync(Series, crawled, active, publisher, links, config, result, now, ct);
                    await CompareHistoryAsync(crawled, active, publisher, links, config, result, now, ct);
                }
            }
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
            $"More than {MaxDeletes} stored records are missing from the remote Nocturne instance, so they were kept.");

    /// <remarks>
    ///     The hourly stamp is written before the comparison, so a remote that fails each one is asked once an hour. The
    ///     daily one is written after it. While the month lacks too many records the hourly comparison deletes nothing:
    ///     what it finds missing is a part of them. A comparison that left out a type neither deletes nor ends a hold
    ///     before <see cref="HoldPatience"/>, since that type can be the one that lacks them.
    /// </remarks>
    private async Task CompareWindowAsync(
        ComparedGroup group, IReadOnlyCollection<CrawledType> crawled, IReadOnlySet<SyncDataType> active, IConnectorPublisher publisher,
        PatientLinks links, NocturneRemoteConnectorConfiguration config, SyncResult result, DateTime now, CancellationToken ct)
    {
        async Task<bool> IsDueAsync(string key, TimeSpan every) =>
            FullWalkSchedule.IsDue(await ResumeStampAsync(key, ct), every, new DateTimeOffset(now));

        if (!await IsDueAsync(group.RecentKey, TimeSpan.FromHours(1)))
            return;

        await SetResumeStampAsync(group.RecentKey, now, ct);
        var month = await IsDueAsync(group.MonthKey, TimeSpan.FromDays(1));
        var compared = Comparisons(group, crawled.Where(type => !type.IsFirst).Select(type => type.Type), publisher, links, config, result, now);
        var types = await ListedAsync(compared, type => type.CollectAsync(now - (month ? MonthWindow : RecentWindow), null, ct), ct);
        if (types.Count == 0)
            return;

        var monthHeld = await ResumeStampAsync(group.HeldMonthKey, ct);
        var recentHeld = await ResumeStampAsync(group.HeldRecentKey, ct);
        var whole = types.Count == compared.Count
            && group.Types.Where(active.Contains).All(type => crawled.Any(done => done.Type == type));
        if ((!month && monthHeld is not null)
            || (!whole && (now - monthHeld < HoldPatience || now - recentHeld < HoldPatience)))
        {
            await SettleAsync(types, limit: 0, ct);
            if (month)
                await SetResumeStampAsync(group.MonthKey, now, ct);
            return;
        }

        DateTime? held = await SettleAsync(types, MaxDeletes, ct) is null ? now : null;
        await SetResumeStampsAsync(
            month
                ? new Dictionary<string, DateTime?> { [group.MonthKey] = now, [group.HeldMonthKey] = held, [group.HeldRecentKey] = null }
                : new Dictionary<string, DateTime?> { [group.HeldRecentKey] = held },
            ct);
    }

    /// <summary>How far the one comparison of the whole stored history got.</summary>
    /// <param name="Types">The types it covers, the same in both passes. One switched on later gets a comparison of its own.</param>
    /// <param name="DownTo">Where the next stretch of each type starts.</param>
    /// <param name="Done">The types this pass has read to their end.</param>
    /// <param name="Missing">How many missing records this pass has met.</param>
    /// <param name="Counted">Whether the first pass is over, which deletes nothing.</param>
    /// <param name="StuckSince">Since when the remote has not answered for what is next, or null while it does.</param>
    private sealed record HistoryWalk(
        HashSet<SyncDataType> Types, Dictionary<SyncDataType, DateTime> DownTo, HashSet<SyncDataType> Done, int Missing, bool Counted,
        DateTime? StuckSince = null)
    {
        public static HistoryWalk Over(IEnumerable<SyncDataType> types, bool counted = false) => new([.. types], [], [], 0, counted);
    }

    /// <summary>
    ///     Compares one more stretch of the whole history of each treatment type that has not been compared yet. The
    ///     history does not fit one sync, and the limit on deletes is for all of it, so a first pass only counts, and a
    ///     second one deletes when the count allows it. A history with too many missing is counted again a week later,
    ///     and stays held until that count is over.
    /// </summary>
    private async Task CompareHistoryAsync(
        IReadOnlyCollection<CrawledType> crawled, IReadOnlySet<SyncDataType> active, IConnectorPublisher publisher,
        PatientLinks links, NocturneRemoteConnectorConfiguration config, SyncResult result, DateTime now, CancellationToken ct)
    {
        async Task<bool> IsDueAsync(string key, TimeSpan every) =>
            FullWalkSchedule.IsDue(await ResumeStampAsync(key, ct), every, new DateTimeOffset(now));

        var types = new HashSet<SyncDataType>();
        foreach (var type in Compared.Where(type => type != SyncDataType.Glucose && active.Contains(type)))
        {
            if (await ResumeStampAsync(HistoryComparedKey(type), ct) is null)
                types.Add(type);
        }

        if (types.Count == 0)
        {
            if (await ResumeStampAsync(HeldHistoryKey, ct) is not null)
                await SetResumeStampAsync(HeldHistoryKey, null, ct);
            return;
        }

        if (!await IsDueAsync(HistoryFailedKey, TimeSpan.FromHours(1)))
            return;

        var walk = await VendorStateAsync<HistoryWalk>(HistoryWalkKey, ct);
        if (walk is null && !await IsDueAsync(HeldHistoryKey, HoldPatience))
            return;

        walk ??= HistoryWalk.Over(types);
        walk.Types.IntersectWith(types);
        if (walk.Types.Count == 0)
            walk = HistoryWalk.Over(types);

        var comparisons = Comparisons(
            Entered,
            crawled.Select(type => type.Type).Where(type => walk.Types.Contains(type) && !walk.Done.Contains(type)),
            publisher, links, config, result, now);
        var goesOn = now - walk.StuckSince >= HistoryPatience;
        var next = new Dictionary<Comparison, DateTime?>();
        var read = await ListedAsync(
            comparisons,
            async comparison =>
            {
                DateTime? top = walk.DownTo.TryGetValue(comparison.Type, out var at) ? at : null;
                next[comparison] = await comparison.CollectStretchAsync(null, top, ct);
            },
            ct);
        var missing = walk.Counted
            ? await SettleAsync(read, MaxDeletes - walk.Missing, ct)
            : read.Sum(comparison => comparison.Missing);
        walk = walk with { Missing = walk.Missing + (missing ?? MaxDeletes + 1) };

        foreach (var (comparison, downTo) in next.Where(type => goesOn || type.Key.Unsettled == 0))
        {
            if (downTo is { } at)
                walk.DownTo[comparison.Type] = at;
            else
                walk.Done.Add(comparison.Type);
        }

        if (walk.Missing > MaxDeletes)
        {
            await SetVendorStateAsync<HistoryWalk>(HistoryWalkKey, null, ct);
            await SetResumeStampAsync(HeldHistoryKey, now, ct);
            return;
        }

        // A type left out is compared on its own when the remote answers for it.
        if (goesOn && comparisons.Count == 0)
            walk.Types.IntersectWith(walk.Done);
        else if (goesOn)
            walk.Types.ExceptWith(comparisons.Except(read).Select(comparison => comparison.Type));

        if (walk.Types.Count == 0 || !walk.Types.IsSubsetOf(walk.Done))
        {
            var unsettled = read.Count < comparisons.Count || read.Any(comparison => comparison.Unsettled > 0);
            if (unsettled)
                await SetResumeStampAsync(HistoryFailedKey, now, ct);
            DateTime? stuckSince = !goesOn && (unsettled || comparisons.Count == 0) ? walk.StuckSince ?? now : null;
            await SetVendorStateAsync(HistoryWalkKey, walk.Types.Count == 0 ? null : walk with { StuckSince = stuckSince }, ct);
            return;
        }

        var changes = new Dictionary<string, DateTime?> { [HeldHistoryKey] = null };
        if (walk.Counted)
            foreach (var type in walk.Types)
                changes[HistoryComparedKey(type)] = now;
        await SetVendorStateAsync(HistoryWalkKey, walk.Counted ? null : HistoryWalk.Over(walk.Types, counted: true), ct);
        await SetResumeStampsAsync(changes, ct);
    }

    /// <summary>Those of <paramref name="types"/> whose records the remote listed when <paramref name="collect"/> read them.</summary>
    private async Task<List<Comparison>> ListedAsync(
        IEnumerable<Comparison> types, Func<Comparison, Task> collect, CancellationToken ct)
    {
        var listed = new List<Comparison>();
        foreach (var type in types)
        {
            try
            {
                await collect(type);
                listed.Add(type);
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                _logger.LogWarning(ex,
                    "[{ConnectorSource}] The remote did not list its {Type} records; comparing none of them", ConnectorSource, type.Type);
            }
        }

        return listed;
    }

    /// <summary>
    ///     Deletes what <paramref name="types"/> found gone, then stores what the remote has in its place, so no moment
    ///     counts both. Neither happens before the remote was asked about every missing record of every type.
    /// </summary>
    /// <returns>
    ///     How many missing records were settled, or null when more than <paramref name="limit"/> were missing. Then all
    ///     stay, and only what cannot stand in the place of one is stored.
    /// </returns>
    private async Task<int?> SettleAsync(IReadOnlyList<Comparison> types, int limit, CancellationToken ct)
    {
        var missing = types.Sum(type => type.Missing);
        var held = missing > limit;
        if (held)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] {Missing} stored records are missing from the remote; deleting none", ConnectorSource, missing);
        }

        var settled = new List<Comparison>();
        foreach (var type in types)
        {
            try
            {
                if (held)
                    type.KeepMissing();
                else
                    await type.AskAsync(ct);
                settled.Add(type);
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                _logger.LogWarning(ex,
                    "[{ConnectorSource}] The remote did not say which {Type} records it still has; keeping them", ConnectorSource, type.Type);
            }
        }

        foreach (var type in settled)
            await type.DeleteAsync(ct);
        foreach (var type in settled)
            await type.StoreAsync(ct);
        return held ? null : missing - types.Sum(type => type.Unsettled);
    }

    private List<Comparison> Comparisons(
        ComparedGroup group, IEnumerable<SyncDataType> types, IConnectorPublisher publisher, PatientLinks links,
        NocturneRemoteConnectorConfiguration config, SyncResult result, DateTime now)
    {
        Comparison Of<T>(SyncDataType type, string endpoint) where T : class, IV4Record =>
            new Comparison<T>(this, type, endpoint, publisher.Copied, links, config, result, now);

        var chosen = types.Where(group.Types.Contains).ToHashSet();
        return
        [
            .. chosen.Where(Compared.Contains).Select(type => type switch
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
            .. RowSources(group, chosen, config).Select(rows => new RowComparison(this, rows, publisher.Copied, now)),
        ];
    }

    /// <summary>
    ///     The records of <paramref name="served"/> but those that stand on the remote for one a person edited or deleted
    ///     here, which stays as they left it: the copy of it the remote shows now, or the record it was replaced by, which
    ///     has the same time. A person can have moved it here by any time, so for one that moved the remote's own record
    ///     says where its replacement is.
    /// </summary>
    /// <remarks>
    ///     A new record a person enters at the very time of one deleted on both sides cannot be told from a replacement.
    ///     It is left out too, and logged.
    /// </remarks>
    /// <param name="endpoint">The list the records are from.</param>
    /// <param name="served">Records the remote lists.</param>
    /// <param name="listed">The ids of all records it lists around them.</param>
    /// <param name="config">The configuration of the run.</param>
    /// <param name="ct">Cancels the lookups.</param>
    private async Task<List<T>> WithoutReplacementsAsync<T>(
        string endpoint, IReadOnlyCollection<T> served, IReadOnlySet<string> listed, NocturneRemoteConnectorConfiguration config,
        CancellationToken ct) where T : class, IV4Record
    {
        var records = served.ToList();
        if (records.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return records;

        var changed = await publisher.Copied.GetChangedByPersonAsync<T>(
            ConnectorSource, records.Min(record => record.Timestamp) - CopyWindow, records.Max(record => record.Timestamp) + CopyWindow, ct);
        var moved = (await MovedSinceAsync(publisher.Copied, records, ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var id in changed.Keys.Union(moved).Where(id => !listed.Contains(id)))
        {
            DateTime? at = changed.TryGetValue(id, out var changedAt) ? changedAt : null;
            var near = records
                .Where(record => !changed.ContainsKey(record.Id.ToString()) && (record.Timestamp - at)?.Duration() <= CopyWindow)
                .ToList();
            if (near.Count == 0 && !moved.Contains(id))
                continue;

            var standsFor = near.Find(record => RecordTime.AtMillisecond(record.Timestamp) == RecordTime.AtMillisecond(at!.Value));
            try
            {
                if (await FindOnRemoteAsync<T>(endpoint, id, ct) is { } found)
                {
                    var shown = Shown(found, await ListedAroundAsync(endpoint, found, config, ct));
                    standsFor = shown.Id == found.Id ? null : records.Find(record => record.Id == shown.Id);
                }
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                // Judged by the time alone, so that new doses do not wait for a lookup that fails.
                _logger.LogWarning(ex,
                    "[{ConnectorSource}] The remote did not say whether it still has a {Type} record a person changed here",
                    ConnectorSource, typeof(T).Name);
            }

            if (standsFor is null)
                continue;

            _logger.LogInformation(
                "[{ConnectorSource}] Left out a {Type} record the remote has in place of one a person changed here",
                ConnectorSource, typeof(T).Name);
            records.Remove(standsFor);
        }

        return records;
    }

    /// <summary>
    ///     The ids of the records a person can have moved here that one of <paramref name="records"/> can stand for: the
    ///     mirror stored them after the time of the oldest record it does not hold.
    /// </summary>
    private async Task<IReadOnlyCollection<string>> MovedSinceAsync<T>(
        ICopiedRecords copied, IReadOnlyCollection<T> records, CancellationToken ct) where T : class, IV4Record
    {
        // A reading of the glucose stream a remote shows is never taken for another.
        if (typeof(T) == typeof(SensorGlucose))
            return [];

        var held = await copied.GetHeldAsync<T>([.. records.Select(record => record.Id.ToString())], ct);
        var unheld = records.Where(record => !held.Held.Contains(record.Id.ToString())).ToList();
        return unheld.Count == 0
            ? []
            : await copied.GetMovedByPersonAsync<T>(
                ConnectorSource, unheld.Min(record => record.Timestamp) - CopyWindow, ct);
    }

    /// <summary>
    ///     The record of <paramref name="around"/> the remote shows for <paramref name="found"/>: itself, or the nearest
    ///     of the same amount, which another source sent of the same event. Itself too when there is none: the
    ///     deduplication of the remote joins no records whose amounts differ, so a near one is another dose.
    /// </summary>
    private static T Shown<T>(T found, IReadOnlyCollection<T> around) where T : class, IV4Record =>
        around.FirstOrDefault(record => record.Id == found.Id)
        ?? around.Where(record => IsOfOneAmount(record, found)).MinBy(record => (record.Timestamp - found.Timestamp).Duration())
        ?? found;

    private static bool IsOfOneAmount<T>(T one, T other) where T : class, IV4Record
    {
        if ((one, other) is (DeviceEvent event1, DeviceEvent event2))
            return event1.EventType == event2.EventType;

        var (first, tolerance) = AmountOf(one);
        return first is null || AmountOf(other).Amount is not { } second || Math.Abs(first.Value - second) <= tolerance;
    }

    /// <summary>What two sources' records of one event agree on, and how closely (<see cref="MatchCriteria"/>).</summary>
    private static (double? Amount, double Tolerance) AmountOf(IV4Record record) => record switch
    {
        Bolus bolus => (bolus.Insulin, Matching.InsulinTolerance),
        BasalInjection injection => (injection.Units, Matching.InsulinTolerance),
        CarbIntake carbs => (carbs.Carbs, Matching.CarbsTolerance),
        TempBasal basal => (basal.Rate, Matching.RateTolerance),
        BolusCalculation calculation => (calculation.CarbInput, Matching.CarbsTolerance),
        BGCheck check => (check.Mgdl, Matching.GlucoseTolerance),
        _ => (null, 0),
    };

    private static readonly MatchCriteria Matching = new();

    /// <summary>What the remote lists where another source's copy of <paramref name="record"/> can be.</summary>
    private async Task<List<T>> ListedAroundAsync<T>(
        string endpoint, T record, NocturneRemoteConnectorConfiguration config, CancellationToken ct) where T : class, IV4Record
    {
        var around = new List<T>();
        await foreach (var page in FetchPagesAsync<T>(
            endpoint, record.Timestamp - CopyWindow, record.Timestamp + CopyWindow, config, ct))
            around.AddRange(page);
        return around;
    }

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

        /// <summary>How many of <see cref="Missing"/> stay only because the remote did not say, once it was asked.</summary>
        public abstract int Unsettled { get; }

        /// <summary>Compares each stored record between the bounds, a null one being open.</summary>
        public abstract Task CollectAsync(DateTime? from, DateTime? to, CancellationToken ct);

        /// <summary>
        ///     Compares the newest stored records at or before <paramref name="top"/>: a page of them, or those within
        ///     the widest range one list request may ask for.
        /// </summary>
        /// <returns>Where the next stretch starts, or null when nothing is left above <paramref name="from"/>.</returns>
        public abstract Task<DateTime?> CollectStretchAsync(DateTime? from, DateTime? top, CancellationToken ct);

        public abstract Task AskAsync(CancellationToken ct);

        /// <summary>Keeps every missing record without asking, and leaves out what may stand in its place.</summary>
        public abstract void KeepMissing();

        public abstract Task DeleteAsync(CancellationToken ct);

        public abstract Task StoreAsync(CancellationToken ct);
    }

    private sealed class Comparison<T>(
        NocturneRemoteConnectorService connector, SyncDataType type, string endpoint, ICopiedRecords copied,
        PatientLinks links, NocturneRemoteConnectorConfiguration config, SyncResult result, DateTime now) : Comparison
        where T : class, IV4Record
    {
        private readonly Dictionary<string, DateTime> _missing = new(StringComparer.Ordinal);
        private readonly Dictionary<string, T> _uncopied = new(StringComparer.Ordinal);

        /// <summary>The stored records to delete, each with the copy the remote shows for it, or null when it has none.</summary>
        private readonly Dictionary<string, string?> _gone = new(StringComparer.Ordinal);

        private int _unsettled;

        /// <summary>A record the remote lists and the mirror holds.</summary>
        private string? _shared;

        public override SyncDataType Type => type;

        public override int Missing => _missing.Count;

        public override int Unsettled => _unsettled;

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
            // A copy the remote shows of the oldest record can be a little older than it.
            var oldest = stored[^1].At;
            var listed = new Dictionary<string, T>(StringComparer.Ordinal);
            await foreach (var page in connector.FetchPagesAsync<T>(
                endpoint, oldest - CopyWindow, top ?? TimeBounds.Later(now, stored[0].At), config, ct))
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
                endpoint, [.. ids.Where(id => !held.Held.Contains(id)).Select(id => listed[id])],
                listed.Keys.ToHashSet(StringComparer.Ordinal), config, ct);
        }

        private async Task CorrectAsync(IReadOnlyCollection<T> served, CancellationToken ct)
        {
            if (served.Count > 0
                && !await copied.CorrectAsync(ImportHelper.PrepareForImport(served, links), connector.ConnectorSource, ct))
                connector.RecordPublishOutcome(result, type, 0, success: false);
        }

        /// <summary>
        ///     Asks the remote for each missing record by its id. One it no longer has is gone, and so is one it has but
        ///     shows another source's copy of instead, when the mirror has that copy or is about to store it and would
        ///     count both. One that only moved is corrected.
        /// </summary>
        /// <remarks>
        ///     A shared record is asked for before the others and again after them, since a remote that is starting can
        ///     answer for a while that nothing exists.
        /// </remarks>
        public override async Task AskAsync(CancellationToken ct)
        {
            if (_missing.Count == 0)
                return;

            _unsettled = Missing;
            await RequireSharedAsync(ct);
            var doubted = new List<DateTime>();
            foreach (var (id, at) in _missing)
            {
                if (doubted.Count > MaxFailedLookups)
                {
                    doubted.Add(at);
                    continue;
                }

                try
                {
                    if (await connector.FindOnRemoteAsync<T>(endpoint, id, ct) is not { } found)
                        _gone[id] = null;
                    else if (await CopyOfAsync(found, ct) is not { } copy)
                        connector._lookups.Remember(connector.LookupSource, id, now + LookUpAgainAfter);
                    else if (_uncopied.ContainsKey(copy) || (await copied.GetHeldAsync<T>([copy], ct)).Held.Contains(copy))
                        _gone[id] = copy;
                }
                catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
                {
                    connector._logger.LogWarning(ex,
                        "[{ConnectorSource}] The remote did not say whether it still has a {Type} record; keeping it",
                        connector.ConnectorSource, type);
                    doubted.Add(at);
                }
            }

            await RequireSharedAsync(ct);
            Keep(doubted);
        }

        public override void KeepMissing() => Keep(_missing.Values);

        /// <summary>
        ///     Leaves out what may stand in the place of a record that stays, and keeps with it each record that would
        ///     have gone for what is left out.
        /// </summary>
        /// <param name="staying">The times of the records the remote did not answer for.</param>
        private void Keep(IEnumerable<DateTime> staying)
        {
            var open = new Queue<DateTime>(staying);
            _unsettled = open.Count;
            while (open.TryDequeue(out var at))
            {
                var leftOut = _uncopied.Where(record => (record.Value.Timestamp - at).Duration() <= CopyWindow).ToDictionary();
                foreach (var id in leftOut.Keys)
                    _uncopied.Remove(id);

                foreach (var (id, copy) in _gone.ToList())
                {
                    var stays = copy is null
                        ? leftOut.Values.Any(record => (record.Timestamp - _missing[id]).Duration() <= CopyWindow)
                        : leftOut.ContainsKey(copy);
                    if (!stays)
                        continue;

                    _gone.Remove(id);
                    _unsettled++;
                    open.Enqueue(_missing[id]);
                }
            }
        }

        private async Task RequireSharedAsync(CancellationToken ct)
        {
            if (await connector.FindOnRemoteAsync<T>(endpoint, _shared!, ct) is null)
                throw connector.FetchFailed(
                    endpoint, "the remote does not find a record it lists by its id", ConnectorSyncReason.AnswerUnreadable);
        }

        /// <summary>The copy the remote shows for a record it does not list, or null when it shows none.</summary>
        /// <remarks>
        ///     Of the glucose streams a remote shows one, and which one can change for a whole stretch, so a reading it
        ///     has is never taken for replaced.
        /// </remarks>
        private async Task<string?> CopyOfAsync(T found, CancellationToken ct)
        {
            var around = await connector.ListedAroundAsync(endpoint, found, config, ct);
            var shown = Shown(found, around);
            if (shown.Id == found.Id)
            {
                if (around.Count > 0)
                    await CorrectAsync([found], ct);
                return null;
            }

            return type == SyncDataType.Glucose ? null : shown.Id.ToString();
        }

        public override async Task DeleteAsync(CancellationToken ct)
        {
            if (_gone.Count == 0)
                return;

            var deleted = await copied.DeleteAsync<T>(connector.ConnectorSource, _gone.Keys, ct);
            connector._logger.LogInformation(
                "[{ConnectorSource}] Deleted {Deleted} {Type} records the remote no longer has",
                connector.ConnectorSource, deleted, type);
        }

        public override async Task StoreAsync(CancellationToken ct)
        {
            if (_uncopied.Count == 0)
                return;

            var records = ImportHelper.PrepareForImport(_uncopied.Values, links);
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
