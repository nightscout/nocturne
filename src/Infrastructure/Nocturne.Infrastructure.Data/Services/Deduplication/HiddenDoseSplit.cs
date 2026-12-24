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
/// <param name="Edited">The groups left whole because a person edited a record of them.</param>
internal readonly record struct HiddenDoseTally(int Split, int Added, int Unnamed, int Edited)
{
    public HiddenDoseTally Plus(HiddenDoseTally other) =>
        new(Split + other.Split, Added + other.Added, Unnamed + other.Unnamed, Edited + other.Edited);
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
/// or source included, stays a copy of the nearest one. A group a person edited stays whole: they may have put
/// the missing dose into the one they saw.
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

    /// <summary>A record as the split reads it.</summary>
    /// <param name="Info">What matching reads of it.</param>
    /// <param name="Sender">What sent it (<see cref="SenderOf"/>), or null when it does not say.</param>
    /// <param name="PumpRecordId">The pump event it reports.</param>
    /// <param name="Edited">Whether a person changed one of its fields.</param>
    internal sealed record Row(DuplicateMatching.RecordInfo Info, string? Sender, string? PumpRecordId, bool Edited)
    {
        internal bool IsSameRecordAs(Row other) =>
            Info.IsWrittenAgainAs(other.Info)
            || (PumpRecordId is not null && string.Equals(PumpRecordId, other.PumpRecordId, StringComparison.Ordinal));
    }

    /// <summary>The doses of one group: the links that stay with its canonical id, and those of each new group.</summary>
    internal sealed record Plan(
        IReadOnlyList<LinkedRecordEntity> Kept, IReadOnlyList<IReadOnlyList<LinkedRecordEntity>> Added, bool Unnamed, bool Edited);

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
    /// <param name="tallies">Takes what each committed batch did, per type that had anything to tell.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Where the next slice resumes, null when the walk is done.</returns>
    public static Task<JobCursor?> RunAsync(
        NocturneDbContext db, JobCursor? from, TimeSpan sliceLength, Dictionary<RecordType, HiddenDoseTally> tallies,
        CancellationToken ct) =>
        DuplicateGroupWalk.RunAsync(
            from, sliceLength, DuplicateMatching.TracksTightSources,
            (recordType, after) => NextBatchAsync(db, recordType, after, ct),
            async (recordType, batch) =>
            {
                var tally = await LinkedRecordTypes.UnderWriteLockAsync(
                    db, token => SplitBatchAsync(db, recordType, batch, token), ct);
                if (tally != default)
                    tallies[recordType] = tallies.GetValueOrDefault(recordType).Plus(tally);
            });

    /// <summary>
    /// The next <see cref="DuplicateGroupWalk.BatchSize"/> groups of <paramref name="recordType"/> after
    /// <paramref name="after"/> that hold two links of one source that is split (<see cref="IsSplit"/>).
    /// </summary>
    internal static Task<Guid[]> NextBatchAsync(
        NocturneDbContext db, RecordType recordType, Guid? after, CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        var links = db.LinkedRecords.AsNoTracking()
            .Where(lr => lr.RecordType == key && !lr.DataSource.ToLower().EndsWith(DataSources.ConnectorSuffix));
        if (after is { } last)
            links = links.Where(lr => lr.CanonicalId.CompareTo(last) > 0);
        return links
            .GroupBy(lr => new { lr.CanonicalId, Source = lr.DataSource.ToLower() })
            .Where(g => g.Count() > 1)
            .Select(g => g.Key.CanonicalId)
            .Distinct()
            .OrderBy(id => id)
            .Take(DuplicateGroupWalk.BatchSize)
            .ToArrayAsync(ct);
    }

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
        var rows = await db.WriteWithHistoryClampLiftedAsync(
            token => V4RecordTables.Of(recordType)!.SplitRowsAsync(db, ids, token), ct);
        var info = rows.ToDictionary(r => r.Key, r => r.Value.Info);
        var stamp = await StampAsync(db, ct);

        var tally = default(HiddenDoseTally);
        var changes = new List<PrimaryChange>();
        foreach (var group in links.GroupBy(l => l.CanonicalId))
        {
            var plan = PlanOf([.. group], rows);
            tally = tally.Plus(new HiddenDoseTally(
                plan.Added.Count > 0 ? 1 : 0, plan.Added.Count, plan.Unnamed ? 1 : 0, plan.Edited ? 1 : 0));
            foreach (var dose in plan.Added)
            {
                var canonical = Guid.CreateVersion7();
                foreach (var link in dose)
                {
                    link.CanonicalId = canonical;
                    link.SysCreatedAt = stamp;
                }

                Lead(dose);
            }

            if (plan.Added.Count > 0 && !plan.Kept.Any(l => l.IsPrimary && info.TryGetValue(l.RecordId, out var ri) && !ri.IsDeleted))
                Lead(plan.Kept);
        }

        if (tally.Split == 0)
            return tally;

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

    /// <summary>The doses of the group of <paramref name="links"/>.</summary>
    internal static Plan PlanOf(IReadOnlyList<LinkedRecordEntity> links, IReadOnlyDictionary<Guid, Row> rows)
    {
        var ordered = links.OrderBy(l => l.SourceTimestamp).ThenBy(l => l.RecordId).ToList();
        var primary = ordered.FirstOrDefault(l => l.IsPrimary);
        var live = ordered.Where(l => rows.TryGetValue(l.RecordId, out var row) && !row.Info.IsDeleted).ToList();
        var bySource = live.Where(l => IsSplit(l.DataSource))
            .GroupBy(l => l.DataSource, StringComparer.OrdinalIgnoreCase)
            .Where(g => DosesOf(g, rows).Count > 1)
            .ToList();
        if (bySource.Count == 0)
            return new Plan(links, [], Unnamed: false, Edited: false);
        if (live.Any(l => rows[l.RecordId].Edited))
            return new Plan(links, [], Unnamed: false, Edited: true);

        var doses = bySource
            .SelectMany(g => g.Where(l => rows[l.RecordId].Sender is not null).GroupBy(l => rows[l.RecordId].Sender))
            .Select(g => DosesOf(g, rows))
            .OrderByDescending(d => d.Count)
            .ThenByDescending(d => d.Any(dose => primary is not null && dose.Contains(primary)))
            .FirstOrDefault();
        if (doses is not { Count: > 1 })
            return new Plan(
                links, [], Unnamed: bySource.Any(g => g.Any(l => rows[l.RecordId].Sender is null)), Edited: false);

        var anchors = doses.Select(d => d.ToList()).ToList();
        var placed = doses.SelectMany(d => d).ToHashSet();
        foreach (var link in ordered.Where(l => !placed.Contains(l)))
        {
            var written = rows.GetValueOrDefault(link.RecordId);
            var dose = Enumerable.Range(0, doses.Count)
                .OrderBy(i => written is not null && anchors[i].Any(a => rows[a.RecordId].IsSameRecordAs(written)) ? 0 : 1)
                .ThenBy(i => anchors[i].Min(a => Math.Abs(a.SourceTimestamp - link.SourceTimestamp)))
                .First();
            doses[dose].Add(link);
        }

        var kept = doses.Find(d => primary is not null && d.Contains(primary)) ?? doses[0];
        return new Plan(kept, [.. doses.Where(d => !ReferenceEquals(d, kept))], Unnamed: false, Edited: false);
    }

    /// <summary>
    /// <paramref name="links"/>, in time order, as the doses they report: a link joins every dose that holds a
    /// record of the same event or one less than <see cref="MinGapMillis"/> away.
    /// </summary>
    private static List<List<LinkedRecordEntity>> DosesOf(
        IEnumerable<LinkedRecordEntity> links, IReadOnlyDictionary<Guid, Row> rows)
    {
        var doses = new List<List<LinkedRecordEntity>>();
        foreach (var link in links)
        {
            var same = doses.Where(dose => dose.Any(l =>
                link.SourceTimestamp - l.SourceTimestamp < MinGapMillis
                || rows[link.RecordId].IsSameRecordAs(rows[l.RecordId]))).ToList();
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
