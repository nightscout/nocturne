using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>What <see cref="HiddenDoseSplit"/> did with the groups of one record type.</summary>
/// <param name="Split">The groups split.</param>
/// <param name="Added">The groups they were split into, beside themselves.</param>
/// <param name="Unnamed">The groups left whole that may hide a dose, since a copy names no app or device.</param>
/// <param name="Unsure">The groups left whole because a split could show a dose twice.</param>
internal readonly record struct HiddenDoseTally(int Split, int Added, int Unnamed, int Unsure)
{
    public HiddenDoseTally Plus(HiddenDoseTally other) =>
        new(Split + other.Split, Added + other.Added, Unnamed + other.Unnamed, Unsure + other.Unsure);
}

/// <summary>
/// Splits the stored groups that hold two doses of one source, which linking kept as one before
/// <see cref="DuplicateMatching.RefusesTightJoin"/> refused them, so that reads show both.
/// </summary>
/// <remarks>
/// <para>
/// A dose shown twice makes a total too high, so a group is split only on proof: one link source, one app or
/// device named by both rows (<see cref="SenderOf"/>), a second or more apart, and not one record under two ids.
/// The sender with the most doses says how many the group holds, and every other record, those of another app
/// or source included, stays a copy of the nearest one.
/// </para>
/// <para>
/// A group whose records no longer hold one value stays whole: a person may have put the missing dose into the
/// one they saw. So does a group near a copy outside it that the next reconcile would not join to one of its
/// doses (<see cref="PlaceStrays"/>), since that copy already shows the dose the group hides.
/// </para>
/// <para>
/// Connectors are left out, because some stored one event under two ids. To take one in, change
/// <see cref="IsSplit"/> and give the job another name.
/// </para>
/// <para>
/// The links of a new group are stamped past the reconcile cursor, so the next reconcile joins it to a copy of
/// that dose another source left in a group of its own. The merge does not undo a split: both groups hold the
/// source it was split by. No row's <c>sys_updated_at</c> moves, so no client is sent an old dose as new.
/// </para>
/// </remarks>
internal static class HiddenDoseSplit
{
    /// <summary>Records closer than this are copies of one dose.</summary>
    internal const long MinGapMillis = 1000;

    /// <summary>Links one page of the walk reads.</summary>
    internal const int PageSize = 1000;

    /// <summary>Groups one transaction splits, while every insert-time link pass of the tenant waits for its lock.</summary>
    private const int BatchSize = 100;

    /// <summary>A record as the split reads it.</summary>
    /// <param name="Info">What matching reads of it.</param>
    /// <param name="Mills">Its time now, which an edit moves and its link's does not.</param>
    /// <param name="Sender">What sent it (<see cref="SenderOf"/>), or null when it does not say.</param>
    /// <param name="PumpRecordId">The pump event it reports.</param>
    internal sealed record Row(DuplicateMatching.RecordInfo Info, long Mills, string? Sender, string? PumpRecordId)
    {
        internal bool IsSameRecordAs(Row other) =>
            Info.IsWrittenAgainAs(other.Info)
            || (PumpRecordId is not null && string.Equals(PumpRecordId, other.PumpRecordId, StringComparison.Ordinal));
    }

    /// <summary>The doses of one group: the links that stay with its canonical id, and those of each new group.</summary>
    internal sealed record Plan(
        IReadOnlyList<LinkedRecordEntity> Kept, IReadOnlyList<IReadOnlyList<LinkedRecordEntity>> Added, bool Unnamed, bool Unsure);

    /// <summary>
    /// The app a row names, else the device, so a row that names an app never pairs with one that names a
    /// device alone. An <c>enteredBy</c> counts only when an app signs so
    /// (<see cref="DataSourceNames.AppSigned"/>): it can be a person's name, and <c>Device</c> holds it for an
    /// uploaded row. A row with no legacy id came from a v4 client, whose <c>Device</c> is a device.
    /// </summary>
    internal static string? SenderOf(IUploadedByApp row, string? legacyId)
    {
        var app = DataSourceNames.AppSigned(row.App)
            ?? (string.IsNullOrWhiteSpace(row.App) ? null : row.App.Trim().ToLowerInvariant())
            ?? DataSourceNames.AppSigned(row.Device)
            ?? (row.DataSource is { } source && (DataSourceNames.Brands.ContainsKey(source)
                    || string.Equals(source, DataSources.ManualEntry, StringComparison.OrdinalIgnoreCase))
                ? source.ToLowerInvariant()
                : null);
        if (app is not null)
            return $"app:{app}";

        var device = KeptDevice(row.AdditionalPropertiesJson) ?? (legacyId is null ? row.Device : null);
        return string.IsNullOrWhiteSpace(device) ? null : $"device:{device.Trim().ToLowerInvariant()}";
    }

    private static string? KeptDevice(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        using var document = JsonDocument.Parse(json);
        return document.RootElement is { ValueKind: JsonValueKind.Object } kept
            && kept.TryGetProperty(UploadedAppFields.DeviceKey, out var device)
            && device.ValueKind == JsonValueKind.String
                ? device.GetString()
                : null;
    }

    /// <summary>Whether two records of <paramref name="dataSource"/> may be split.</summary>
    internal static bool IsSplit(string dataSource) => !DataSources.IsConnector(dataSource);

    /// <summary>
    /// Runs from <paramref name="from"/> until every type is walked or <paramref name="sliceLength"/> has passed.
    /// </summary>
    /// <param name="db">The tenant's context.</param>
    /// <param name="from">Where the slice starts.</param>
    /// <param name="sliceLength">How long the slice lasts.</param>
    /// <param name="committed">Told what each committed batch did, when it had anything to tell.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Where the next slice resumes, null when the walk is done.</returns>
    public static Task<JobCursor?> RunAsync(
        NocturneDbContext db, JobCursor? from, TimeSpan sliceLength, Action<RecordType, HiddenDoseTally> committed,
        CancellationToken ct) =>
        DuplicateGroupWalk.RunAsync(
            from, sliceLength, DuplicateMatching.TracksTightSources,
            (recordType, after) => NextPageAsync(db, recordType, after, ct),
            async (recordType, page) =>
            {
                foreach (var batch in (await GroupsMetInAsync(db, recordType, page, ct)).Chunk(BatchSize))
                {
                    var tally = await LinkedRecordTypes.UnderWriteLockAsync(
                        db, token => SplitBatchAsync(db, recordType, batch, token), ct);
                    if (tally != default)
                        committed(recordType, tally);
                }
            });

    /// <summary>
    /// The records of the next <see cref="PageSize"/> non-primary links of <paramref name="recordType"/> after
    /// <paramref name="after"/>. A group with two links has one, and they have an index in this order, which a
    /// walk by canonical id has not: that index holds every tenant's groups.
    /// </summary>
    internal static Task<Guid[]> NextPageAsync(NocturneDbContext db, RecordType recordType, Guid? after, CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        var copies = db.LinkedRecords.AsNoTracking().Where(lr => lr.RecordType == key && !lr.IsPrimary);
        if (after is { } last)
            copies = copies.Where(lr => lr.RecordId.CompareTo(last) > 0);
        return copies.OrderBy(lr => lr.RecordId).Select(lr => lr.RecordId).Take(PageSize).ToArrayAsync(ct);
    }

    /// <summary>
    /// The groups whose first non-primary record is in <paramref name="page"/>, so the walk meets each once, and
    /// that hold two links of one source that is split (<see cref="IsSplit"/>).
    /// </summary>
    internal static Task<Guid[]> GroupsMetInAsync(
        NocturneDbContext db, RecordType recordType, Guid[] page, CancellationToken ct) =>
        db.ReadPlannedForAsync(page.Length, async token =>
        {
            var key = RecordTypeKeys.Key(recordType);
            var met = await db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == key && page.Contains(lr.RecordId)
                    && !db.LinkedRecords.Any(other => other.CanonicalId == lr.CanonicalId && other.RecordType == key
                        && !other.IsPrimary && other.RecordId.CompareTo(lr.RecordId) < 0))
                .Select(lr => lr.CanonicalId)
                .ToArrayAsync(token);
            var twice = await db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == key && met.Contains(lr.CanonicalId))
                .GroupBy(lr => new { lr.CanonicalId, Source = lr.DataSource.ToLower() })
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToListAsync(token);
            return twice.Where(g => IsSplit(g.Source)).Select(g => g.CanonicalId).Distinct().ToArray();
        }, ct);

    private static async Task<HiddenDoseTally> SplitBatchAsync(
        NocturneDbContext db, RecordType recordType, Guid[] batch, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await db.PlanForEachArrayAsync(batch.Length, ct);
        await DuplicateGroupPrimaries.LockGroupsAsync(db, recordType, batch, ct);

        var key = RecordTypeKeys.Key(recordType);
        var links = await db.LinkedRecords
            .Where(lr => lr.RecordType == key && batch.Contains(lr.CanonicalId))
            .ToListAsync(ct);
        var ids = links.Select(l => l.RecordId).ToHashSet();
        var rows = await RowsAsync(db, recordType, ids, ct);
        var info = rows.ToDictionary(r => r.Key, r => r.Value.Info);

        var tally = default(HiddenDoseTally);
        var changes = new List<PrimaryChange>();
        var moved = new List<LinkedRecordEntity>();
        foreach (var group in links.GroupBy(l => l.CanonicalId))
        {
            var plan = PlanOf(recordType, [.. group], [], rows);
            if (plan.Added.Count > 0)
                plan = PlanOf(recordType, [.. group], await GroupsNearAsync(db, recordType, [.. group], rows, ct), rows);
            tally = tally.Plus(new HiddenDoseTally(
                plan.Added.Count > 0 ? 1 : 0, plan.Added.Count, plan.Unnamed ? 1 : 0, plan.Unsure ? 1 : 0));
            foreach (var dose in plan.Added)
            {
                var canonical = Guid.CreateVersion7();
                foreach (var link in dose)
                {
                    link.CanonicalId = canonical;
                    moved.Add(link);
                }

                Lead(dose);
            }

            if (plan.Added.Count > 0 && !plan.Kept.Any(l => l.IsPrimary && info.TryGetValue(l.RecordId, out var ri) && !ri.IsDeleted))
                Lead(plan.Kept);
        }

        if (tally.Split == 0)
            return tally;

        var stamp = await StampAsync(db, ct);
        foreach (var link in moved)
            link.SysCreatedAt = stamp;
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await DuplicateGroupPrimaries.SetPrimariesAsync(db, recordType, changes, ct);
        return tally;

        void Lead(IReadOnlyList<LinkedRecordEntity> dose)
        {
            var survivor = DuplicateMatching.PickSurvivor(recordType, dose, info);
            changes.AddRange(dose
                .Where(l => l.IsPrimary != ReferenceEquals(l, survivor))
                .Select(l => new PrimaryChange(l.RecordId, !l.IsPrimary)));
        }
    }

    /// <summary>An instant after the reconcile cursor, which a clock set back could leave ahead of now.</summary>
    private static async Task<DateTime> StampAsync(NocturneDbContext db, CancellationToken ct)
    {
        var now = db.NowAtStoredPrecision();
        return await DuplicateReconciler.GetCursorAsync(db, ct) is { } cursor && cursor.CreatedAt >= now
            ? cursor.CreatedAt.AddMicroseconds(1)
            : now;
    }

    private static async Task<Dictionary<Guid, Row>> RowsAsync(
        NocturneDbContext db, RecordType recordType, HashSet<Guid> ids, CancellationToken ct)
    {
        var rows = await V4RecordTables.Of(recordType)!.SplitRowsAsync(db, ids, ct);
        var info = rows.ToDictionary(r => r.Key, r => r.Value.Info);
        await LinkedRecordTypes.MarkPersonActsAsync(db, recordType, info, ct);
        return rows.ToDictionary(r => r.Key, r => r.Value with { Info = info[r.Key] });
    }

    /// <summary>
    /// The links of each other group within the wide matching window of the group of <paramref name="links"/>, those
    /// whose one link was pruned included, whose rows it adds to <paramref name="rows"/>.
    /// </summary>
    private static async Task<IReadOnlyList<IReadOnlyList<LinkedRecordEntity>>> GroupsNearAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<LinkedRecordEntity> links, Dictionary<Guid, Row> rows,
        CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        var group = links[0].CanonicalId;
        var from = links.Min(l => l.SourceTimestamp) - DuplicateMatching.WideMatchingWindowMillis;
        var to = links.Max(l => l.SourceTimestamp) + DuplicateMatching.WideMatchingWindowMillis;
        var near = await db.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && lr.SourceTimestamp >= from && lr.SourceTimestamp <= to && lr.CanonicalId != group)
            .Select(lr => lr.CanonicalId)
            .Distinct()
            .ToArrayAsync(ct);
        var nearLinks = await db.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && near.Contains(lr.CanonicalId))
            .ToListAsync(ct);
        nearLinks.AddRange(await LinkedRecordTypes.UnlinkedAsync(db, recordType, from, to, ct));
        foreach (var (id, row) in await RowsAsync(db, recordType, [.. nearLinks.Select(l => l.RecordId)], ct))
            rows[id] = row;
        return [.. nearLinks.GroupBy(l => l.CanonicalId).Select(g => g.ToList())];
    }

    /// <summary>The doses of the group of <paramref name="links"/>, with the groups near it.</summary>
    internal static Plan PlanOf(
        RecordType recordType, IReadOnlyList<LinkedRecordEntity> links, IReadOnlyList<IReadOnlyList<LinkedRecordEntity>> near,
        IReadOnlyDictionary<Guid, Row> rows)
    {
        bool IsLive(LinkedRecordEntity l) => rows.TryGetValue(l.RecordId, out var row) && !row.Info.IsDeleted;

        var ordered = links.OrderBy(l => l.SourceTimestamp).ThenBy(l => l.RecordId).ToList();
        var primary = ordered.FirstOrDefault(l => l.IsPrimary);
        var live = ordered.Where(IsLive).ToList();
        var bySource = live.Where(l => IsSplit(l.DataSource))
            .GroupBy(l => l.DataSource, StringComparer.OrdinalIgnoreCase)
            .Where(g => DosesOf(g, rows).Count > 1)
            .ToList();
        if (bySource.Count == 0)
            return new Plan(links, [], Unnamed: false, Unsure: false);

        var doses = bySource
            .SelectMany(g => g.Where(l => rows[l.RecordId].Sender is not null).GroupBy(l => rows[l.RecordId].Sender))
            .Select(g => DosesOf(g, rows))
            .OrderByDescending(d => d.Count)
            .ThenByDescending(d => d.Any(dose => primary is not null && dose.Contains(primary)))
            .FirstOrDefault();
        if (doses is not { Count: > 1 })
            return new Plan(
                links, [], Unnamed: bySource.Any(g => g.Any(l => rows[l.RecordId].Sender is null)), Unsure: false);

        bool HoldOneValue(LinkedRecordEntity a, LinkedRecordEntity b) =>
            DuplicateMatching.CriteriaMatch(recordType, rows[a.RecordId].Info.Criteria, rows[b.RecordId].Info.Criteria);

        var shown = primary is not null && IsLive(primary) ? primary : live[0];
        if (!live.All(l => HoldOneValue(shown, l)))
            return new Plan(links, [], Unnamed: false, Unsure: true);

        doses = [.. doses.OrderBy(d => d.Min(l => l.SourceTimestamp))];
        var anchors = doses.Select(d => d.ToList()).ToList();
        var source = anchors[0][0].DataSource;
        var sender = rows[anchors[0][0].RecordId].Sender;

        // A group near that holds a record of the app is a dose of its own. Any other with the same value may be a
        // copy of a dose this one hides.
        var strays = near
            .Where(g => g.Where(IsLive).Any(l => live.Any(m => HoldOneValue(m, l)))
                && !g.Where(IsLive).Any(l => IsOfSource(l, source) && rows[l.RecordId].Sender == sender))
            .ToList();
        if (PlaceStrays(strays, live, anchors.Count, IsLive) is not { } places)
            return new Plan(links, [], Unnamed: false, Unsure: true);

        var placed = doses.SelectMany(d => d).ToHashSet();
        foreach (var link in ordered.Where(l => !placed.Contains(l)).OrderByDescending(IsLive))
        {
            var written = rows.GetValueOrDefault(link.RecordId);
            var dose = places.TryGetValue(link, out var place)
                ? place
                : Enumerable.Range(0, doses.Count)
                    .OrderBy(i => written is not null
                        && doses[i].Any(l => rows.TryGetValue(l.RecordId, out var row) && row.IsSameRecordAs(written)) ? 0 : 1)
                    .ThenBy(i => anchors[i].Min(a => Math.Abs(a.SourceTimestamp - link.SourceTimestamp)))
                    .First();
            doses[dose].Add(link);
        }

        if (strays.Count > 0)
        {
            var info = rows.ToDictionary(r => r.Key, r => r.Value.Info);
            var deletedNear = near.SelectMany(g => g).Where(l => !IsLive(l) && info.ContainsKey(l.RecordId)).Select(MemberOf).ToList();
            if (!strays.All(s => Joins(s, doses[places[s.First(IsLive)]], deletedNear, info)))
                return new Plan(links, [], Unnamed: false, Unsure: true);
        }

        var kept = doses.Find(d => primary is not null && d.Contains(primary)) ?? doses[0];
        return new Plan(
            kept, [.. doses.Where(d => !ReferenceEquals(d, kept))],
            Unnamed: live.Any(l => IsOfSource(l, source) && rows[l.RecordId].Sender is null
                && anchors.All(a => a.All(other => !IsOneDose(l, other, rows)))),
            Unsure: false);

        // The merge compares the primaries of two groups and guards on every member, deleted ones too. Which
        // records will lead is not settled here, so every pair has to pass.
        bool Joins(
            IReadOnlyList<LinkedRecordEntity> stray, IReadOnlyList<LinkedRecordEntity> dose,
            IReadOnlyList<LinkedRecordTypes.GroupMember> deletedNear, IReadOnlyDictionary<Guid, DuplicateMatching.RecordInfo> info)
        {
            List<LinkedRecordTypes.GroupMember> members = [.. dose.Select(MemberOf), .. deletedNear];
            return stray.Where(IsLive).All(s => dose.Where(IsLive).All(d =>
                    Math.Abs(d.SourceTimestamp - s.SourceTimestamp) <= DuplicateMatching.MatchingWindowMillis && HoldOneValue(d, s)))
                && !stray.Any(s => DuplicateMatching.RefusesTightJoin(
                    recordType, MemberOf(s), [.. members.Where(m => m.RecordId != s.RecordId)], info));
        }

        static LinkedRecordTypes.GroupMember MemberOf(LinkedRecordEntity l) => new(l.RecordId, l.DataSource);
    }

    /// <summary>
    /// The dose, by its place in time, of each live link from a source that <paramref name="strays"/> hold, theirs
    /// and the group's. The copies of such a source, in the group and out of it, are the doses in time order: a
    /// clock ahead of the app's by some seconds puts the copy of one dose nearer to the next.
    /// </summary>
    /// <returns>
    /// Null when no such order is to be had: a source has not one copy per dose, or gives a stray another
    /// dose than the stray's other source does.
    /// </returns>
    private static Dictionary<LinkedRecordEntity, int>? PlaceStrays(
        IReadOnlyList<IReadOnlyList<LinkedRecordEntity>> strays, List<LinkedRecordEntity> live, int doses,
        Func<LinkedRecordEntity, bool> isLive)
    {
        var places = new Dictionary<LinkedRecordEntity, int>();
        var outside = strays.SelectMany(s => s).Where(isLive).ToList();
        foreach (var strayed in outside.Select(l => l.DataSource).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var inTime = outside.Concat(live).Where(l => IsOfSource(l, strayed))
                .OrderBy(l => l.SourceTimestamp).ThenBy(l => l.RecordId).ToList();
            if (inTime.Count != doses)
                return null;
            for (var i = 0; i < inTime.Count; i++)
                places[inTime[i]] = i;
        }

        return strays.All(s => s.Where(isLive).Select(l => places[l]).Distinct().Count() == 1) ? places : null;
    }

    private static bool IsOfSource(LinkedRecordEntity link, string source) =>
        string.Equals(link.DataSource, source, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether two live records are one event stored twice, or less than <see cref="MinGapMillis"/> apart as they
    /// were linked or as they are now.
    /// </summary>
    private static bool IsOneDose(LinkedRecordEntity a, LinkedRecordEntity b, IReadOnlyDictionary<Guid, Row> rows)
    {
        var (first, second) = (rows[a.RecordId], rows[b.RecordId]);
        return Math.Abs(a.SourceTimestamp - b.SourceTimestamp) < MinGapMillis
            || Math.Abs(first.Mills - second.Mills) < MinGapMillis
            || first.IsSameRecordAs(second);
    }

    /// <summary><paramref name="links"/>, in time order, as the doses they report: a link joins every dose that holds a copy of it.</summary>
    private static List<List<LinkedRecordEntity>> DosesOf(
        IEnumerable<LinkedRecordEntity> links, IReadOnlyDictionary<Guid, Row> rows)
    {
        var doses = new List<List<LinkedRecordEntity>>();
        foreach (var link in links)
        {
            var same = doses.Where(dose => dose.Any(l => IsOneDose(link, l, rows))).ToList();
            if (same.Count == 0)
            {
                doses.Add([link]);
                continue;
            }

            same[0].Add(link);
            foreach (var joined in same.Skip(1))
            {
                same[0].AddRange(joined);
                doses.Remove(joined);
            }
        }

        return doses;
    }
}
