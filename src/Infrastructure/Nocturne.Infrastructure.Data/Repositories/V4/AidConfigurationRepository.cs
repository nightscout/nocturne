using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

public class AidConfigurationRepository(INocturneDbContextFactory contexts) : IAidConfigurationRepository
{
    /// <summary>First key of the advisory lock that serialises the writes of one tenant's history.</summary>
    private const int WriteLockClass = 0x4E41_4943;

    /// <inheritdoc />
    /// <remarks>
    /// Reads and writes with the history clamp lifted: a clamped uploader's report is compared with the period it falls
    /// in, which the clamp can hide. No row is returned.
    /// </remarks>
    public async Task RecordAsync(IReadOnlyCollection<AidConfigurationObservation> observations, CancellationToken ct = default)
    {
        if (observations.Count == 0)
            return;

        await using var db = await contexts.CreateAsync(ct);
        var now = RecordTime.AtMillisecond(db.NowAtStoredPrecision());
        var reports = observations
            .Select(o => o with { At = o.At > now ? now : RecordTime.AtMillisecond(o.At) })
            .OrderBy(o => o.At)
            .ToList();

        await db.ExecuteInTransactionAsync(
            async token =>
            {
                await db.LockForTransactionAsync(WriteLockClass, db.TenantId, token);
                await db.WriteWithHistoryClampLiftedAsync(t => FoldAsync(db, reports, t), token);
            },
            ct);
    }

    private static async Task<int> FoldAsync(
        NocturneDbContext db, IReadOnlyList<AidConfigurationObservation> reports, CancellationToken ct)
    {
        var (first, last) = (reports[0].At, reports[^1].At);
        var rows = await db.AidConfigurations
            .Where(c => c.StartTimestamp <= last && (c.EndTimestamp == null || c.EndTimestamp >= first))
            .OrderBy(c => c.StartTimestamp)
            .ToListAsync(ct);
        if (await db.AidConfigurations.Where(c => c.StartTimestamp > last).OrderBy(c => c.StartTimestamp)
                .FirstOrDefaultAsync(ct) is { } following)
            rows.Add(following);

        var timeline = rows.Select(row => new Period(row, AidConfigurationMapper.ToDomainModel(row).Configuration)).ToList();
        foreach (var report in reports)
            Fold(db, timeline, report);

        for (var i = 0; i < timeline.Count - 1; i++)
            timeline[i].Row.EndTimestamp = timeline[i + 1].Row.StartTimestamp;

        return await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Settles one report among the periods. A report inside the confirmed part of a period that names another
    /// configuration splits it: the period is known again only from its last report. The first of two reports of one
    /// instant stands, so a report sent again changes nothing.
    /// </summary>
    private static void Fold(NocturneDbContext db, List<Period> timeline, AidConfigurationObservation report)
    {
        var index = timeline.FindLastIndex(p => p.Row.StartTimestamp <= report.At);
        if (index >= 0)
        {
            var (row, configuration) = timeline[index];
            if (configuration.Equals(report.Configuration))
            {
                if (report.At > row.LastSeenAt)
                    row.LastSeenAt = report.At;
                return;
            }

            if (report.At == row.StartTimestamp || report.At == row.LastSeenAt)
                return;

            if (report.At < row.LastSeenAt)
            {
                Insert(index + 1, new(row.LastSeenAt, row.Source, row.App, configuration));
                row.LastSeenAt = row.StartTimestamp;
                Insert(index + 1, report);
                return;
            }
        }

        if (index + 1 < timeline.Count && timeline[index + 1].Configuration.Equals(report.Configuration))
            timeline[index + 1].Row.StartTimestamp = report.At;
        else
            Insert(index + 1, report);

        void Insert(int at, AidConfigurationObservation o)
        {
            var added = AidConfigurationMapper.ToEntity(new(o.At, o.At, null, o.Source, o.App, o.Configuration));
            db.AidConfigurations.Add(added);
            timeline.Insert(at, new(added, o.Configuration));
        }
    }

    private sealed record Period(AidConfigurationEntity Row, AidConfiguration Configuration);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AidConfigurationPeriod>> GetOverlappingAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.AidConfigurations.AsNoTracking()
            .Where(c => c.StartTimestamp <= to && (c.EndTimestamp == null || c.EndTimestamp > from))
            .OrderByDescending(c => c.StartTimestamp)
            .Take(limit)
            .ToListAsync(ct);
        rows.Reverse();
        return rows.ConvertAll(AidConfigurationMapper.ToDomainModel);
    }
}
