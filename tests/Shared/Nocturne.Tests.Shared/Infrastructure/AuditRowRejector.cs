using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>Refuses every save that holds a new <c>auth_audit_log</c> row, before it reaches the database.</summary>
public sealed class AuditRowRejector : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context!.ChangeTracker.Entries<AuthAuditLogEntity>()
            .Any(e => e.State == EntityState.Added))
        {
            throw new DbUpdateException("Audit storage is unavailable.");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
