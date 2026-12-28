using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one order in which a transaction takes the locks it holds to its commit, first to last, so no two
/// transactions can each hold what the other waits for. Within a rank the keys ascend.
/// <see cref="LockOrder"/> checks it, and <see cref="MembershipLock"/> says why each write takes what it does.
/// </summary>
internal enum LockRank
{
    /// <summary>
    /// The consents of one subject to one client (<see cref="ConsentLock"/>). It comes first, so a consent that
    /// waits for another of the same subject and client holds nothing else.
    /// </summary>
    Consent,

    /// <summary>
    /// A subject's row, shared or exclusive (<see cref="TenantOwnerLock"/>), by subject id. A shared hold
    /// is never raised to an exclusive one: two transactions that both share the row would each wait for the other.
    /// </summary>
    SubjectRow,

    /// <summary>A tenant's setup (<see cref="SetupOwnerClaim"/>), by tenant id.</summary>
    Setup,

    /// <summary>A site's owners (<see cref="TenantOwnerLock"/>), by tenant id.</summary>
    Owners,

    /// <summary>A team's managers (<see cref="TeamManagerLock"/>), by team id.</summary>
    TeamManager,

    /// <summary>The instance's platform admins (<see cref="PlatformAdminFilter"/>).</summary>
    PlatformAdmin,

    /// <summary>A site's team access (<see cref="TeamAccessLock"/>), by tenant id.</summary>
    TeamAccess,

    /// <summary>A membership (<see cref="MembershipLock"/>), by the int its tenant and subject fold to.</summary>
    Membership,

    /// <summary>
    /// The configured-provider sync (<see cref="OidcConfigSyncLock"/>). It comes last, since the sync takes
    /// no other lock and a provisioned owner's store takes it after the locks of every subject that existed before.
    /// </summary>
    ProviderSync,

    /// <summary>
    /// The owners' notices about a team's staff (<see cref="TeamStaffNoticeLock"/>). It has no place in the
    /// order: a transaction that takes it takes no other lock here.
    /// </summary>
    StaffNotice,
}

/// <summary>One lock a transaction asks for.</summary>
/// <param name="Rank">Its place in the order.</param>
/// <param name="Key">What orders it within its rank.</param>
/// <param name="First">The tenant or subject it is on, if any.</param>
/// <param name="Second">The other id it is on, for a lock on two.</param>
/// <param name="Exclusive">Whether it is a row's <c>FOR UPDATE</c>, not its <c>FOR KEY SHARE</c>.</param>
internal readonly record struct RankedLock(
    LockRank Rank, IComparable Key, Guid First = default, Guid Second = default, bool Exclusive = false)
{
    internal static RankedLock On(LockRank rank, Guid id, bool exclusive = false) => new(rank, id, id, Exclusive: exclusive);
}

/// <summary>
/// Checks each ranked lock against the ones its transaction already holds (<see cref="LockRank"/>), before it
/// waits for it, on every provider, so a test with no PostgreSQL finds a wrong order too.
/// </summary>
/// <remarks>
/// <para>
/// A lock out of order throws. A context whose options say so (<see cref="LogLocksOutOfOrder"/>) logs it once for each
/// call site and takes the lock: a wrong order deadlocks only when two writes meet, and refusing the write
/// would fail it every time.
/// </para>
/// <para>
/// The note belongs to the transaction, not the context, so every writer on a unit shares it and a retry starts
/// with none. The in-memory provider has no transaction, and the outermost
/// <see cref="RetryingTransactionExtensions.ExecuteInTransactionAsync{T}"/> stands in for it; a lock taken outside one is
/// not checked there. A lock taken after a savepoint goes when the savepoint is rolled back while its note stays:
/// no code takes one of these after a savepoint.
/// </para>
/// <para>
/// It does not see a row lock taken by plain SQL or through a foreign key, an advisory lock with no
/// <see cref="LockRank"/>, or a wait on another connection.
/// </para>
/// </remarks>
internal static class LockOrder
{
    private static readonly ConditionalWeakTable<object, LockNote> Notes = new();
    private static readonly ConcurrentDictionary<(string File, int Line, bool CheckFailed), byte> Logged = new();

    /// <summary>Takes <paramref name="wanted"/> through <paramref name="take"/>, once its place in the order is checked.</summary>
    /// <exception cref="InvalidOperationException">The lock is out of order, on a context that does not only log it.</exception>
    internal static async Task TakeInOrderAsync(
        this DbContext db, RankedLock wanted, Func<Task> take, string file, int line)
    {
        if (NoteOf(db) is not { } note)
        {
            await take();
            return;
        }

        var logger = db.GetService<IDbContextOptions>().FindExtension<LockOrderLogging>()?.Logger;
        var site = $"{Path.GetFileName(file)}:{line}";

        Check(() =>
        {
            if (note.Refusal(wanted) is not { } refusal)
                return;
            if (logger is null)
                throw new InvalidOperationException($"{refusal}, at {site}. {nameof(LockRank)} gives the order.");
            if (Logged.TryAdd((file, line, false), 0))
                logger.LogError("Lock out of order at {CallSite}: {Refusal}", site, refusal);
        });
        await take();
        Check(() => note.Took(wanted));

        void Check(Action step)
        {
            try
            {
                step();
            }
            catch (Exception ex) when (logger is not null)
            {
                if (Logged.TryAdd((file, line, true), 0))
                    logger.LogError(ex, "The lock order could not be checked at {CallSite}", site);
            }
        }
    }

    /// <summary>
    /// Says that the open transaction inserts the tenant or subject <paramref name="id"/>, an id no committed row has
    /// had. No other transaction can know it to hold or wait for a lock on it, so one is neither checked nor counted.
    /// A row deleted and inserted again under its old id is not marked: others know that id. Does nothing outside a
    /// transaction.
    /// </summary>
    internal static void NoteInserted(this DbContext db, Guid id) => NoteOf(db)?.Inserted(id);

    /// <summary>Runs <paramref name="work"/> with <paramref name="db"/> standing in for the transaction its provider does not have.</summary>
    internal static async Task<T> WithoutTransactionAsync<T>(DbContext db, Func<Task<T>> work)
    {
        if (!Notes.TryAdd(db, new LockNote()))
            return await work();

        try
        {
            return await work();
        }
        finally
        {
            Notes.Remove(db);
        }
    }

    /// <summary>
    /// Makes the contexts these options build log a lock out of order to <paramref name="logger"/> and take it,
    /// instead of throwing.
    /// </summary>
    internal static DbContextOptionsBuilder LogLocksOutOfOrder(this DbContextOptionsBuilder options, ILogger logger)
    {
        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(new LockOrderLogging(logger));
        return options;
    }

    private static LockNote? NoteOf(DbContext db) =>
        db.Database.CurrentTransaction is { } transaction ? Notes.GetOrCreateValue(transaction)
        : Notes.TryGetValue(db, out var standIn) ? standIn
        : null;
}

/// <summary>The ranked locks one transaction holds, and the rows it inserted.</summary>
internal sealed class LockNote
{
    private readonly Dictionary<(LockRank Rank, IComparable Key), bool> _held = [];
    private readonly HashSet<Guid> _inserted = [];
    private RankedLock? _last;

    public void Inserted(Guid id) => _inserted.Add(id);

    /// <summary>Why the transaction may not ask for <paramref name="wanted"/> now; null when it may.</summary>
    public string? Refusal(RankedLock wanted)
    {
        if (IsOnInserted(wanted))
            return null;
        if (_held.TryGetValue((wanted.Rank, wanted.Key), out var exclusive))
        {
            return wanted.Exclusive && !exclusive
                ? $"The {wanted.Rank} lock was asked for exclusively while it is held shared"
                : null;
        }

        if (_last is not { } last)
            return null;
        if (wanted.Rank == LockRank.StaffNotice || last.Rank == LockRank.StaffNotice || wanted.Rank < last.Rank)
            return $"The {wanted.Rank} lock was asked for while the {last.Rank} lock is held";
        return wanted.Rank == last.Rank && wanted.Key.CompareTo(last.Key) < 0
            ? $"A {wanted.Rank} lock was asked for while one with a higher key is held"
            : null;
    }

    public void Took(RankedLock taken)
    {
        if (IsOnInserted(taken))
            return;

        var held = (taken.Rank, taken.Key);
        _held[held] = taken.Exclusive || _held.GetValueOrDefault(held);
        if (_last is not { } last
            || taken.Rank > last.Rank
            || (taken.Rank == last.Rank && taken.Key.CompareTo(last.Key) > 0))
            _last = taken;
    }

    private bool IsOnInserted(RankedLock wanted) => _inserted.Contains(wanted.First) || _inserted.Contains(wanted.Second);
}

/// <summary>Carries where a context logs a lock out of order (<see cref="LockOrder.LogLocksOutOfOrder"/>).</summary>
internal sealed class LockOrderLogging(ILogger logger) : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public ILogger Logger { get; } = logger;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) { }

    public void Validate(IDbContextOptions options) { }

    /// <summary>The logger is read from the context's options, so every logger shares one internal service provider.</summary>
    private sealed class ExtensionInfo(IDbContextOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        /// <summary>EF keeps a provider of its own for options with this extension, so its debug information says so.</summary>
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) =>
            debugInfo[$"Nocturne:{nameof(LockOrder.LogLocksOutOfOrder)}"] = "1";
    }
}
