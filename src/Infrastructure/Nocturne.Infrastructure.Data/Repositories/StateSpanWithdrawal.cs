using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The delete of state spans whose source deleted what reported them.</summary>
public static class StateSpanWithdrawal
{
    /// <summary>
    /// Soft-deletes the live ones of <paramref name="spans"/> that no person edited, in the caller's transaction. Another
    /// source's copy of one stays and stands for it.
    /// </summary>
    /// <remarks>
    /// The rows are locked before the edited ones are left out: an edit that committed first is then seen, and one that did
    /// not waits and finds the row deleted. Their duplicate groups come first, the order a delete and an edit take them in.
    /// </remarks>
    /// <param name="db">The context of the transaction.</param>
    /// <param name="spans">Which spans, of one source.</param>
    /// <param name="auditedSince">Since when the audit log is complete, or null when it is never purged.</param>
    /// <param name="audit">Whom the delete is attributed to.</param>
    /// <param name="scope">What names the delete in the audit log.</param>
    /// <param name="reopened">Receives the spans the deleted ones had ended (<see cref="ReopenedSpans"/>).</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>The deleted spans, as they were.</returns>
    public static async Task<IReadOnlyList<StateSpanEntity>> DeleteUneditedAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> spans, DateTime? auditedSince, IAuditContext? audit, string scope,
        ISet<Guid> reopened, CancellationToken ct)
    {
        await DuplicateGroupPrimaries.LockGroupsOfAsync(
            db, RecordType.StateSpan, await spans.Select(s => s.Id).ToListAsync(ct), ct);
        await spans.ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, e => e.DeletedAt), ct);

        var unedited = await spans.AsNoTracking().WhereEdited(db, edited: false, auditedSince).ToListAsync(ct);
        Guid[] ids = [.. unedited.Select(s => s.Id)];
        if (ids.Length > 0)
            await db.AuditedSoftDeleteAsync(
                db.StateSpans.Where(s => ids.Contains(s.Id)), audit, scope, DuplicateDelete.PromoteSurvivor, reopened, ct: ct);
        return unedited;
    }

    /// <summary>The ids of the live ones of <paramref name="spans"/> that a person edited.</summary>
    /// <inheritdoc cref="DeleteUneditedAsync" path="/param"/>
    public static async Task<IReadOnlyList<Guid>> EditedAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> spans, DateTime? auditedSince, CancellationToken ct) =>
        await spans.WhereEdited(db, edited: true, auditedSince).Select(s => s.Id).ToListAsync(ct);
}
