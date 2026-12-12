using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The tenant's <see cref="RemoteControlRegistrationEntity"/> rows, and the <see cref="RemoteControlChangeEntity"/>
/// stamp each write and delete moves in the same transaction.
/// </summary>
/// <remarks>
/// Each write and delete holds the stamp's row locked to its commit, so they commit one at a time in the order they
/// stamp, and the stamp only moves forward, whatever clock each instance reads.
/// </remarks>
public class RemoteControlRegistrationRepository(INocturneDbContextFactory contexts) : IRemoteControlRegistrationRepository
{
    /// <summary>How many registrations' <see cref="RemoteControlEcho"/>s are kept: a few replaced phones and reinstalls back.</summary>
    internal const int ServedEchoesKept = 16;

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemoteControlRegistration>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await Newest(db).ToListAsync(ct);
        return [.. rows.Select(RemoteControlRegistrationMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<RemoteControlRegistration?> GetAsync(string dataSource, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var row = await db.RemoteControlRegistrations.AsNoTracking()
            .FirstOrDefaultAsync(r => r.DataSource == dataSource, ct);
        return row is null ? null : RemoteControlRegistrationMapper.ToDomainModel(row);
    }

    /// <inheritdoc />
    public async Task<RemoteControlRegistration?> GetNewestAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var row = await Newest(db).FirstOrDefaultAsync(ct);
        return row is null ? null : RemoteControlRegistrationMapper.ToDomainModel(row);
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetLastChangedAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var changedAt = await db.RemoteControlChanges.AsNoTracking()
            .Select(c => (DateTime?)c.ChangedAt)
            .FirstOrDefaultAsync(ct);
        return changedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemoteControlEcho>> GetServedEchoesAsync(CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return ReadEchoes(await db.RemoteControlChanges.AsNoTracking().Select(c => c.ServedEchoes).FirstOrDefaultAsync(ct));
    }

    /// <inheritdoc />
    public async Task<bool> HoldsAsync(string source, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.RemoteControlRegistrations.AnyAsync(r => r.DataSource == source || r.Device == source, ct);
    }

    private static IQueryable<RemoteControlRegistrationEntity> Newest(NocturneDbContext db) =>
        db.RemoteControlRegistrations.AsNoTracking()
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id);

    /// <inheritdoc />
    /// <remarks>
    /// A first write that loses a race with another for the same data source replaces the one that won.
    /// </remarks>
    public async Task<RemoteControlRegistrationWrite> PutAsync(
        RemoteControlRegistration registration, CancellationToken ct = default)
    {
        try
        {
            return await WriteAsync(registration, ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            return await WriteAsync(registration, ct);
        }
    }

    private async Task<RemoteControlRegistrationWrite> WriteAsync(
        RemoteControlRegistration registration, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var stamp = await LockStampAsync(db, token);
            var row = await db.RemoteControlRegistrations
                .FirstOrDefaultAsync(r => r.DataSource == registration.DataSource, token);

            var created = row is null;
            if (row is null)
            {
                row = new RemoteControlRegistrationEntity { Id = Guid.CreateVersion7(), DataSource = registration.DataSource };
                db.RemoteControlRegistrations.Add(row);
            }
            else
            {
                row.WriterGrantId = db.AuditContext?.WriterGrantId;
            }

            RemoteControlRegistrationMapper.Replace(row, registration);

            // A write that changes nothing is still the newest: it wins over a legacy upload made since.
            row.UpdatedAt = Touch(
                db, stamp, ProfileUploaderFields.EchoOf(RemoteControlRegistrationMapper.ToDomainModel(row)));
            await db.SaveChangesAsync(token);

            return new RemoteControlRegistrationWrite(RemoteControlRegistrationMapper.ToDomainModel(row), created);
        }, ct: ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// What the registration served is still remembered, so a read of it saved back after the delete is still told
    /// from an upload (<see cref="ProfileUploaderFields.Keep"/>).
    /// </remarks>
    public async Task<bool> DeleteAsync(string dataSource, CancellationToken ct = default) =>
        await RemoveAsync(rows => rows.Where(r => r.DataSource == dataSource), forget: false, ct) > 0;

    /// <inheritdoc />
    /// <remarks>A purge forgets what the purged registrations served, with the rest of their data.</remarks>
    public Task<int> DeleteAsync(RecordSelector selector, CancellationToken ct = default) =>
        selector switch
        {
            RecordSelector.BySource s => RemoveAsync(
                rows => rows.Where(r => r.DataSource == s.Source || r.Device == s.Source), forget: true, ct),
            RecordSelector.ByWriters w => RemoveAsync(
                rows => rows.Where(r => r.WriterGrantId != null && w.GrantIds.Contains(r.WriterGrantId.Value)),
                forget: true, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(selector), selector, null),
        };

    /// <summary>
    /// Removes the rows <paramref name="select"/> picks through the change tracker, so the mutation audit records each,
    /// and, when <paramref name="forget"/>, the <see cref="RemoteControlEcho"/>s of their data sources.
    /// </summary>
    private async Task<int> RemoveAsync(
        Func<IQueryable<RemoteControlRegistrationEntity>, IQueryable<RemoteControlRegistrationEntity>> select,
        bool forget,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            var stamp = await LockStampAsync(db, token);
            var rows = await select(db.RemoteControlRegistrations).ToListAsync(token);
            if (rows.Count == 0)
                return 0;

            db.RemoteControlRegistrations.RemoveRange(rows);
            Touch(db, stamp, served: null, forget ? [.. rows.Select(r => r.DataSource)] : null);
            await db.SaveChangesAsync(token);
            return rows.Count;
        }, ct: ct);
    }

    /// <summary>
    /// The tenant's <see cref="RemoteControlChangeEntity"/>, locked to the commit, or null before the first write. A
    /// first write racing another for the stamp fails on its unique index, which <see cref="PutAsync"/> retries.
    /// </summary>
    private static async Task<RemoteControlChangeEntity?> LockStampAsync(NocturneDbContext db, CancellationToken ct) =>
        db.Database.IsNpgsql()
            ? (await db.RemoteControlChanges
                .FromSql($"SELECT * FROM remote_control_changes WHERE tenant_id = {db.TenantId} FOR UPDATE")
                .ToListAsync(ct)).SingleOrDefault()
            : await db.RemoteControlChanges.FirstOrDefaultAsync(ct);

    /// <summary>
    /// Moves the locked <paramref name="stamp"/> to now, or just past where it stands when that is not before now (a
    /// write stamped by an instance whose clock runs ahead), adding it on the first write, records
    /// <paramref name="served"/> as the newest echo, forgets the echoes of the <paramref name="forgotten"/> data
    /// sources, and returns the time it moved to.
    /// </summary>
    private static DateTime Touch(
        NocturneDbContext db, RemoteControlChangeEntity? stamp, RemoteControlEcho? served,
        IReadOnlyCollection<string>? forgotten = null)
    {
        var now = db.NowAtStoredPrecision();
        if (stamp is null)
        {
            stamp = new RemoteControlChangeEntity { Id = Guid.CreateVersion7(), ChangedAt = now };
            db.RemoteControlChanges.Add(stamp);
        }
        else
        {
            stamp.ChangedAt = now > stamp.ChangedAt ? now : stamp.ChangedAt.AddTicks(TimeSpan.TicksPerMicrosecond);
        }

        if (served is not null || forgotten is { Count: > 0 })
        {
            var kept = ReadEchoes(stamp.ServedEchoes).Where(echo =>
                echo.Fields != served?.Fields && !(echo.DataSource is { } source && forgotten?.Contains(source) == true));
            List<RemoteControlEcho> echoes = served is null ? [.. kept] : [served, .. kept];
            stamp.ServedEchoes = echoes.Count == 0 ? null : JsonSerializer.Serialize(echoes.Take(ServedEchoesKept));
        }

        return stamp.ChangedAt;
    }

    private static IReadOnlyList<RemoteControlEcho> ReadEchoes(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<List<RemoteControlEcho>>(json) ?? [];
}
