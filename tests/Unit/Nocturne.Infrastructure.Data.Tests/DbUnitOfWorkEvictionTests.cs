using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>A unit runs the evictions registered on it once its outermost commit has ended, however it ended.</summary>
[Trait("Category", "Unit")]
public sealed class DbUnitOfWorkEvictionTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-7696-000000000001");

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<string> _evicted = [];

    public void Dispose() => _db.Dispose();

    private DbUnitOfWork Unit(FirstTransactionFault? fault = null) => DbUnitOfWork.Own(new NocturneDbContext(
        fault is null ? _db.Options : TransactionFaultOptions.RetryingSqlite(_db.Connection, fault))
    { TenantId = TenantId });

    private void Register(DbUnitOfWork unit, string key) => unit.EvictAtEnd(() => _evicted.Add(key));

    [Fact]
    public async Task An_eviction_waits_for_the_commit_and_runs_once()
    {
        await using (var unit = Unit())
        {
            await unit.CommitAsync(_ =>
            {
                Register(unit, "row");
                _evicted.Should().BeEmpty("a read before the commit would cache the old row again");
                return Task.CompletedTask;
            });
            _evicted.Should().Equal("row");
        }

        _evicted.Should().Equal("row");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_that_landed_and_threw_still_evicts(bool judgedByCommit)
    {
        var fault = TransactionFaultOptions.LandedCommitThrows();
        await using var unit = Unit(fault);

        Task<bool> Work(CancellationToken ct)
        {
            Register(unit, "row");
            return Task.FromResult(true);
        }

        var commit = () => judgedByCommit
            ? unit.CommitJudgedByCommitAsync(Work, standsWithoutCheck: _ => false)
            : unit.CommitAsync(Work);

        await commit.Should().ThrowAsync<IOException>();
        fault.Fired.Should().BeTrue();
        _evicted.Should().Equal("row");
    }

    [Fact]
    public async Task Work_that_throws_still_evicts()
    {
        await using var unit = Unit();

        var commit = () => unit.CommitAsync(_ =>
        {
            Register(unit, "row");
            throw new InvalidOperationException();
        });

        await commit.Should().ThrowAsync<InvalidOperationException>();
        _evicted.Should().Equal("row");
    }

    [Fact]
    public async Task The_keys_of_every_attempt_are_evicted()
    {
        var attempt = 0;
        await using var unit = Unit(new FirstTransactionFault(TransactionFault.AfterCommit));

        await unit.CommitAsync(_ =>
        {
            Register(unit, $"attempt {++attempt}");
            return Task.CompletedTask;
        });

        _evicted.Should().Equal("attempt 1", "attempt 2");
    }

    [Fact]
    public async Task A_commit_inside_another_leaves_its_evictions_to_the_outer_one()
    {
        await using var unit = Unit();

        await unit.CommitAsync(async ct =>
        {
            await unit.CommitAsync(
                _ =>
                {
                    Register(unit, "row");
                    return Task.CompletedTask;
                },
                ct);
            _evicted.Should().BeEmpty("nothing has committed yet");
        });

        _evicted.Should().Equal("row");
    }

    [Fact]
    public async Task An_eviction_registered_in_a_transaction_the_unit_did_not_commit_runs_when_the_unit_is_disposed()
    {
        await using (var unit = Unit())
        {
            await unit.Context.ExecuteInTransactionAsync(_ =>
            {
                Register(unit, "row");
                return Task.CompletedTask;
            });
            _evicted.Should().BeEmpty();
        }

        _evicted.Should().Equal("row");
    }
}
