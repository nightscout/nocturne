using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The tenant's <see cref="NotificationBellMuteEntity"/> rows.</summary>
public class NotificationBellMuteRepository(INocturneDbContextFactory contexts) : INotificationBellMuteRepository
{
    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetMutedTypesAsync(Guid subjectId, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var types = await db.NotificationBellMutes.AsNoTracking()
            .Where(m => m.SubjectId == subjectId)
            .Select(m => m.NotificationType)
            .ToListAsync(cancellationToken);
        return types.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task SetMutedAsync(Guid subjectId, string type, bool muted, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateAsync(cancellationToken);
        var rows = await db.NotificationBellMutes
            .Where(m => m.SubjectId == subjectId && m.NotificationType == type)
            .ToListAsync(cancellationToken);

        if (!muted)
        {
            db.NotificationBellMutes.RemoveRange(rows);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        if (rows.Count > 0)
            return;

        db.NotificationBellMutes.Add(new NotificationBellMuteEntity { SubjectId = subjectId, NotificationType = type });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent save turned the type off first.
        }
    }
}
