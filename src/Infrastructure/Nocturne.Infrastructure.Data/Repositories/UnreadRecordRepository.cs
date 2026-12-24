using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <inheritdoc cref="IUnreadRecordRepository"/>
public class UnreadRecordRepository(INocturneDbContextFactory contexts, TimeProvider time) : IUnreadRecordRepository
{
    public async Task<IReadOnlyList<StandingUnreadRecord>> GetAsync(string connectorName, CancellationToken ct = default)
    {
        var name = ConnectorNames.Canonical(connectorName);
        await using var db = await contexts.CreateAsync(ct);
        return await ReadAsync(db.ConnectorUnreadRecords.Where(r => r.ConnectorConfiguration!.ConnectorName == name), ct);
    }

    public async Task<IReadOnlyList<StandingUnreadRecord>> GetShownAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await ReadAsync(db.ConnectorUnreadRecords.Where(r => r.DismissedAt == null), ct);
    }

    public async Task<bool> ApplyAsync(
        string connectorName, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read,
        CancellationToken ct = default)
    {
        var name = ConnectorNames.Canonical(connectorName);
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreateAsync(ct);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.PlanForEachArrayAsync(Math.Max(leftOut.Count, read.Count), ct);

            var configuration = await db.ConnectorConfigurations
                .Where(c => c.ConnectorName == name).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(ct);
            if (configuration is not { } configurationId)
                return false;

            if (read.Count > 0)
            {
                string[] keys = [.. read];
                await db.ConnectorUnreadRecords
                    .Where(r => r.ConnectorConfigurationId == configurationId && keys.Contains(r.RecordKey))
                    .ExecuteDeleteAsync(ct);
            }

            if (leftOut.Count > 0)
                await KeepAsync(db, configurationId, [.. leftOut.OrderBy(r => r.Key, StringComparer.Ordinal)], now, ct);

            await transaction.CommitAsync(ct);
            return true;
        });
    }

    private static Task KeepAsync(
        NocturneDbContext db, Guid configurationId, UnreadRecord[] records, DateTime now, CancellationToken ct)
    {
        Guid[] ids = [.. records.Select(_ => Guid.CreateVersion7())];
        string[] keys = [.. records.Select(r => r.Key)];
        string[] kinds = [.. records.Select(r => r.Kind.ToString())];
        DateTime?[] times = [.. records.Select(r => r.At is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : (DateTime?)null)];
        string?[] names = [.. records.Select(r => Fit(r.Name))];
        bool[] keeps = [.. records.Select(r => r.KeepsEarlierVersion)];
        bool[] active = [.. records.Select(r => r.IsActive)];
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO connector_unread_records AS r
                (id, tenant_id, connector_configuration_id, record_key, kind, recorded_at, name,
                 keeps_earlier_version, is_active, first_left_out_at)
            SELECT n.id, {db.TenantId}, {configurationId}, n.record_key, n.kind, n.recorded_at, n.name,
                   n.keeps_earlier_version, n.is_active, {now}
            FROM unnest({ids}, {keys}, {kinds}, {times}, {names}, {keeps}, {active})
                AS n (id, record_key, kind, recorded_at, name, keeps_earlier_version, is_active)
            ON CONFLICT (connector_configuration_id, record_key) DO UPDATE SET
                kind = EXCLUDED.kind,
                recorded_at = EXCLUDED.recorded_at,
                name = EXCLUDED.name,
                keeps_earlier_version = EXCLUDED.keeps_earlier_version,
                is_active = EXCLUDED.is_active,
                first_left_out_at = CASE WHEN r.kind = EXCLUDED.kind THEN r.first_left_out_at ELSE EXCLUDED.first_left_out_at END,
                announced_at = CASE WHEN r.kind = EXCLUDED.kind THEN r.announced_at END,
                dismissed_at = CASE WHEN r.kind = EXCLUDED.kind THEN r.dismissed_at END
            WHERE (r.kind, r.recorded_at, r.name, r.keeps_earlier_version, r.is_active)
                IS DISTINCT FROM
                (EXCLUDED.kind, EXCLUDED.recorded_at, EXCLUDED.name, EXCLUDED.keeps_earlier_version, EXCLUDED.is_active)
            """, ct);
    }

    public async Task MarkAnnouncedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return;

        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreateAsync(ct);
        await db.ConnectorUnreadRecords
            .Where(r => ids.Contains(r.Id) && r.AnnouncedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.AnnouncedAt, now), ct);
    }

    public async Task<int> DismissAsync(string connectorName, DateTime through, CancellationToken ct = default)
    {
        var name = ConnectorNames.Canonical(connectorName);
        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreateAsync(ct);
        return await db.ConnectorUnreadRecords
            .Where(r => r.ConnectorConfiguration!.ConnectorName == name
                && r.DismissedAt == null
                && r.FirstLeftOutAt <= through)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.DismissedAt, now), ct);
    }

    private static async Task<IReadOnlyList<StandingUnreadRecord>> ReadAsync(
        IQueryable<ConnectorUnreadRecordEntity> records, CancellationToken ct) =>
        await records.AsNoTracking()
            .OrderBy(r => r.FirstLeftOutAt).ThenBy(r => r.RecordKey)
            .Select(r => new StandingUnreadRecord(
                r.Id,
                r.ConnectorConfiguration!.ConnectorName,
                new UnreadRecord(r.Kind, r.RecordKey, r.RecordedAt)
                {
                    Name = r.Name,
                    KeepsEarlierVersion = r.KeepsEarlierVersion,
                    IsActive = r.IsActive,
                },
                r.FirstLeftOutAt,
                r.AnnouncedAt,
                r.DismissedAt))
            .ToListAsync(ct);

    private static string? Fit(string? name) =>
        name is null ? null : ColumnText.Fit(StorableText.ForJsonb(name), ConnectorUnreadRecordEntity.NameLength);
}
