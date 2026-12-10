using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary><see cref="SystemEventRepository.UpdateStoredAsync"/> on PostgreSQL: it moves stored events and never inserts.</summary>
[Trait("Category", "Integration")]
public class SystemEventRepositoryUpdateStoredPostgresTests(SystemEventRepositoryUpdateStoredPostgresTests.Database database)
    : IClassFixture<SystemEventRepositoryUpdateStoredPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("system_event_update_stored");

    private const long Mills = 1_793_000_000_000;

    private SystemEventRepository Events(Guid tenant) =>
        new(new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, tenant)));

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"system-events-{tenant:N}", "system-event-update-stored-test");
        return tenant;
    }

    private static SystemEvent Event(string originalId, long mills) =>
        new() { OriginalId = originalId, Mills = mills, Source = "tconnectsync-connector", Code = "alarm" };

    [Fact]
    public async Task Moves_a_stored_event_and_inserts_none_it_does_not_hold()
    {
        var tenant = await SeedTenantAsync();
        var events = Events(tenant);
        await events.BulkUpsertAsync([Event("stored", Mills)]);

        var written = await events.UpdateStoredAsync([Event("stored", Mills - 3_600_000), Event("absent", Mills)]);

        written.Should().Be(1);
        (await events.GetSystemEventByIdAsync("stored"))!.Mills.Should().Be(Mills - 3_600_000);
        (await events.GetSystemEventByIdAsync("absent")).Should().BeNull();
    }

    [Fact]
    public async Task An_empty_batch_writes_nothing()
    {
        var tenant = await SeedTenantAsync();

        (await Events(tenant).UpdateStoredAsync([])).Should().Be(0);
    }
}
