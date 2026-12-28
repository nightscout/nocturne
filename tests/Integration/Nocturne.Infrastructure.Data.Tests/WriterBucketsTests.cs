using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Tests.Rls;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// The grouped reads the connections list is built from, against real Postgres: the grouping by a
/// nullable writer and both nullable origin handles is the SQL under test.
/// </summary>
[Trait("Category", "Integration")]
[Collection("RLS completeness")]
public class WriterBucketsTests(RlsCompletenessFixture fx)
{
    [Fact]
    public async Task Rows_are_bucketed_by_writer_and_both_origin_handles()
    {
        var tenant = Guid.NewGuid();
        var token = Guid.NewGuid();
        var app = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var conn = await fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"writer-{tenant:N}", "writer-buckets-test");

        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var contexts = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();

        await using (var db = await contexts.CreateAsync())
        {
            db.SensorGlucose.AddRange(
                Glucose(token, null, "Unknown", now.AddMinutes(-5)),
                Glucose(token, null, "Unknown", now.AddHours(-30)),
                Glucose(app, "prelude:companion", "Unknown", now.AddMinutes(-2)),
                Glucose(null, "glooko-connector", "glooko-connector", now.AddDays(-2)),
                Glucose(token, null, "Unknown", now.AddDays(-45)));
            db.Boluses.Add(new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-1), Insulin = 1, WriterGrantId = token });
            db.StateSpans.Add(new StateSpanEntity
            {
                Id = Guid.CreateVersion7(), Category = "TemporaryTarget", State = "Active", Source = "AAPS",
                StartTimestamp = now.AddHours(-3), WriterGrantId = token,
            });
            await db.SaveChangesAsync();
        }

        var buckets = await new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>())
            .WriterBucketsAsync(now.AddDays(-30), now.AddHours(-24), shownOnly: false, CancellationToken.None);

        buckets.Should().HaveCount(5);
        var tokenGlucose = buckets.Single(b => b.DataType == SourceDataTypes.Glucose && b.WriterGrantId == token);
        tokenGlucose.Should().BeEquivalentTo(
            new { DataSource = (string?)null, Device = "Unknown", Count = 2L, CountLast24Hours = 1 });
        buckets.Single(b => b.WriterGrantId == app).DataSource.Should().Be("prelude:companion");
        buckets.Single(b => b.WriterGrantId is null).Device.Should().Be("glooko-connector");
        buckets.Single(b => b.DataType == SourceDataTypes.Boluses).Should().BeEquivalentTo(
            new { WriterGrantId = (Guid?)token, DataSource = (string?)null, Device = (string?)null, Count = 1L });
        buckets.Single(b => b.DataType == SourceDataTypes.StateSpans).Should().BeEquivalentTo(
            new { WriterGrantId = (Guid?)token, DataSource = (string?)null, Device = "AAPS" });
    }

    [Fact]
    public async Task Copies_deduplication_marked_are_counted_only_when_asked_for()
    {
        var tenant = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var conn = await fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"writer-dup-{tenant:N}", "writer-buckets-duplicates-test");

        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var contexts = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();

        var copy = Glucose(null, "xdrip", "xDrip-DexcomG7", now.AddHours(-2));
        var bolusCopy = new BolusEntity { Id = Guid.CreateVersion7(), Timestamp = now.AddHours(-3), Insulin = 1, DataSource = "xdrip" };
        await using (var db = await contexts.CreateAsync())
        {
            db.SensorGlucose.AddRange(copy, Glucose(null, "xdrip", "xDrip-DexcomG7", now.AddHours(-3)));
            db.Boluses.Add(bolusCopy);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_duplicate = true WHERE id = {copy.Id}");
            await db.Database.ExecuteSqlAsync($"UPDATE boluses SET is_duplicate = true WHERE id = {bolusCopy.Id}");
        }

        var repository = new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>());
        var all = await repository.WriterBucketsAsync(now.AddDays(-30), now.AddHours(-24), shownOnly: false, CancellationToken.None);
        var shown = await repository.WriterBucketsAsync(now.AddDays(-30), now.AddHours(-24), shownOnly: true, CancellationToken.None);

        all.Select(b => (b.DataType, b.Count)).Should().BeEquivalentTo(
            [(SourceDataTypes.Glucose, 2L), (SourceDataTypes.Boluses, 1L)]);
        shown.Select(b => (b.DataType, b.Count)).Should().BeEquivalentTo([(SourceDataTypes.Glucose, 1L)]);
    }

    [Fact]
    public async Task Readings_of_a_secondary_stream_are_counted_only_when_asked_for()
    {
        var tenant = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var conn = await fx.OpenMigratorConnectionAsync())
            await conn.SeedTenantAsync(tenant, $"writer-secondary-{tenant:N}", "writer-buckets-secondary-test");

        await using var provider = TenantReaderData.BuildProvider(fx.AppConnectionString);
        await using var scope = provider.CreateAsyncScope();
        TenantReaderData.Resolve(scope.ServiceProvider, tenant);
        var contexts = scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>();

        var secondary = Glucose(null, "xdrip", "xDrip-DexcomG6", now.AddHours(-2));
        await using (var db = await contexts.CreateAsync())
        {
            db.SensorGlucose.AddRange(secondary, Glucose(null, "dexcom-connector", "Dexcom G6", now.AddHours(-2)));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE sensor_glucose SET is_secondary_stream = true WHERE id = {secondary.Id}");
        }

        var repository = new SourceOwnedDataRepository(contexts, SystemAuditContext.ForService("test"), Mock.Of<IStatusOverrideKeeper>());
        var all = await repository.WriterBucketsAsync(now.AddDays(-30), now.AddHours(-24), shownOnly: false, CancellationToken.None);
        var shown = await repository.WriterBucketsAsync(now.AddDays(-30), now.AddHours(-24), shownOnly: true, CancellationToken.None);

        all.Select(b => b.DataSource).Should().BeEquivalentTo(["xdrip", "dexcom-connector"]);
        shown.Select(b => b.DataSource).Should().Equal(
            ["dexcom-connector"], "the canonical read drops a reading of a stream that lost its minutes to another");
    }

    private static SensorGlucoseEntity Glucose(Guid? writer, string? dataSource, string? device, DateTime at) =>
        new()
        {
            Id = Guid.CreateVersion7(), Timestamp = at, Mgdl = 100, DataSource = dataSource, Device = device,
            WriterGrantId = writer,
        };
}
