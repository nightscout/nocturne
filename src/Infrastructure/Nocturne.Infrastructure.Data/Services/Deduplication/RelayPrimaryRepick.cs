using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// Moves the primary of each stored duplicate group a relay's copy leads, and that holds a copy from
/// another source, onto the member <see cref="DuplicateMatching.PickSurvivor(RecordType, IEnumerable{LinkedRecordEntity}, IReadOnlyDictionary{Guid, DuplicateMatching.RecordInfo})"/>
/// picks, for groups linked before the rank put a relay's copy last.
/// </summary>
/// <remarks>
/// <para>
/// Silent: a move goes through <see cref="DuplicateGroupPrimaries.RepickWithStreamsAsync"/> alone, which stamps no
/// row's <c>sys_updated_at</c> and publishes nothing, so no client is sent the move. The group is served
/// under the id it was served under before (<see cref="DuplicateGroupServing"/>).
/// </para>
/// <para>
/// Each batch is one transaction holding the tenant's dedup write lock, which the linker takes too, and
/// planned for its arrays (<see cref="ArrayFilterPlans"/>). Links are walked by record id, which
/// <c>ix_linked_records_tenant_type_id</c> orders, from <see cref="JobCursor.Id"/> within the type at
/// <see cref="JobCursor.Page"/> of <see cref="LinkedRecordTypes.TypePhases"/>; a moved group no longer has a relay primary, so a run
/// started again from the beginning moves nothing twice.
/// </para>
/// </remarks>
internal static class RelayPrimaryRepick
{
    /// <summary>Groups one batch moves.</summary>
    internal const int BatchSize = 1000;

    /// <summary>Links one statement of the search reads.</summary>
    internal const int LinksPerPage = 5_000;

    /// <summary>The audit action of the row each slice writes.</summary>
    internal const string AuditAction = "repick";

    /// <summary>
    /// Runs from <paramref name="from"/> until every type is walked or <paramref name="sliceLength"/> has
    /// passed, then writes one <c>mutation_audit_log</c> row with the groups moved per record type, if any.
    /// A slice from the beginning first requests the glucose stream recompute, since the stream rule
    /// ranks a relay's stream last too (<see cref="Core.Models.V4.CanonicalGlucoseStream"/>).
    /// </summary>
    /// <param name="db">The tenant's context.</param>
    /// <param name="from">Where the slice starts.</param>
    /// <param name="sliceLength">How long the slice lasts.</param>
    /// <param name="outrankedEvents">Takes the device events that no longer lead their group.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Where the next slice resumes, null when the walk is done, and the model types it moved.</returns>
    public static async Task<RelayPrimaryRepickSlice> RunAsync(
        NocturneDbContext db, JobCursor? from, TimeSpan sliceLength, List<Guid> outrankedEvents, CancellationToken ct)
    {
        var moved = new Dictionary<RecordType, int>();
        var next = await WalkAsync(db, from, sliceLength, moved, outrankedEvents, ct);
        return new RelayPrimaryRepickSlice(next, [.. moved.Keys.Select(V4RecordTables.ModelOf).Distinct()]);
    }

    private static async Task<JobCursor?> WalkAsync(
        NocturneDbContext db, JobCursor? from, TimeSpan sliceLength, Dictionary<RecordType, int> moved,
        List<Guid> outrankedEvents, CancellationToken ct)
    {
        if (from is null)
            // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
            await db.ExecuteInTransactionAsync(token => GlucoseStreamFlags.RequestHistoryAsync(db, stamp: false, token), ct: ct);

        var slice = Stopwatch.StartNew();
        try
        {
            var after = from?.Id;
            for (var index = from?.Page ?? 0; index < LinkedRecordTypes.TypePhases.Length; index++)
            {
                var recordType = LinkedRecordTypes.TypePhases[index].RecordType;
                do
                {
                    var page = await NextPageAsync(db, recordType, after, ct);
                    foreach (var batch in (await RelayLedGroupsAsync(db, recordType, page.Found, ct)).Chunk(BatchSize))
                    {
                        var repicked = await LinkedRecordTypes.UnderWriteLockAsync(db, async token =>
                        {
                            await db.PlanForEachArrayAsync(batch.Length, token);
                            using var unstamped = GlucoseStreamFlags.WithoutStamping();
                            return await DuplicateGroupPrimaries.RepickWithStreamsAsync(db, recordType, batch, token);
                        }, ct);
                        if (repicked.Live.Count > 0)
                            moved[recordType] = moved.GetValueOrDefault(recordType) + repicked.Live.Count;
                        if (recordType == RecordType.DeviceEvent)
                            outrankedEvents.AddRange(repicked.Demoted);
                    }

                    after = page.Next;
                    if (after is not null && slice.Elapsed >= sliceLength)
                        return new JobCursor(Id: after, Page: index);
                }
                while (after is not null);
            }

            return null;
        }
        finally
        {
            await AuditAsync(db, moved);
        }
    }

    /// <summary>
    /// The next <see cref="LinksPerPage"/> links of <paramref name="recordType"/> after the record
    /// <paramref name="after"/>, of which the primaries that are a relay's copy (<see cref="DuplicateMatching.RelaysOf"/>)
    /// are found.
    /// </summary>
    private static Task<RowsReadPage<Guid>> NextPageAsync(
        NocturneDbContext db, RecordType recordType, Guid? after, CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        var relays = RelaysOf(recordType);
        var links = db.LinkedRecords.AsNoTracking().Where(lr => lr.RecordType == key);
        if (after is { } last)
            links = links.Where(lr => lr.RecordId.CompareTo(last) > 0);
        return links.OrderBy(lr => lr.RecordId).ReadPageAsync(
            LinksPerPage,
            lr => new RowRead<Guid>(lr.RecordId, lr.IsPrimary && relays.Contains(lr.DataSource.ToLower())), ct);
    }

    /// <summary>The groups <paramref name="primaries"/> lead that hold a link from another source than a relay.</summary>
    private static async Task<Guid[]> RelayLedGroupsAsync(
        NocturneDbContext db, RecordType recordType, IReadOnlyList<Guid> primaries, CancellationToken ct)
    {
        if (primaries.Count == 0)
            return [];

        var key = RecordTypeKeys.Key(recordType);
        var relays = RelaysOf(recordType);
        Guid[] ids = [.. primaries];
        return await db.ReadPlannedForAsync(
            ids.Length,
            token => db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == key && ids.Contains(lr.RecordId))
                .Where(lr => db.LinkedRecords.Any(m =>
                    m.RecordType == key && m.CanonicalId == lr.CanonicalId && !relays.Contains(m.DataSource.ToLower())))
                .Select(lr => lr.CanonicalId)
                .Distinct()
                .ToArrayAsync(token),
            ct);
    }

    private static string[] RelaysOf(RecordType recordType) =>
        [.. DuplicateMatching.RelaysOf(recordType).Select(r => r.ToLowerInvariant())];

    /// <summary>
    /// The slice's one audit row, written for the job's system actor although system mutations write
    /// none but a soft delete's summary: the owner asked for the repick to be on record. Counts only,
    /// never a record.
    /// Uncancellable, so a slice that stops still records what it moved.
    /// </summary>
    private static async Task AuditAsync(NocturneDbContext db, IReadOnlyDictionary<RecordType, int> moved)
    {
        if (moved.Count == 0)
            return;

        var counts = moved.ToDictionary(m => RecordTypeKeys.Key(m.Key), m => m.Value);
        db.MutationAuditLog.Add(MutationAuditLogEntity.Create(
            db.TenantId,
            db.AuditContext,
            MutationAuditInterceptor.EntityName(typeof(LinkedRecordEntity)),
            null,
            AuditAction,
            JsonSerializer.Serialize(new Summary(counts.Values.Sum(), "relay-primaries", counts), MutationAuditInterceptor.JsonOptions),
            db.NowAtStoredPrecision()));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private sealed record Summary(int Count, string Scope, IReadOnlyDictionary<string, int> Counts);
}
