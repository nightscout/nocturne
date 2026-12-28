using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The sources with a recent record, against real Postgres. A connector is Active or Quiet by this
/// read, so it must name a source whose only records are of a type the per-type counts leave out.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class SourcesSinceTests(RlsCompletenessFixture fx)
{
    [Fact]
    public async Task Every_source_with_a_recent_record_of_any_type_is_named_and_no_other()
    {
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var conn = await fx.OpenMigratorConnectionAsync())
        {
            await conn.SeedTenantAsync(tenant, $"since-{tenant:N}", "sources-since-test");
            await conn.SeedTenantAsync(other, $"since-{other:N}", "sources-since-other");
        }

        await SeedAsync(other, db => db.HeartRates.Add(HeartRate("other-tenant", now.AddHours(-1))));
        await SeedAsync(tenant, db =>
        {
            db.HeartRates.AddRange(
                HeartRate("heart-rate-recent", now.AddHours(-2)), HeartRate("heart-rate-old", now.AddHours(-30)));
            db.StepCounts.Add(new StepCountEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-2), Metric = 42, DataSource = "steps-recent",
                SyncIdentifier = Guid.NewGuid().ToString(),
            });
            db.Boluses.Add(new BolusEntity
            {
                Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-2), Insulin = 1, Device = "bolus-device",
            });
            db.ConnectorFoodEntries.AddRange(
                Food("food-recent", now.AddHours(-2), ConnectorFoodEntryStatus.Pending),
                Food("food-old", now.AddHours(-30), ConnectorFoodEntryStatus.Pending),
                Food("food-withdrawn", now.AddHours(-2), ConnectorFoodEntryStatus.Deleted));
        });

        IReadOnlySet<string> sources = new HashSet<string>();
        await WithContextsAsync(tenant, async contexts =>
            sources = await new SourceOwnedDataRepository(
                    contexts, SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>())
                .SourcesSinceAsync(now.AddHours(-24), CancellationToken.None));

        sources.Should().BeEquivalentTo(["heart-rate-recent", "steps-recent", "bolus-device", "food-recent"]);
    }

    private static HeartRateEntity HeartRate(string source, DateTime at) => new()
    {
        Id = Guid.CreateVersion7(), Timestamp = at, Bpm = 60, DataSource = source,
        SyncIdentifier = Guid.NewGuid().ToString(),
    };

    private static ConnectorFoodEntryEntity Food(string source, DateTime at, ConnectorFoodEntryStatus status) => new()
    {
        Id = Guid.CreateVersion7(), ConnectorSource = source, ExternalEntryId = $"{source}-1",
        ConsumedAt = new DateTimeOffset(at, TimeSpan.Zero), Status = status,
    };

    private Task SeedAsync(Guid tenant, Action<NocturneDbContext> seed) =>
        WithContextsAsync(tenant, async contexts =>
        {
            await using var db = await contexts.CreateAsync();
            seed(db);
            await db.SaveChangesAsync();
        });

    private async Task WithContextsAsync(Guid tenant, Func<INocturneDbContextFactory, Task> run)
    {
        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        await run(scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>());
    }
}
