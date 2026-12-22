using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary>
/// <see cref="LockOrder"/> without PostgreSQL: a transaction that asks for a lock out of the order
/// <see cref="LockRank"/> gives is refused, whichever writer asks, and one that keeps the order is not.
/// </summary>
[Trait("Category", "Unit")]
public sealed class LockOrderTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly Guid Low = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid High = Guid.Parse("f0000000-0000-0000-0000-000000000001");
    private static readonly LockRank[] Ordered = [.. Enum.GetValues<LockRank>().Where(rank => rank != LockRank.StaffNotice)];

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqlite();

    public void Dispose() => _db.Dispose();

    private NocturneDbContext Context(bool inMemory = false) =>
        inMemory ? TestDbContextFactory.CreateInMemoryContext() : _db.CreateContext();

    private static Task TakeAsync(NocturneDbContext db, LockRank rank) => rank switch
    {
        LockRank.Consent => db.LockConsentKeyAsync("consent", Ct),
        LockRank.SubjectRow => db.LockSubjectRowSharedAsync(Low, Ct),
        LockRank.Setup => db.ClaimSetupAsync(Low, Low, Ct),
        LockRank.Owners => db.LockTenantOwnersAsync(Low, Ct),
        LockRank.TeamManager => db.LockTeamManagersAsync(Low, Ct),
        LockRank.PlatformAdmin => db.IsLastActivePlatformAdminAsync(Low, Ct),
        LockRank.TeamAccess => db.LockTeamAccessAsync(Low, Ct),
        LockRank.Membership => db.LockMembershipAsync(Low, Low, Ct),
        LockRank.ProviderSync => db.LockOidcConfigSyncAsync(Ct),
        LockRank.StaffNotice => db.LockTeamStaffNoticesAsync(Low, Low, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(rank), rank, "The rank has no lock here."),
    };

    private static async Task ShouldBeRefusedAsync(Func<Task> ask, LockRank wanted) =>
        (await ask.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*{wanted} lock was asked for*");

    public static TheoryData<string, string, bool> Neighbours()
    {
        var pairs = new TheoryData<string, string, bool>();
        foreach (var (first, second) in Ordered.Zip(Ordered.Skip(1)))
        {
            pairs.Add(first.ToString(), second.ToString(), false);
            pairs.Add(first.ToString(), second.ToString(), true);
        }

        return pairs;
    }

    [Theory]
    [MemberData(nameof(Neighbours))]
    public async Task A_lock_asked_for_after_the_one_that_follows_it_is_refused(string first, string second, bool inMemory)
    {
        await using var db = Context(inMemory);

        await db.ExecuteInTransactionAsync(async _ =>
        {
            await TakeAsync(db, Enum.Parse<LockRank>(second));
            await ShouldBeRefusedAsync(() => TakeAsync(db, Enum.Parse<LockRank>(first)), Enum.Parse<LockRank>(first));
        }, Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_lock_in_order_and_each_of_them_again_is_taken(bool inMemory)
    {
        await using var db = Context(inMemory);

        await db.ExecuteInTransactionAsync(async _ =>
        {
            foreach (var rank in Ordered.Concat(Ordered))
                await TakeAsync(db, rank);
        }, Ct);
    }

    [Fact]
    public async Task The_staff_notice_lock_is_refused_beside_any_other()
    {
        foreach (var rank in Ordered)
        {
            await using var db = Context();
            await db.ExecuteInTransactionAsync(async _ =>
            {
                await TakeAsync(db, rank);
                await ShouldBeRefusedAsync(() => TakeAsync(db, LockRank.StaffNotice), LockRank.StaffNotice);
            }, Ct);
            await db.ExecuteInTransactionAsync(async _ =>
            {
                await TakeAsync(db, LockRank.StaffNotice);
                await ShouldBeRefusedAsync(() => TakeAsync(db, rank), rank);
            }, Ct);
        }
    }

    [Fact]
    public async Task Within_a_rank_the_ids_ascend_across_calls()
    {
        await using var db = Context();

        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockTeamAccessAsync(Low, Ct);
            await db.LockTeamAccessAsync(High, Ct);
            await db.LockTeamAccessAsync(Low, Ct);
        }, Ct);
        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockTeamAccessAsync(High, Ct);
            await ShouldBeRefusedAsync(() => db.LockTeamAccessAsync(Low, Ct), LockRank.TeamAccess);
        }, Ct);
    }

    [Fact]
    public async Task Two_memberships_are_refused_against_their_keys_and_taken_whatever_order_one_call_gives_them_in()
    {
        await using var db = Context();
        var descending = new[] { (Low, Low), (Low, High) }
            .OrderByDescending(m => AdvisoryLockExtensions.LockKey(m.Item1, m.Item2)).ToList();
        var (later, earlier) = (descending[0], descending[1]);

        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockMembershipAsync(later.Item1, later.Item2, Ct);
            await ShouldBeRefusedAsync(() => db.LockMembershipAsync(earlier.Item1, earlier.Item2, Ct), LockRank.Membership);
        }, Ct);
        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockMembershipsAsync(descending, Ct);
            await db.LockMembershipAsync(later.Item1, later.Item2, Ct);
            await db.LockMembershipAsync(earlier.Item1, earlier.Item2, Ct);
        }, Ct);
    }

    [Fact]
    public async Task Several_memberships_in_one_call_are_taken_in_order_whatever_order_they_are_given_in()
    {
        await using var db = Context();
        var pairs = Enumerable.Range(0, 8).Select(_ => (Guid.NewGuid(), Guid.NewGuid())).ToList();

        await db.ExecuteInTransactionAsync(_ => db.LockMembershipsAsync(pairs, Ct), Ct);
        pairs.Reverse();
        await db.ExecuteInTransactionAsync(_ => db.LockMembershipsAsync(pairs, Ct), Ct);
    }

    [Fact]
    public async Task A_subject_row_held_shared_is_not_raised_to_exclusive()
    {
        await using var db = Context();

        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockSubjectRowSharedAsync(Low, Ct);
            await ShouldBeRefusedAsync(() => db.LockSubjectRowAsync(Low, Ct), LockRank.SubjectRow);
        }, Ct);
        await db.ExecuteInTransactionAsync(async _ =>
        {
            await db.LockSubjectRowAsync(Low, Ct);
            await db.LockSubjectRowSharedAsync(Low, Ct);
            await db.LockSubjectRowAsync(Low, Ct);
        }, Ct);
    }

    [Fact]
    public async Task Two_writers_on_one_unit_share_what_it_holds()
    {
        await using var unit = DbUnitOfWork.Own(Context());

        await unit.CommitAsync(async token =>
        {
            await TenantMembershipRepository.LockOwnerChangeAsync(unit, Low, High, token);
            var add = () => new TenantMembershipRepository(unit, AccountLinkRoutes.Off).AddMemberAsync(
                new NewTenantMember(Low, Low, []) { How = MembershipJoinHow.Direct, By = null }, token);
            await ShouldBeRefusedAsync(add, LockRank.SubjectRow);
        }, Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_transaction_on_the_context_holds_nothing(bool inMemory)
    {
        await using var db = Context(inMemory);

        await db.ExecuteInTransactionAsync(_ => TakeAsync(db, LockRank.Membership), Ct);
        await db.ExecuteInTransactionAsync(_ => TakeAsync(db, LockRank.Owners), Ct);
    }

    [Fact]
    public async Task A_retried_attempt_holds_nothing_of_the_one_before()
    {
        await using var db = new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(
            _db.Connection, new FirstTransactionFault(TransactionFault.BeforeCommit)));
        var attempts = 0;

        await db.ExecuteInTransactionAsync(
            _ => TakeAsync(db, ++attempts == 1 ? LockRank.Membership : LockRank.Owners), Ct);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task The_in_memory_provider_checks_nothing_outside_a_transaction()
    {
        await using var db = Context(inMemory: true);

        await TakeAsync(db, LockRank.Membership);
        await TakeAsync(db, LockRank.Owners);
    }

    [Fact]
    public async Task A_lock_on_a_row_the_transaction_inserts_is_neither_checked_nor_counted()
    {
        await using var unit = DbUnitOfWork.Own(Context());

        await unit.CommitAsync(async token =>
        {
            var db = unit.Context;
            var tenant = await new TenantRepository(unit).CreateAsync(new NewTenant("inserted", "Inserted"), token);
            var subject = await new SubjectRepository(unit, AccountLinkRoutes.Off, TimeProvider.System)
                .CreateAsync(new NewSubject("Inserted"), token);

            await db.LockMembershipAsync(tenant, High, token);
            await db.LockTenantOwnersAsync(tenant, token);
            await db.LockTenantOwnersAsync(Low, token);
            await db.LockSubjectRowSharedAsync(subject, token);

            await ShouldBeRefusedAsync(() => db.LockSubjectRowSharedAsync(Low, token), LockRank.SubjectRow);
        }, Ct);
    }

    [Fact]
    public async Task A_tenant_deleted_and_inserted_again_under_its_id_is_checked()
    {
        await using var unit = DbUnitOfWork.Own(Context());
        var tenants = new TenantRepository(unit);
        var tenant = await unit.CommitAsync(async token =>
        {
            var id = await tenants.CreateAsync(new NewTenant("again", "Again"), token);
            await unit.Context.SaveChangesAsync(token);
            return id;
        }, ct: Ct);

        await unit.CommitAsync(async token =>
        {
            (await tenants.DeleteAsync(tenant, token)).Should().BeTrue();
            await unit.Context.SaveChangesAsync(token);
            await tenants.CreateAsync(new NewTenant("again", "Again", Id: tenant), token);
            await unit.Context.SaveChangesAsync(token);

            await unit.Context.LockMembershipAsync(tenant, High, token);
            await ShouldBeRefusedAsync(() => unit.Context.LockTenantOwnersAsync(tenant, token), LockRank.Owners);
        }, Ct);
    }

    [Fact]
    public async Task A_row_inserted_by_an_earlier_transaction_is_checked()
    {
        await using var unit = DbUnitOfWork.Own(Context());
        var tenant = await unit.CommitAsync(async token =>
        {
            var id = await new TenantRepository(unit).CreateAsync(new NewTenant("earlier", "Earlier"), token);
            await unit.Context.SaveChangesAsync(token);
            return id;
        }, ct: Ct);

        await unit.CommitAsync(async token =>
        {
            await unit.Context.LockMembershipAsync(High, High, token);
            await ShouldBeRefusedAsync(() => unit.Context.LockTenantOwnersAsync(tenant, token), LockRank.Owners);
        }, Ct);
    }

    private static async Task<(ListLogger Logger, int Taken)> LoggingOnlyAsync(Func<NocturneDbContext, Func<Task>, Task> work)
    {
        var logger = new ListLogger();
        using var database = TestDbContextFactory.CreateSqliteWithTenant(
            Guid.CreateVersion7(), builder => builder.LogLocksOutOfOrder(logger));
        await using var db = database.CreateContext();
        var taken = 0;
        await db.ExecuteInTransactionAsync(
            _ => work(db, () =>
            {
                taken++;
                return Task.CompletedTask;
            }), Ct);
        return (logger, taken);
    }

    [Fact]
    public async Task A_context_that_only_logs_takes_the_lock_and_logs_each_call_site_once_with_no_id()
    {
        var file = $"{Guid.NewGuid():N}.cs";

        var (logger, taken) = await LoggingOnlyAsync(async (db, take) =>
        {
            await db.TakeInOrderAsync(RankedLock.On(LockRank.Membership, High), take, file, 1);
            await db.TakeInOrderAsync(RankedLock.On(LockRank.TeamAccess, High), take, file, 2);
            await db.TakeInOrderAsync(RankedLock.On(LockRank.TeamAccess, Low), take, file, 2);
            await db.TakeInOrderAsync(RankedLock.On(LockRank.Owners, Low), take, file, 3);
        });

        taken.Should().Be(4);
        logger.Errors.Should().Equal(
            $"Lock out of order at {file}:2: The TeamAccess lock was asked for while the Membership lock is held",
            $"Lock out of order at {file}:3: The Owners lock was asked for while the Membership lock is held");
        logger.Text.Should().NotContain(text => text.Contains(Low.ToString()) || text.Contains(High.ToString()));
    }

    private sealed class Incomparable : IComparable
    {
        public int CompareTo(object? obj) => throw new NotSupportedException("no order");
    }

    [Fact]
    public async Task A_check_that_fails_on_a_context_that_only_logs_is_logged_once_and_the_lock_is_taken()
    {
        var file = $"{Guid.NewGuid():N}.cs";

        var (logger, taken) = await LoggingOnlyAsync(async (db, take) =>
        {
            await db.TakeInOrderAsync(new RankedLock(LockRank.Owners, new Incomparable()), take, file, 1);
            await db.TakeInOrderAsync(new RankedLock(LockRank.Owners, new Incomparable()), take, file, 2);
        });

        taken.Should().Be(2);
        logger.Errors.Should().Equal($"The lock order could not be checked at {file}:2");
    }

    [Fact]
    public async Task Staff_rows_read_again_with_someone_new_give_up_and_the_next_transaction_locks_them_first()
    {
        await using var db = Context();
        var staff = new List<Guid> { High };
        var attempts = 0;

        async Task<List<Guid>?> AttemptAsync()
        {
            attempts++;
            return await db.ExecuteInTransactionAsync(async token =>
            {
                var rows = await StaffRows.LockAsync(db, () => Task.FromResult(staff.ToList()), [], token);
                await db.LockTeamManagersAsync(Low, token);
                if (attempts == 1)
                    staff.Add(Low);
                return await rows.ReadAgainAsync();
            }, ct: Ct);
        }

        (await AttemptAsync()).Should().BeNull("the one who joined has no locked row");
        (await AttemptAsync()).Should().BeEquivalentTo([High, Low]);
    }

    [Fact]
    public async Task Staff_rows_locked_beside_the_staff_cover_someone_who_joins()
    {
        await using var db = Context();
        var reads = 0;

        var staff = await db.ExecuteInTransactionAsync(async token =>
        {
            var rows = await StaffRows.LockAsync(
                db, () => Task.FromResult(reads++ == 0 ? new List<Guid>() : [Low]), [Low], token);
            return await rows.ReadAgainAsync();
        }, ct: Ct);

        staff.Should().Equal(Low);
    }
}
