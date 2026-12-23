using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IRecoveryCodeRepository"/> over <see cref="NocturneDbContext"/>, one context per call,
/// or the caller's <see cref="DbUnitOfWork"/> for the invalidation when constructed over one.
/// The consume is an <c>ExecuteUpdate</c> whose predicate is the code's liveness, so the row's
/// lock, not the change tracker, decides which of two presentations of a code spends it.
/// </summary>
public class RecoveryCodeRepository : IRecoveryCodeRepository
{
    private readonly INocturneDbContextFactory? _contexts;
    private readonly DbUnitOfWork? _unit;

    /// <summary>A repository whose calls each open their own context.</summary>
    public RecoveryCodeRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <summary>
    /// A repository whose invalidation runs on <paramref name="unit"/>, which the caller owns. Called
    /// inside the work the owner commits, it lands with that work or not at all.
    /// </summary>
    public RecoveryCodeRepository(DbUnitOfWork unit)
    {
        _unit = unit ?? throw new ArgumentNullException(nameof(unit));
    }

    private INocturneDbContextFactory Standalone => _contexts ?? throw new InvalidOperationException(
        "A repository over a unit of work serves only the invalidation of a subject's codes.");

    /// <inheritdoc/>
    public virtual async Task ReplaceAsync(Guid subjectId, IReadOnlyList<string> codeHashes, DateTime now, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        var existing = await db.RecoveryCodes.Where(r => r.SubjectId == subjectId).ToListAsync(ct);
        db.RecoveryCodes.RemoveRange(existing);
        foreach (var hash in codeHashes)
        {
            db.RecoveryCodes.Add(new RecoveryCodeEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = subjectId,
                CodeHash = hash,
                CreatedAt = now,
            });
        }

        CredentialAudit.StageRecoveryCodesCreated(db, subjectId, codeHashes.Count, replaced: existing.Count > 0);
        await db.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<RecoveryCodeHash>> GetLiveAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await Live(db, subjectId)
            .OrderBy(r => r.Id)
            .Select(r => new RecoveryCodeHash(r.Id, r.CodeHash))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TryConsumeAsync(
        Guid codeId, DateTime now, CancellationToken ct, Func<CancellationToken, Task>? withSpend = null)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var consumed = await db.RecoveryCodes
                    .Where(r => r.Id == codeId && r.UsedAt == null && r.InvalidatedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.UsedAt, now), token);
                if (consumed != 1)
                    return false;
                if (withSpend is not null)
                    await withSpend(token);
                return true;
            },
            standsWithoutCheck: consumed => !consumed,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> InvalidateLiveAsync(Guid subjectId, DateTime now, CancellationToken ct)
    {
        await using var lease = await DbContextLease.OpenAsync(_unit, _contexts, ct);
        var db = lease.Context;
        var live = await Live(db, subjectId).ToListAsync(ct);
        foreach (var code in live)
            code.InvalidatedAt = now;

        if (live.Count > 0)
            CredentialAudit.StageRecoveryCodesCancelled(db, subjectId, live.Count);
        await db.SaveChangesAsync(ct);
        return live.Count;
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountLiveAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await Live(db, subjectId).CountAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> HasCodesAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await db.RecoveryCodes.AnyAsync(r => r.SubjectId == subjectId && r.InvalidatedAt == null, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AnyInvalidatedAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await db.RecoveryCodes.AnyAsync(r => r.SubjectId == subjectId && r.InvalidatedAt != null, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AnyAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await Standalone.CreateAsync(ct);
        return await db.RecoveryCodes.AnyAsync(r => r.SubjectId == subjectId, ct);
    }

    private static IQueryable<RecoveryCodeEntity> Live(NocturneDbContext db, Guid subjectId) =>
        db.RecoveryCodes.Where(r => r.SubjectId == subjectId && r.UsedAt == null && r.InvalidatedAt == null);
}
