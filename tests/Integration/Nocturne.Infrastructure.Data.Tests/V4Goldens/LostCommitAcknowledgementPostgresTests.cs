using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Infrastructure.Data.Tests.V4Goldens;

/// <summary>
/// A write whose commit landed but reported failure, against PostgreSQL: it stores timestamps at
/// microsecond precision, so what the replay compares must survive the round trip.
/// </summary>
[Trait("Category", "Integration")]
[Collection("V4 goldens")]
public sealed class LostCommitAcknowledgementPostgresTests(V4GoldenFixture fx)
{
    private static readonly DateTime T0 = new(2026, 3, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task An_update_only_bulk_create_reports_and_broadcasts_the_update_that_landed()
    {
        var tenantId = Guid.NewGuid();
        using var _ = await fx.BeginTenantScopeAsync(tenantId);

        await using var connection = new NpgsqlConnection(fx.MigratorConnectionString);
        await connection.OpenAsync();
        await connection.PinTenantAsync(tenantId);

        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(connection, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(fault)
            .Options;

        var seededId = Guid.CreateVersion7();
        await using (var seed = new NocturneDbContext(options) { TenantId = tenantId })
        {
            seed.Boluses.Add(new BolusEntity
            {
                Id = seededId,
                TenantId = tenantId,
                Timestamp = T0,
                DataSource = "synthetic",
                SyncIdentifier = "sync-0",
                Insulin = 5.0,
            });
            await seed.SaveChangesAsync();
        }

        await using var retrying = new NocturneDbContext(options) { TenantId = tenantId };
        var broadcaster = new RecordingV4RecordBroadcaster<Bolus>();
        var repository = new BolusRepository(
            new TestNocturneDbContextFactory(retrying),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<BolusRepository>.Instance,
            broadcaster);

        var written = await repository.BulkCreateAsync(
            [new Bolus { Timestamp = T0, DataSource = "synthetic", SyncIdentifier = "sync-0", Insulin = 9.0 }],
            WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        await using var check = new NocturneDbContext(options) { TenantId = tenantId };
        var stored = await check.Boluses.AsNoTracking().SingleAsync(b => b.Id == seededId);
        stored.Insulin.Should().Be(9.0);
        written.Should().ContainSingle().Which.Id.Should().Be(seededId);
        broadcaster.Updated.Should().ContainSingle().Which.Insulin.Should().Be(stored.Insulin);
        broadcaster.Created.Should().BeEmpty();
    }

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_single_glucose_update_whose_commit_reports_failure_is_written_and_announces_the_reading_it_promoted(
        TransactionFault failure)
    {
        var tenantId = Guid.NewGuid();
        using var _ = await fx.BeginTenantScopeAsync(tenantId);

        await using var connection = new NpgsqlConnection(fx.MigratorConnectionString);
        await connection.OpenAsync();
        await connection.PinTenantAsync(tenantId);

        var fault = new FirstTransactionFault(failure);
        var optionsFor = (IInterceptor[] interceptors) => new DbContextOptionsBuilder<NocturneDbContext>()
            .UseNpgsql(connection, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .AddInterceptors(interceptors)
            .Options;

        await using var seeding = new NocturneDbContext(optionsFor([])) { TenantId = tenantId };
        var seedFactory = new TestNocturneDbContextFactory(seeding);
        var devices = new PatientDeviceRepository(seedFactory, NullLogger<PatientDeviceRepository>.Instance, time: TimeProvider.System);
        var first = await devices.CreateAsync(Cgm(1), WriteOrigin.Live);
        var second = await devices.CreateAsync(Cgm(2), WriteOrigin.Live);
        var seeder = new SensorGlucoseRepository(
            seedFactory, new Mock<IDuplicateLinker>().Object, new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);
        var at = new DateTime(T0.Ticks - T0.Ticks % CanonicalGlucoseStream.BucketSize.Ticks, DateTimeKind.Utc);
        var ahead = await seeder.CreateAsync(Reading(at, "a-cgm", first.Id), WriteOrigin.Live);
        var behind = await seeder.CreateAsync(Reading(at.AddMinutes(1), "b-cgm", second.Id), WriteOrigin.Live);

        await using var retrying = new NocturneDbContext(optionsFor([fault])) { TenantId = tenantId };
        var changes = new RecordingRecordChanges();
        var repository = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(retrying), new Mock<IDuplicateLinker>().Object, new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, changes: changes);

        ahead.Mgdl = 0;
        await repository.UpdateAsync(ahead.Id, ahead, WriteOrigin.Live);

        fault.Fired.Should().BeTrue();
        await using var check = new NocturneDbContext(optionsFor([])) { TenantId = tenantId };
        (await check.SensorGlucose.AsNoTracking().SingleAsync(e => e.Id == ahead.Id)).Mgdl.Should().Be(0);
        changes.Changes
            .Where(c => c.RecordType == typeof(SensorGlucose))
            .SelectMany(c => c.Created.Cast<SensorGlucose>().Select(r => r.Id))
            .Should().Equal([behind.Id], "the write handed its bucket to the other stream, and the failed commit report does not hide that");
    }

    private static PatientDevice Cgm(int rank) => new()
    {
        DeviceCategory = DeviceCategory.CGM,
        Manufacturer = "Test",
        Model = $"CGM {rank}",
        Rank = rank,
    };

    private static SensorGlucose Reading(DateTime at, string source, Guid deviceId) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        Mgdl = 120,
        DataSource = source,
        Device = "sensor",
        PatientDeviceId = deviceId,
    };
}
