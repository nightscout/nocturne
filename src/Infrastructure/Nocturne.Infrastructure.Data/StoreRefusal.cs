using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Nocturne.Infrastructure.Data;

/// <summary>
/// Tells a write PostgreSQL refuses for a value the client sent, which fails the same way however
/// often it is retried, from every other failure, and owns the one retry a refused batch gets
/// (<see cref="WriteEachRefusedAloneAsync{T, TResult}"/>).
/// </summary>
/// <remarks>
/// Refused: a string too long (22001), a number out of range (22003), a date or time out of range
/// or malformed (22007, 22008), and text the database encoding cannot hold (22021, 22P05). Every
/// other state, a missing required value (23502) or a malformed cast (22P02) among them, means a
/// Nocturne bug or a store fault, and must not be answered as the client's data. The reason is a
/// fixed sentence: PostgreSQL's own message can name tables and columns. A
/// <see cref="HistoryClampRefusalException"/>, which Nocturne raises itself, is refused the same way.
/// </remarks>
public static class StoreRefusal
{
    /// <returns>A reason fit to show the client for a refused write, otherwise <c>null</c>.</returns>
    public static string? ReasonFor(DbUpdateException ex) =>
        ex is HistoryClampRefusalException ? ex.Message : (ex.InnerException as PostgresException)?.SqlState switch
        {
            "22001" => "A text value is longer than Nocturne can store",
            "22003" => "A number is outside the range Nocturne can store",
            "22007" or "22008" => "A date or time is invalid or outside the range Nocturne can store",
            "22021" or "22P05" => "Text contains characters Nocturne cannot store",
            _ => null,
        };

    /// <summary>
    /// One write of <paramref name="records"/>, or, when <paramref name="reject"/> is given and the store
    /// refuses a value, one write per record, once: a lone record refused is passed to
    /// <paramref name="reject"/> and writes nothing. Not given, a refusal fails the write.
    /// </summary>
    /// <param name="records">The records to write.</param>
    /// <param name="write">Writes the records it is given.</param>
    /// <param name="reject">Receives a record the store refuses, with the refusal.</param>
    /// <param name="refuses">Which failures count as a refusal; every one with a <see cref="ReasonFor"/> when not given.</param>
    /// <returns>
    /// What each write that landed returned: one result for the whole batch, or one per record written
    /// alone. A failure that is not a refusal propagates, and the results before it are lost to the caller
    /// unless <paramref name="write"/> accounts for them itself.
    /// </returns>
    public static async Task<IReadOnlyList<TResult>> WriteEachRefusedAloneAsync<T, TResult>(
        IReadOnlyList<T> records,
        Func<IReadOnlyList<T>, Task<TResult>> write,
        Action<T, DbUpdateException>? reject,
        Func<DbUpdateException, bool>? refuses = null)
    {
        refuses ??= ex => ReasonFor(ex) is not null;
        if (reject is null)
            return [await write(records)];

        try
        {
            return [await write(records)];
        }
        catch (DbUpdateException ex) when (refuses(ex))
        {
            if (records.Count == 1)
            {
                reject(records[0], ex);
                return [];
            }
        }

        List<TResult> written = [];
        foreach (var record in records)
        {
            try
            {
                written.Add(await write([record]));
            }
            catch (DbUpdateException refused) when (refuses(refused))
            {
                reject(record, refused);
            }
        }

        return written;
    }

    /// <summary>
    /// Writes <paramref name="records"/> without those a <see cref="HistoryClampRefusalException"/> refuses, which are
    /// left out of the result, as a record the user deleted is. A write that stores nothing throws the refusal.
    /// </summary>
    public static async Task<IReadOnlyList<T>> LeaveOutClampRefusalsAsync<T>(
        IReadOnlyList<T> records, Func<IReadOnlyList<T>, Task<IReadOnlyList<T>>> write)
    {
        DbUpdateException? refused = null;
        var writes = await WriteEachRefusedAloneAsync(
            records, write, (_, refusal) => refused = refusal, refuses: ex => ex is HistoryClampRefusalException);
        List<T> written = [.. writes.SelectMany(w => w)];
        return written.Count == 0 && refused is not null ? throw refused : written;
    }

    /// <inheritdoc cref="WriteEachRefusedAloneAsync{T, TResult}"/>
    public static Task WriteEachRefusedAloneAsync<T>(
        IReadOnlyList<T> records, Func<IReadOnlyList<T>, Task> write, Action<T, DbUpdateException>? reject) =>
        WriteEachRefusedAloneAsync(
            records,
            async batch =>
            {
                await write(batch);
                return true;
            },
            reject);
}
