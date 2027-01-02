using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>A write sent again while the first has not committed, of records no unique index holds, is stored once.</summary>
[Trait("Category", "Integration")]
public class RepeatedWriteRacePostgresTests(RepeatedWriteRacePostgresTests.Database database)
    : IClassFixture<RepeatedWriteRacePostgresTests.Database>, IAsyncLifetime
{
    private static readonly DateTime At = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private Guid _tenant;

    public sealed class Database() : MigratedDatabase("repeated_write_race");

    public async Task InitializeAsync()
    {
        _tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"race-{_tenant:N}", "repeated-write-race-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Runs <paramref name="rival"/> once, just before the first save that adds a <typeparamref name="TEntity"/>.</summary>
    private sealed class BeforeTheSaveOf<TEntity>(Func<Task> rival) : SaveChangesInterceptor where TEntity : class
    {
        private Func<Task>? _rival = rival;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<TEntity>().Any(e => e.State == EntityState.Added)
                && Interlocked.Exchange(ref _rival, null) is { } start)
                await start();
            return result;
        }
    }

    private NocturneDbContext Context(params IInterceptor[] interceptors) =>
        TestContexts.Context(database.AppConnectionString, _tenant, interceptors, _ => { });

    private SuppliedContextFactory Factory(params IInterceptor[] interceptors) => new(() => Context(interceptors));

    /// <summary>
    /// Starts <paramref name="second"/> when <paramref name="first"/> has looked and is about to save a
    /// <typeparamref name="TEntity"/>, and lets the first go on when the second waits for it.
    /// </summary>
    private async Task OverlapAsync<TEntity>(
        Func<SuppliedContextFactory, Task> first, Func<SuppliedContextFactory, Task> second) where TEntity : class
    {
        Task? rival = null;
        await first(Factory(new BeforeTheSaveOf<TEntity>(async () =>
        {
            rival = second(Factory());
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, rival);
        })));
        await rival!;
    }

    [Fact]
    public async Task Two_overlapping_replaces_of_a_meals_food_lines_leave_those_of_one()
    {
        var intake = Guid.CreateVersion7();
        await using var db = Context();
        db.CarbIntakes.Add(new CarbIntakeEntity { Id = intake, TenantId = _tenant, Carbs = 40, LegacyId = "doc-1", Timestamp = At });
        await db.SaveChangesAsync();

        Task Replace(SuppliedContextFactory factory, decimal carbs) => new TreatmentFoodRepository(factory)
            .ReplaceForCarbIntakesAsync([intake], [new TreatmentFood { CarbIntakeId = intake, Carbs = carbs, Note = "Pizza" }]);

        await OverlapAsync<TreatmentFoodEntity>(f => Replace(f, 40m), f => Replace(f, 30m));

        (await db.TreatmentFoods.Select(line => line.Carbs).ToListAsync()).Should().Equal(30m);
    }

    /// <summary>Each of the two uploads makes a correlation id of its own, so only what they hold, or the id sent, is the same.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("6750d1f2a3b4c5d6e7f80912")]
    public async Task Two_overlapping_uploads_of_a_status_with_no_snapshot_store_its_extras_once(string? sent)
    {
        DeviceStatusExtras Status(string value) => new()
        {
            Id = sent is null ? Guid.Empty : MongoObjectId.NewRowId(sent),
            CorrelationId = Guid.CreateVersion7(), Timestamp = At, Device = "phone", Extras = new() { ["custom"] = value },
        };
        LoneStatusExtrasWrite? held = null;

        await OverlapAsync<DeviceStatusExtrasEntity>(
            f => Extras(f).CreateUnlessHeldAsync([Status("first")], WriteOrigin.Live),
            async f => held = await Extras(f).CreateUnlessHeldAsync([Status(sent is null ? "first" : "again")], WriteOrigin.Live));

        await using var db = Context();
        var stored = (await db.DeviceStatusExtras.ToListAsync()).Should().ContainSingle().Which;
        held!.Held.Should().ContainSingle().Which!.Id.Should().Be(stored.Id);
        held.Created.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_overlapping_uploads_of_one_status_store_its_extras_and_its_sensor_state_once()
    {
        var status = Guid.CreateVersion7();
        Task ExtrasOf(SuppliedContextFactory f) => Extras(f).BulkCreateAsync(
            [new DeviceStatusExtras { CorrelationId = status, Timestamp = At, Extras = new() { ["custom"] = 1 } }], WriteOrigin.Live);
        Task SensorStateOf(SuppliedContextFactory f) =>
            new SensorStateReportRepository(f, new SystemAuditContext(), NullLogger<SensorStateReportRepository>.Instance).BulkCreateAsync(
                [new SensorStateReport { CorrelationId = status, Timestamp = At, State = SensorState.WarmingUp, ReportedField = SensorStateReport.CareLinkField }],
                WriteOrigin.Live);

        await OverlapAsync<DeviceStatusExtrasEntity>(ExtrasOf, ExtrasOf);
        await OverlapAsync<SensorStateReportEntity>(SensorStateOf, SensorStateOf);

        await using var db = Context();
        (await db.DeviceStatusExtras.CountAsync()).Should().Be(1);
        (await db.SensorStateReports.CountAsync()).Should().Be(1);
    }

    private static DeviceStatusExtrasRepository Extras(SuppliedContextFactory factory) =>
        new(factory, new SystemAuditContext(), NullLogger<DeviceStatusExtrasRepository>.Instance);
}
