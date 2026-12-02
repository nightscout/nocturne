using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary><see cref="IRemoteAccountRepository"/>, one platform context per call.</summary>
public sealed class RemoteAccountRepository(INocturneDbContextFactory contexts) : IRemoteAccountRepository
{
    public async Task<Guid?> FindAsync(Guid peerId, Guid remoteSubjectId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        return await FindAsync(db, peerId, remoteSubjectId, ct);
    }

    public async Task<Guid> FindOrCreateAsync(Guid peerId, Guid remoteSubjectId, string name, CancellationToken ct)
    {
        var stored = name.Trim();
        if (stored.Length is 0 or > RemoteAccount.MaxNameLength)
            throw new ArgumentException("A remote account needs a name of 1 to 255 characters.", nameof(name));

        await using (var db = await contexts.CreatePlatformAsync(ct))
        {
            if (await FindAsync(db, peerId, remoteSubjectId, ct) is { } existing)
                return existing;

            var subject = SubjectEntity.NewRemote(Guid.CreateVersion7(), stored);
            subject.RemoteAccount = new RemoteAccountEntity
            {
                SubjectId = subject.Id,
                PeerId = peerId,
                RemoteSubjectId = remoteSubjectId,
            };
            db.Subjects.Add(subject);
            try
            {
                await db.SaveChangesAsync(ct);
                return subject.Id;
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Another writer made the account between the read and the save.
            }
        }

        await using var reread = await contexts.CreatePlatformAsync(ct);
        if (await FindAsync(reread, peerId, remoteSubjectId, ct) is { } made)
            return made;
        var heldBy = await reread.RemoteAccounts.AsNoTracking()
            .Where(a => a.PeerId == peerId && a.RemoteSubjectId == remoteSubjectId)
            .Select(a => (Guid?)a.SubjectId)
            .FirstOrDefaultAsync(ct);
        throw heldBy is { } subjectId
            ? new RemoteAccountConflictException(peerId, remoteSubjectId, subjectId)
            : new InvalidOperationException(
                $"The account of {remoteSubjectId} of peer {peerId} was refused as a duplicate and then not found.");
    }

    public async Task<IReadOnlyDictionary<Guid, RemoteAccount>> GetHomesAsync(
        IReadOnlyCollection<Guid> subjectIds, CancellationToken ct)
    {
        if (subjectIds.Count == 0)
            return new Dictionary<Guid, RemoteAccount>();

        await using var db = await contexts.CreatePlatformAsync(ct);
        var homes = await Homes(db)
            .Where(a => subjectIds.Contains(a.SubjectId))
            .Select(a => new { a.SubjectId, a.PeerId, a.Peer!.Address, a.RemoteSubjectId })
            .ToListAsync(ct);
        return homes.ToDictionary(a => a.SubjectId, a => new RemoteAccount(a.PeerId, a.Address, a.RemoteSubjectId));
    }

    /// <summary>
    /// The rows that belong to a remote account: <see cref="SubjectEntity.Kind"/> decides that, so a
    /// row joined to any other account names no one.
    /// </summary>
    private static IQueryable<RemoteAccountEntity> Homes(NocturneDbContext db) =>
        db.RemoteAccounts.AsNoTracking().Where(a => !AccountOfThisServer.Is(a.Subject!.Kind));

    private static async Task<Guid?> FindAsync(
        NocturneDbContext db, Guid peerId, Guid remoteSubjectId, CancellationToken ct)
    {
        return await Homes(db)
            .Where(a => a.PeerId == peerId && a.RemoteSubjectId == remoteSubjectId)
            .Select(a => (Guid?)a.SubjectId)
            .FirstOrDefaultAsync(ct);
    }
}
