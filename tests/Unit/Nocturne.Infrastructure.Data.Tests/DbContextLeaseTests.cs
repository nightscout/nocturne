using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>A lease disposes the context it opened, and never the context of the unit it runs on.</summary>
[Trait("Category", "Unit")]
public class DbContextLeaseTests : IDisposable
{
    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.CreateVersion7());

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DisposingALeaseOnItsOwnContextDisposesThatContext()
    {
        var lease = await DbContextLease.OpenAsync(null, _db.ContextFactory.AsNocturneFactory());

        await lease.DisposeAsync();

        await FluentActions.Awaiting(() => lease.Context.Tenants.CountAsync())
            .Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task DisposingALeaseOnAUnitLeavesTheUnitsContextOpen()
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_db.ContextFactory.AsNocturneFactory());
        var lease = await DbContextLease.OpenAsync(unit, contexts: null);

        await lease.DisposeAsync();

        (await unit.Context.Tenants.CountAsync()).Should().Be(1);
    }
}
