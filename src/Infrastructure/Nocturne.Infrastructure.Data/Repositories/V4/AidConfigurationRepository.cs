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
    internal const int WriteLockClass = 0x4E41_4943;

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
    /// Settles one report among the periods. The first of two reports of one instant stands, so a report sent again
    /// changes nothing. A report inside a period that names another configuration splits it, and each part keeps what
    /// its reports must have confirmed: they were at most <see cref="AidConfigurationPeriod.KnownAfterStatus"/> apart, so
    /// one lies within that of the split on either side. Reports of the split part that are sent again widen it.
    /// </summary>
    private static void Fold(NocturneDbContext db, List<Period> timeline, AidConfigurationObservation report)
    {
        var index = timeline.FindLastIndex(p => p.Row.StartTimestamp <= report.At);
        var previous = index >= 0 ? timeline[index] : null;
        var next = index + 1 < timeline.Count ? timeline[index + 1] : null;

        if (previous is not null && report.At <= previous.Row.LastSeenAt)
        {
            var row = previous.Row;
            if (previous.Configuration.Equals(report.Configuration)
                || report.At == row.StartTimestamp || report.At == row.LastSeenAt)
                return;

            var (left, right) = row.Source == AidConfigurationSource.SettingsDocument
                ? (row.StartTimestamp, row.LastSeenAt)
                : (Later(row.StartTimestamp, report.At - AidConfigurationPeriod.KnownAfterStatus),
                    Earlier(row.LastSeenAt, report.At + AidConfigurationPeriod.KnownAfterStatus));
            Insert(index + 1, new(right, row.LastSeenAt, row.EndTimestamp, row.Source, row.App, previous.Configuration));
            row.LastSeenAt = left;
            InsertReport();
            return;
        }

        var joinsPrevious = previous is not null && previous.Configuration.Equals(report.Configuration)
            && AidConfigurationPeriod.Joins(report.Source, previous.Row.LastSeenAt, report.At);
        var joinsNext = next is not null && next.Configuration.Equals(report.Configuration)
            && AidConfigurationPeriod.Joins(report.Source, report.At, next.Row.StartTimestamp);

        if (joinsPrevious && joinsNext)
        {
            previous!.Row.LastSeenAt = next!.Row.LastSeenAt;
            previous.Row.EndTimestamp = next.Row.EndTimestamp;
            db.AidConfigurations.Remove(next.Row);
            timeline.Remove(next);
        }
        else if (joinsPrevious)
            previous!.Row.LastSeenAt = report.At;
        else if (joinsNext)
            next!.Row.StartTimestamp = report.At;
        else
            InsertReport();

        void InsertReport() =>
            Insert(index + 1, new(report.At, report.At, null, report.Source, report.App, report.Configuration));

        void Insert(int at, AidConfigurationPeriod period)
        {
            var added = AidConfigurationMapper.ToEntity(period);
            db.AidConfigurations.Add(added);
            timeline.Insert(at, new(added, period.Configuration));
        }

        static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

        static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;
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

    /// <inheritdoc />
    public async Task<bool> AnyAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.AidConfigurations.AnyAsync(ct);
    }
}
