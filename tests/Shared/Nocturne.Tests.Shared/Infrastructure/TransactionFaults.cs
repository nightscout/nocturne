using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.Infrastructure.Data;

namespace Nocturne.Tests.Shared.Infrastructure;

/// <summary>Where <see cref="FirstTransactionFault"/> fails a write.</summary>
public enum TransactionFault
{
    SaveChanges,
    BeforeCommit,

    /// <summary>The commit lands but reports failure: a lost commit acknowledgement.</summary>
    AfterCommit,
}

/// <summary>The failure <see cref="RetryOnTransientFault"/> retries.</summary>
public sealed class TransientFault : Exception;

/// <summary>An execution strategy that retries <see cref="TransientFault"/>, as Npgsql's retries a dropped connection.</summary>
public sealed class RetryOnTransientFault(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.FromMilliseconds(1))
{
    protected override bool ShouldRetryOn(Exception exception) => exception is TransientFault;
}

/// <summary>
/// Fails one save or commit of the kind <paramref name="fault"/> names, then lets every later one through. The
/// first <paramref name="passing"/> events of that kind go through and the next one fails; events of the other
/// kinds are not counted, so a commit fault ignores saves. For an <see cref="TransactionFault.AfterCommit"/>
/// fault, <paramref name="beforeFault"/> runs between the commit and the thrown fault: a writer that lands before
/// the lost commit is verified.
/// </summary>
public sealed class FirstTransactionFault(TransactionFault fault, Func<Task>? beforeFault = null, int passing = 0)
    : IDbTransactionInterceptor, ISaveChangesInterceptor
{
    private int _remaining = 1 + passing;

    /// <summary>Whether the fault has been thrown.</summary>
    public bool Fired => Volatile.Read(ref _remaining) <= 0;

    private bool Fire(TransactionFault at) => at == fault && Interlocked.Decrement(ref _remaining) == 0;

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        Fire(TransactionFault.SaveChanges) ? throw new TransientFault() : ValueTask.FromResult(result);

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) =>
        Fire(TransactionFault.BeforeCommit) ? throw new TransientFault() : ValueTask.FromResult(result);

    public async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!Fire(TransactionFault.AfterCommit))
            return;
        if (beforeFault is not null)
            await beforeFault();
        throw new TransientFault();
    }
}

/// <summary>The isolation level each transaction was started with, in order.</summary>
public sealed class RecordedIsolationLevels : DbTransactionInterceptor
{
    public List<IsolationLevel> Started { get; } = [];

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        Started.Add(eventData.IsolationLevel);
        return base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
    }
}

public static class TransactionFaultOptions
{
    /// <summary>Lets one commit land and then throws <see cref="IOException"/>, which no strategy retries.</summary>
    public static FirstTransactionFault LandedCommitThrows() =>
        new(TransactionFault.AfterCommit, () => throw new IOException("The connection was lost after the commit."));

    /// <summary>
    /// SQLite options on <paramref name="connection"/> whose execution strategy retries
    /// <paramref name="fault"/>, fired once across every context built from them, with
    /// <paramref name="others"/> after it.
    /// </summary>
    public static DbContextOptions<NocturneDbContext> RetryingSqlite(
        DbConnection connection, FirstTransactionFault fault, params IInterceptor[] others) =>
        new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite(connection, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors([fault, .. others])
            .Options;
}
