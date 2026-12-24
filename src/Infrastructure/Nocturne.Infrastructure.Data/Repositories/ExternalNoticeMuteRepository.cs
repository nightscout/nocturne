using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="ExternalNoticeMuteEntity"/> rows.</summary>
public class ExternalNoticeMuteRepository(INocturneDbContextFactory contexts) : IExternalNoticeMuteRepository
{
    /// <inheritdoc />
    public async Task<IReadOnlySet<(string SenderKind, string SenderId)>> GetMutedSendersAsync(
        Guid subjectId, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var rows = await db.ExternalNoticeMutes.AsNoTracking()
            .Where(m => m.SubjectId == subjectId)
            .Select(m => new { m.SenderKind, m.SenderId })
            .ToListAsync(cancellationToken);
        return rows.Select(m => (m.SenderKind, m.SenderId)).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetMembersWhoMutedAsync(
        string senderKind, string senderId, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var members = await db.ExternalNoticeMutes.AsNoTracking()
            .Where(m => m.SenderKind == senderKind && m.SenderId == senderId)
            .Select(m => m.SubjectId)
            .ToListAsync(cancellationToken);
        return members.ToHashSet();
    }

    /// <inheritdoc />
    public async Task SetMutedAsync(
        Guid subjectId, string senderKind, string senderId, bool muted, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var rows = await db.ExternalNoticeMutes
            .Where(m => m.SubjectId == subjectId && m.SenderKind == senderKind && m.SenderId == senderId)
            .ToListAsync(cancellationToken);

        if (!muted)
        {
            db.ExternalNoticeMutes.RemoveRange(rows);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        if (rows.Count > 0)
            return;

        db.ExternalNoticeMutes.Add(
            new ExternalNoticeMuteEntity { SubjectId = subjectId, SenderKind = senderKind, SenderId = senderId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent save muted the sender first.
        }
    }
}
