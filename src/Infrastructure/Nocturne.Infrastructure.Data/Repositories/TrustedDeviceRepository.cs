using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="ITrustedDeviceRepository"/> over <see cref="NocturneDbContext"/>, one context per
/// call. A change to a stored device is one statement: a tracked save fails when another request
/// deletes the row between its read and its write.
/// </summary>
public class TrustedDeviceRepository : ITrustedDeviceRepository
{
    private readonly INocturneDbContextFactory _contexts;

    public TrustedDeviceRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Holds the subject's row shared, so the removal of the authenticator and the end of the other sessions,
    /// which each remove devices too, either commit before the basis is read or wait and remove this device
    /// (<see cref="MembershipLock"/>).
    /// </remarks>
    public virtual async Task<Guid?> CreateAsync(NewTrustedDevice device, DeviceTrustBasis basis, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var id = Guid.CreateVersion7();
        return await db.ExecuteInTransactionAsync<Guid?>(
            async token =>
            {
                await db.LockSubjectRowSharedAsync(device.SubjectId, token);
                if (!await db.TotpCredentials.AnyAsync(
                        c => c.Id == basis.AuthenticatorId && c.SubjectId == device.SubjectId, token)
                    || !await db.RefreshTokens.AnyAsync(
                        t => t.TokenHash == basis.SessionTokenHash && t.SubjectId == device.SubjectId && t.RevokedAt == null,
                        token))
                    return null;

                db.TrustedDevices.Add(new TrustedDeviceEntity
                {
                    Id = id,
                    SubjectId = device.SubjectId,
                    TokenHash = device.TokenHash,
                    DeviceDescription = device.DeviceDescription,
                    CreatedAt = device.CreatedAt,
                    ExpiresAt = device.ExpiresAt,
                });
                await db.SaveChangesAsync(token);
                return id;
            },
            verifySucceeded: async (stored, token) =>
                stored is not null && await db.TrustedDevices.AnyAsync(d => d.Id == id, token),
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<TrustedDeviceRecord?> FindByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = await db.TrustedDevices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.TokenHash == tokenHash, ct);
        return entity is null ? null : ToRecord(entity);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> MarkUsedAsync(Guid deviceId, DateTime now, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.TrustedDevices
            .Where(d => d.Id == deviceId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastUsedAt, now), ct) == 1;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TrustedDeviceRecord>> ListAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entities = await db.TrustedDevices.AsNoTracking()
            .Where(d => d.SubjectId == subjectId)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(ct);
        return entities.Select(ToRecord).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RemoveAsync(Guid deviceId, Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.TrustedDevices
            .Where(d => d.Id == deviceId && d.SubjectId == subjectId)
            .ExecuteDeleteAsync(ct) == 1;
    }

    /// <inheritdoc/>
    /// <remarks>Holds the subject's row <c>FOR UPDATE</c>, so a device being trusted is stored first and removed too.</remarks>
    public virtual async Task<int> RemoveAllAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await db.LockSubjectRowAsync(subjectId, token);
                return await db.TrustedDevices
                    .Where(d => d.SubjectId == subjectId)
                    .ExecuteDeleteAsync(token);
            },
            standsWithoutCheck: removed => removed == 0,
            ct: ct);
    }

    private static TrustedDeviceRecord ToRecord(TrustedDeviceEntity entity) => new(
        entity.Id,
        entity.SubjectId,
        entity.TokenHash,
        entity.DeviceDescription,
        entity.CreatedAt,
        entity.LastUsedAt,
        entity.ExpiresAt);
}
