using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

/// <summary><see cref="LockOrder"/> on PostgreSQL, where the locks are real.</summary>
[Trait("Category", "Integration")]
public class LockOrderPostgresTests(LockOrderPostgresTests.Database database) : IClassFixture<LockOrderPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("lock_order");

    private static async Task<int> HeldAsync(NocturneDbContext db, int lockClass) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_locks
             WHERE locktype = 'advisory' AND pid = pg_backend_pid() AND objsubid = 2 AND classid = {(long)lockClass}
            """).SingleAsync(Ct);

    [Fact]
    public async Task A_team_access_lock_asked_for_after_a_membership_lock_is_refused_before_it_is_taken()
    {
        var tenant = Guid.CreateVersion7();
        await using var db = TestContexts.Context(database.AppConnectionString, tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.LockMembershipAsync(tenant, Guid.CreateVersion7(), Ct);

        var ask = () => db.LockTeamAccessAsync(tenant, Ct);

        (await ask.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("The TeamAccess lock was asked for while the Membership lock is held*");
        (await HeldAsync(db, MembershipLock.Class)).Should().Be(1);
        (await HeldAsync(db, TeamAccessLock.Class)).Should().Be(0);
    }

    [Fact]
    public async Task A_context_that_only_logs_holds_the_lock_it_logged()
    {
        var logger = new ListLogger();
        var tenant = Guid.CreateVersion7();
        var options = new DbContextOptionsBuilder<NocturneDbContext>();
        options.UseTenantInterceptor(database.AppConnectionString).LogLocksOutOfOrder(logger);
        await using var db = new NocturneDbContext(options.Options) { TenantId = tenant };
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.LockMembershipAsync(tenant, Guid.CreateVersion7(), Ct);

        await db.LockTeamAccessAsync(tenant, Ct);

        (await HeldAsync(db, TeamAccessLock.Class)).Should().Be(1);
        logger.Errors.Should().ContainSingle(message => message.Contains("TeamAccess"));
    }
}
