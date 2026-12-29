using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// How a schema change waits for a table lock: each attempt gives up after <see cref="Timeout"/>
/// (<c>lock_timeout</c>), and the work is tried <see cref="Attempts"/> times, the wait between two
/// attempts doubling from <see cref="FirstDelay"/>.
/// </summary>
/// <remarks>
/// A lock request that waits queues every later request for that table behind it, the reads of the
/// version still serving included. With no timeout, one long transaction (a backup, a report) holding
/// a table stalls that version's uploads for as long as it runs.
/// </remarks>
public sealed record LockRetry(TimeSpan Timeout, int Attempts, TimeSpan FirstDelay)
{
    /// <summary>For schema changes made while a version may be serving.</summary>
    public static LockRetry BesideServing { get; } = new(TimeSpan.FromSeconds(5), 5, TimeSpan.FromSeconds(5));

    /// <summary><c>SET LOCAL</c> of the timeout, for the first statement of a transaction.</summary>
    internal string SetLocalSql => $"SET LOCAL lock_timeout = '{(long)Timeout.TotalMilliseconds}ms'";

    /// <summary>
    /// Runs <paramref name="work"/> until it does not fail on a table lock (<see cref="IsLockFailure"/>), at most
    /// <see cref="Attempts"/> times. Any other failure is thrown at once.
    /// </summary>
    /// <param name="work">The work to run, given <paramref name="ct"/>.</param>
    /// <param name="what">The work, as the subject of the log and error messages.</param>
    /// <param name="logger">Receives a warning for each attempt that failed on a lock and is tried again.</param>
    /// <param name="ct">Stops the work and the wait before the next attempt.</param>
    /// <exception cref="InvalidOperationException">The last attempt failed on a lock.</exception>
    internal async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> work, string what, ILogger logger, CancellationToken ct)
    {
        var delay = FirstDelay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await work(ct);
            }
            catch (Exception ex) when (IsLockFailure(ex))
            {
                if (attempt >= Attempts)
                {
                    throw new InvalidOperationException(
                        $"{what} could not take a table lock in {Attempts} attempts of {Timeout.TotalSeconds:0.#}s each: " +
                        "another session held it, such as a long transaction, a backup or another `migrate` run, which " +
                        "pg_stat_activity shows. Once it has ended, run `migrate` or start the instance again.",
                        ex);
                }

                logger.LogWarning(
                    "{What} could not take a table lock: it waited {Timeout}s, or PostgreSQL ended a deadlock (attempt {Attempt} of {Attempts}); trying again in {Delay}s.",
                    what, Timeout.TotalSeconds, attempt, Attempts, delay.TotalSeconds);
                await Task.Delay(delay, ct);
                delay *= 2;
            }
        }
    }

    /// <summary>
    /// True when <paramref name="ex"/>, or an exception it wraps, is PostgreSQL's lock timeout or a deadlock it
    /// ended: a migration locks several tables in one transaction, and a version still serving may write them in
    /// another order. Either rolls the transaction back whole.
    /// </summary>
    internal static bool IsLockFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.DeadlockDetected })
                return true;
        }

        return false;
    }
}

/// <summary>
/// Sets <see cref="LockRetry.Timeout"/> at the start of every transaction the context begins. Only
/// inside transactions: a <c>CREATE INDEX CONCURRENTLY</c> runs outside one and waits for older
/// transactions on purpose (<c>ConcurrentIndexBuilder</c>).
/// </summary>
internal sealed class LockTimeoutTransactionInterceptor(LockRetry retry) : DbTransactionInterceptor
{
    public override DbTransaction TransactionStarted(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        using var command = connection.CreateCommand();
        command.Transaction = result;
        command.CommandText = retry.SetLocalSql;
        command.ExecuteNonQuery();
        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = result;
        command.CommandText = retry.SetLocalSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return result;
    }
}
