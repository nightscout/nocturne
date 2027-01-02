using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Settles a record that two writes under way both looked for, did not find and insert: the unique index refuses the
/// second, which read before the first committed.
/// </summary>
internal static class OverlappingInsert
{
    /// <summary>
    /// Runs <paramref name="write"/> a second time when a unique index refused it: it finds the row of the other write now,
    /// so a record sent twice at once is stored once and both sends are answered. One refused for another reason is refused
    /// again. <paramref name="write"/> opens its own context, since the refusal ends the transaction. A write that failed
    /// after its commit (<see cref="CommittedWrite"/>) is not run again.
    /// </summary>
    internal static async Task<T> AgainAsync<T>(Func<Task<T>> write)
    {
        try
        {
            return await write();
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation() && !CommittedWrite.TryGet<object>(ex, out _))
        {
            return await write();
        }
    }
}
