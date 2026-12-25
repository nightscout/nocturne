using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Audits a write made with <c>ExecuteUpdate</c> or <c>ExecuteDelete</c>, which
/// <see cref="MutationAuditInterceptor"/> does not see. Such a write keeps a check in the statement that writes, which
/// a tracked save cannot do.
/// </summary>
internal static class AuditedStatementExtensions
{
    /// <summary>
    /// Records the change <paramref name="applied"/> holds, which a statement of the same transaction has made, as a
    /// save of it would be recorded, and stops tracking the entity, so no save makes the change again.
    /// </summary>
    public static async Task AuditAppliedAsync(
        this NocturneDbContext context, EntityEntry applied, CancellationToken ct)
    {
        var row = MutationAuditInterceptor.RowOf(context, applied, entityIds: null, context.NowAtStoredPrecision());
        applied.State = EntityState.Detached;
        if (row is null)
            return;

        context.Set<MutationAuditLogEntity>().Add(row);
        await context.SaveChangesAsync(ct);
    }
}
