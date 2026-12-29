using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="ITotpCredentialRepository"/> over <see cref="NocturneDbContext"/>, one context per
/// call. The secret column is decrypted by the value converter when a row is materialized, so the
/// reads that do not need it project around it.
/// </summary>
public class TotpCredentialRepository : ITotpCredentialRepository
{
    private readonly INocturneDbContextFactory _contexts;

    public TotpCredentialRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateAsync(NewTotpCredential credential, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var entity = new TotpCredentialEntity
        {
            Id = credential.Id,
            SubjectId = credential.SubjectId,
            SecretKey = credential.SecretKey,
            Label = credential.Label,
            CreatedAt = credential.CreatedAt,
            LastUsedStep = credential.LastUsedStep,
            LastUsedAt = credential.LastUsedAt,
        };
        if (await db.TotpCredentials.AnyAsync(c => c.Id == entity.Id, ct))
            return entity.Id;

        db.TotpCredentials.Add(entity);
        CredentialAudit.StageAuthenticatorAdded(db, entity.SubjectId, entity.Id);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsPrimaryKeyViolationOf<TotpCredentialEntity>())
        {
            // The same setup, completed twice at once.
        }

        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TotpCredentialSummary>> ListAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.TotpCredentials.AsNoTracking()
            .Where(c => c.SubjectId == subjectId)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new TotpCredentialSummary(c.Id, c.Label, c.CreatedAt, c.LastUsedAt))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<TotpCredentialSecret>> ListSecretsAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var credentials = await db.TotpCredentials.AsNoTracking()
            .Where(c => c.SubjectId == subjectId)
            .ToListAsync(ct);
        return credentials.Select(c => new TotpCredentialSecret(c.Id, c.SecretKey, c.LastUsedStep)).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TryConsumeStepAsync(Guid credentialId, long step, DateTime now, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var consumed = await db.TotpCredentials
            .Where(c => c.Id == credentialId && (c.LastUsedStep == null || c.LastUsedStep < step))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(c => c.LastUsedStep, step)
                .SetProperty(c => c.LastUsedAt, now), ct);
        return consumed == 1;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Holds the subject's row <c>FOR UPDATE</c>, so a sign-in or a device trusted on the strength of the
    /// authenticator is either stored before the devices are removed, or finds the authenticator gone.
    /// Set-based deletes: loading the credential would decrypt secret_key and throw, leaving an undecryptable
    /// credential undeletable, the case where removal matters most, since re-enrolling is the recovery.
    /// </remarks>
    public virtual async Task<int?> RemoveAsync(Guid credentialId, Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.ExecuteInTransactionJudgedByCommitAsync<int?>(
            async token =>
            {
                await db.LockSubjectRowAsync(subjectId, token);
                var removed = await db.TotpCredentials
                    .Where(c => c.Id == credentialId && c.SubjectId == subjectId)
                    .ExecuteDeleteAsync(token);
                if (removed == 0)
                    return null;

                CredentialAudit.StageAuthenticatorRemoved(db, subjectId, credentialId);
                await db.SaveChangesAsync(token);
                return await db.TrustedDevices
                    .Where(d => d.SubjectId == subjectId)
                    .ExecuteDeleteAsync(token);
            },
            standsWithoutCheck: untrusted => untrusted is null,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await db.TotpCredentials.CountAsync(c => c.SubjectId == subjectId, ct);
    }
}
