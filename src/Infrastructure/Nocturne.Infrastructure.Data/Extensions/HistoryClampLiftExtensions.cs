using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Runs a write with the member 24-hour history clamp (<c>app.history_clamped</c>) lifted. The
/// clamp limits what a member reads, not what they may record, but PostgreSQL checks the rows an
/// <c>INSERT … RETURNING</c> or an <c>UPDATE … WHERE</c> writes against the table's SELECT policies,
/// the restrictive <c>share_category_read</c> among them. Without the lift a clamped member recording
/// last month's lab result, or completing a tracker two days back, is refused with 42501.
/// </summary>
/// <remarks>
/// The lift is <c>set_config</c> local to the write's transaction, opened when none is. In a
/// transaction already open, the setting it found is put back once the write returns, so a statement
/// the transaction runs afterwards reads as it did before the lift, and a lift made inside another
/// leaves the outer one lifted.
/// A lifted statement filters and returns rows as an unclamped reader would, so a write lifted here
/// inserts, or targets rows the clamp already shows its caller, and reads back only the rows it
/// wrote. There are two exceptions. A write may reach rows the clamp hides when it returns only a
/// count, or only what the caller may have: the write's effect must not depend on which rows the
/// caller could read. A read may return hidden rows when they feed only an internal decision and
/// never reach the caller: the answer is the decision's outcome, not the rows. One lifted read answers a
/// hidden row: a retried clear of a window the caller names by id answers as the first clear did.
/// <para>
/// A keyed upsert lifts the read that matches a record by a key a unique index holds over the whole
/// tenant, and the save that overwrites the match. Without it a clamped writer re-sending a record
/// stored before the window finds no row, inserts, and fails the index with 23505. The answer is
/// built from what the writer sent and the id of the row it reached, so a field only the stored row
/// holds is not answered or broadcast for a row the clamp hides. The client ids a re-sent treatment keeps
/// (<c>TreatmentClientId.KeepStored</c>) are broadcast all the same: write-back would otherwise take them off
/// the upstream copy, and no clamped credential receives the broadcast.
/// </para>
/// <para>
/// A user's delete or restore of a record the clamp shows its caller reaches every copy in the
/// record's duplicate group, so the copies the clamp hides are read and written by id. The ids come
/// from the links of the record the caller named, which it could read. What either gives back or
/// broadcasts is only what the caller's clamped context reads, but for the v1 and v3 treatment events of
/// <c>ServedRowChanges</c>: they hold the copy served now though the clamp hides it, since a client told only
/// of the delete would drop a dose that still counts, and no clamped credential receives them. Each hidden copy written gets the
/// audit row a shown one gets, in <c>mutation_audit_log</c>, which is read under its own permission
/// and not clamped.
/// </para>
/// The members are listed, each with its reason, in <c>HistoryClampLiftAllowlistTests</c>.
/// <para>
/// The transaction it opens is retried with no <c>verifySucceeded</c>: a commit that reported failure
/// but landed is replayed, and its client-generated keys then fail with 23505 rather than writing
/// twice, as an unlifted save retried by the execution strategy does. A check of the landed rows
/// would run clamped and miss the backdated rows it looks for. A judged transaction the write opens
/// would join that one and go unjudged, so a write whose answer a replay would change opens its
/// transaction first, with
/// <see cref="RetryingTransactionExtensions.ExecuteInTransactionJudgedByCommitAsync{T}"/>, and lifts
/// inside it. That judgement asks whether the transaction committed, and reads no row the clamp hides.
/// </para>
/// </remarks>
internal static class HistoryClampLiftExtensions
{
    private const string HistoryClampedSetting = "app.history_clamped";
    private const string Lifted = "false";

    /// <remarks>
    /// Put back when a transaction finds the setting unset. <see cref="Interceptors.TenantConnectionInterceptor"/>
    /// writes it on every connection it opens, so only a connection opened around it finds none, and a lift runs
    /// only for a clamped context.
    /// </remarks>
    private const string Clamped = "true";

    public static async Task<T> WriteWithHistoryClampLiftedAsync<T>(
        this NocturneDbContext ctx, Func<CancellationToken, Task<T>> write, CancellationToken ct)
    {
        if (!ctx.HistoryClamped || !ctx.Database.IsNpgsql())
            return await write(ct);

        if (ctx.Database.CurrentTransaction is null)
        {
            return await ctx.ExecuteInTransactionAsync(
                async token =>
                {
                    await SetHistoryClampedAsync(ctx, Lifted, token);
                    return await write(token);
                },
                ct: ct);
        }

        var found = await ctx.Database
            .SqlQueryRaw<string?>("SELECT current_setting({0}, true) AS \"Value\"", HistoryClampedSetting)
            .SingleAsync(ct) ?? Clamped;
        try
        {
            await SetHistoryClampedAsync(ctx, Lifted, ct);
            return await write(ct);
        }
        finally
        {
            await RestoreAsync(ctx, found);
        }
    }

    /// <remarks>
    /// Runs after a failed write too: EF rolls a failed save back to its savepoint, and the
    /// transaction then goes on reading.
    /// </remarks>
    private static async Task RestoreAsync(NocturneDbContext ctx, string found)
    {
        try
        {
            await SetHistoryClampedAsync(ctx, found, CancellationToken.None);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
        {
            // The aborted transaction can only roll back, which discards the local setting.
        }
    }

    private static Task SetHistoryClampedAsync(NocturneDbContext ctx, string value, CancellationToken ct) =>
        ctx.Database.ExecuteSqlRawAsync("SELECT set_config({0}, {1}, true)", [HistoryClampedSetting, value], ct);
}
