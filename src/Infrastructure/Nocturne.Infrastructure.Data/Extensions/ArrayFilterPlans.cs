using Microsoft.EntityFrameworkCore;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Has PostgreSQL plan each statement left in the caller's transaction for the values it is given.
/// A transaction that filters by an id list as long as the data it acts on (a source's readings, a
/// chunk of them, the duplicate groups they lead) calls <see cref="PlanForEachArrayAsync"/> once,
/// before its first such statement, with the length of its longest list. A long read with no transaction
/// goes through <see cref="ReadPlannedForAsync"/>, a duplicate lookup through <see cref="LookUpPlannedForAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// The runtime pool auto-prepares (<see cref="Configuration.PostgreSqlConfiguration.MaxAutoPrepare"/>):
/// a statement run five times on a connection is prepared, and from the sixth prepared run PostgreSQL may
/// keep one generic plan for every value. A generic plan sees an array as a parameter. It cannot hash it
/// for <c>= ANY</c> (PostgreSQL hashes only an array it was given as a value), so a filter searches the
/// whole array for every row it tests, and it estimates an <c>unnest</c> of it at ten rows, so a join to
/// it can rescan the array for every row. Where the planner has no statistics for the tables, which
/// gives a scan of the tenant as its cheapest plan, both shapes run tens to hundreds of times longer than when
/// planned for their array, and a lock that joins its array can pass the statement timeout.
/// </para>
/// <para>
/// The setting is <c>SET LOCAL</c>, so it ends with the transaction and the connection goes back to
/// the pool as it came. Statements outside such a transaction keep their generic plans, whose
/// planning auto-prepare is there to save.
/// </para>
/// <para>
/// A statement that selects whole rows by the ids a costly inner read finds takes them as
/// <c>id = ANY(ARRAY(SELECT ...))</c>, not <c>id IN (SELECT ...)</c>. PostgreSQL makes the second a join, and with no
/// statistics it can run the whole inner read again for every row of the tenant. It runs the first once in any plan.
/// </para>
/// </remarks>
public static class ArrayFilterPlans
{
    /// <summary>
    /// The shortest list worth a plan of its own. PostgreSQL hashes an <c>= ANY</c> array from nine
    /// elements; a shorter one is searched end to end in any plan, and an <c>unnest</c> of it is
    /// near the ten rows a generic plan estimates.
    /// </summary>
    internal const int HashedArrayLength = 9;

    /// <summary>
    /// The shortest list a duplicate lookup (<see cref="LookUpPlannedForAsync"/>) is planned for. Every page of
    /// v1 and v3 records runs one, and on tables with statistics its generic plan searches the same index, so
    /// there the transaction is pure cost: the planning, from about 0.3 ms at 100 ids, and two round trips when
    /// the lookup is one statement. With more, the one connection open saves what the transaction adds.
    /// Without statistics a list of 100 takes about twice as long generic-planned, and the gap grows with the
    /// list; below it the gain is a few milliseconds.
    /// </summary>
    internal const int PlannedLookupLength = 100;

    /// <summary>
    /// Plans the rest of the transaction for its values when <paramref name="longestList"/> is at
    /// least <see cref="HashedArrayLength"/>. A provider other than PostgreSQL prepares nothing, so
    /// there it does nothing.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on a PostgreSQL context.</exception>
    public static Task PlanForEachArrayAsync(this NocturneDbContext ctx, int longestList, CancellationToken ct)
    {
        if (longestList < HashedArrayLength || !ctx.Database.IsNpgsql())
            return Task.CompletedTask;
        if (ctx.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A plan setting for a transaction needs one open; none is.");

        return ctx.Database.ExecuteSqlRawAsync("SET LOCAL plan_cache_mode = force_custom_plan", ct);
    }

    /// <summary>
    /// <paramref name="read"/>, in a transaction planned for its values when <paramref name="longestList"/> is
    /// at least <see cref="HashedArrayLength"/>, and else outside one.
    /// </summary>
    public static async Task<T> ReadPlannedForAsync<T>(
        this NocturneDbContext ctx, int longestList, Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (longestList < HashedArrayLength)
            return await read(ct);

        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            await ctx.PlanForEachArrayAsync(longestList, token);
            return await read(token);
        }, ct: ct);
    }

    /// <summary>
    /// <paramref name="read"/>, a lookup by an id list, in a transaction of its own planned for its values when
    /// <paramref name="longestList"/> is at least <see cref="PlannedLookupLength"/>. A transaction already open
    /// keeps the plan setting its owner chose: a <c>SET LOCAL</c> here would outlast the lookup and apply to
    /// every later statement in it.
    /// </summary>
    public static Task<T> LookUpPlannedForAsync<T>(
        this NocturneDbContext ctx, int longestList, Func<CancellationToken, Task<T>> read, CancellationToken ct) =>
        longestList < PlannedLookupLength || !ctx.Database.IsNpgsql() || ctx.Database.CurrentTransaction is not null
            ? read(ct)
            : ctx.ReadPlannedForAsync(longestList, read, ct);
}
