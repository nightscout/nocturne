using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// A bulk soft delete stamps the rows its caller selected, whatever keyed filters the caller lifted to
/// select them. A selection that lifts every filter still holds only its tenant's rows, as Row Level
/// Security keeps it to them. Against PostgreSQL under the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class SoftDeleteLiftedFilterTests(SoftDeleteLiftedFilterTests.Database database)
    : IClassFixture<SoftDeleteLiftedFilterTests.Database>
{
    public sealed class Database() : MigratedDatabase("soft_delete_lifted_filter");

    [Fact]
    public async Task A_selection_that_lifts_the_inferred_sensor_filter_stamps_the_rows_that_filter_hides()
    {
        var tenant = await SeedTenantAsync();
        var hidden = await SeedDeviceEventAsync(tenant, Guid.CreateVersion7(), inferenceHidden: true);
        var shown = await SeedDeviceEventAsync(tenant, Guid.CreateVersion7(), inferenceHidden: false);

        await using (var ctx = Context(tenant))
        {
            var deleted = await ctx.AuditedSoftDeleteAsync(
                ctx.DeviceEvents.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey]),
                SystemAuditContext.ForService("test"), "test");
            deleted.Should().Be(2);
        }

        (await DeletedAsync(tenant)).Should().BeEquivalentTo([hidden, shown]);
    }

    [Fact]
    public async Task A_row_of_another_tenant_is_not_stamped()
    {
        var tenant = await SeedTenantAsync();
        var other = await SeedTenantAsync();
        var id = await SeedDeviceEventAsync(tenant, Guid.CreateVersion7(), inferenceHidden: true);
        await SeedDeviceEventAsync(other, Guid.CreateVersion7(), inferenceHidden: true);

        await using (var ctx = Context(tenant))
            await ctx.AuditedSoftDeleteAsync(
                ctx.DeviceEvents.IgnoreQueryFilters(),
                SystemAuditContext.ForService("test"), "test");

        (await DeletedAsync(tenant)).Should().Equal(id);
        (await DeletedAsync(other)).Should().BeEmpty();
    }

    private async Task<Guid> SeedDeviceEventAsync(Guid tenant, Guid id, bool inferenceHidden)
    {
        await using var ctx = Context(tenant);
        ctx.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = id,
            TenantId = tenant,
            Timestamp = DateTime.UtcNow.AddHours(-1),
            EventType = "SensorStart",
            DataSource = "test",
            InferenceHidden = inferenceHidden,
        });
        await ctx.SaveChangesAsync();
        return id;
    }

    private async Task<List<Guid>> DeletedAsync(Guid tenant)
    {
        await using var ctx = Context(tenant);
        return await ctx.DeviceEvents.IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey, NocturneDbContext.SoftDeleteFilterKey])
            .AsNoTracking().Where(e => e.DeletedAt != null).Select(e => e.Id).ToListAsync();
    }

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"lifted-filter-{tenant:N}", "lifted-filter-test");
        return tenant;
    }
}
