using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Services.Seeding;

/// <summary>
/// The simulation a tenant's sample data came from, and how far it is written. Held in the tenant's
/// <see cref="SampleDataTimelineEntity"/> so <see cref="SampleDataLiveFeed"/> can continue it after a
/// restart: the generator only repeats a seed exactly when it starts on the same day, in the same
/// zone, and keeps its loop interruptions clear of the same end.
/// </summary>
/// <param name="FirstDay">The local date of the seed's first step.</param>
/// <param name="SeedEnd">The instant the seed was generated to.</param>
/// <param name="WrittenThrough">Every generated record timestamped before this instant is stored.</param>
/// <param name="ZoneId">The IANA zone the seed laid its days out in.</param>
/// <param name="DataSource">The data source the seed stamped on its records.</param>
/// <param name="ArchetypeKey">The key of the demo person the seed shaped its data for; null for any other seed.</param>
internal sealed record SampleDataTimeline(
    DateTime FirstDay,
    DateTime SeedEnd,
    DateTime WrittenThrough,
    string ZoneId,
    string DataSource,
    string? ArchetypeKey = null)
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>
    /// Held by a seed for its whole run and by each live advance, one at a time per tenant, so the
    /// feed neither writes the old simulation into a re-seed nor saves the old timeline over the new
    /// one. In-process only, so it assumes one API process per database: the row is written when a seed ends, so it
    /// claims nothing while one runs, and a transaction-scoped advisory lock cannot span a seed's many transactions.
    /// Two APIs seeding one unseeded person would both purge and both write treatments.
    /// </summary>
    public static SemaphoreSlim GateFor(Guid tenantId) => Gates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));

    public static async Task<SampleDataTimeline?> ReadAsync(NocturneDbContext db, CancellationToken ct)
    {
        var row = await db.SampleDataTimelines.AsNoTracking().FirstOrDefaultAsync(ct);
        return row is null
            ? null
            : new SampleDataTimeline(
                DateTime.SpecifyKind(row.FirstDay, DateTimeKind.Unspecified),
                row.SeedEnd,
                row.WrittenThrough,
                row.ZoneId,
                row.DataSource,
                row.ArchetypeKey);
    }

    public static async Task WriteAsync(NocturneDbContext db, SampleDataTimeline timeline, CancellationToken ct)
    {
        var row = await db.SampleDataTimelines.FirstOrDefaultAsync(ct);
        if (row is null)
        {
            row = new SampleDataTimelineEntity { TenantId = db.TenantId };
            db.SampleDataTimelines.Add(row);
        }

        row.FirstDay = timeline.FirstDay.Date;
        row.SeedEnd = timeline.SeedEnd;
        row.WrittenThrough = timeline.WrittenThrough;
        row.ZoneId = timeline.ZoneId;
        row.DataSource = timeline.DataSource;
        row.ArchetypeKey = timeline.ArchetypeKey;

        await db.SaveChangesAsync(ct);
    }
}
