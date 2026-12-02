using Nocturne.Core.Contracts.Connectors;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// Seeding trackers twice leaves the tenant's four sample definitions and the instances its device
/// schedule calls for, and the purge that rebuilds instances reaches only the seeded tenant's rows,
/// on PostgreSQL under the runtime role and Row Level Security. What the dashboard reads as current is
/// written before the older history.
/// </summary>
[Trait("Category", "Integration")]
public class SampleDataSeederTrackerPostgresTests(SampleDataSeederTrackerPostgresTests.Database database)
    : IClassFixture<SampleDataSeederTrackerPostgresTests.Database>
{
    private static readonly DateTimeOffset Instant = new(2026, 3, 14, 20, 0, 0, TimeSpan.Zero);

    public sealed class Database() : MigratedDatabase("sample_data_trackers");

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant);

    private SuppliedContextFactory Contexts(Guid tenant) => new(() => Context(tenant));

    private async Task<Guid> InsertTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"tracker-seed-{tenant:N}", "tracker-seed-test");
        return tenant;
    }

    private SampleDataSeeder CreateSeeder(Guid tenantId, RecordingHistoryWriter? history = null, Action? onDeviceChanges = null)
    {
        var contexts = Contexts(tenantId);
        var tenant = SettableTenantAccessor.Resolved(tenantId);

        var entries = new Mock<IEntryService>();
        entries
            .Setup(e => e.CreateEntriesAsync(It.IsAny<IEnumerable<Entry>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Entry> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<Entry>(batch.ToList(), 0));

        var sleep = new Mock<ISleepService>();
        sleep
            .Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SleepSession session, CancellationToken _) => session);

        var treatments = new Mock<ITreatmentService>();
        treatments
            .Setup(t => t.ImportTreatmentsAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult());
        treatments
            .Setup(t => t.CreateTreatmentsAsync(It.IsAny<IEnumerable<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Callback(() => onDeviceChanges?.Invoke())
            .ReturnsAsync((IEnumerable<Treatment> batch, WriteOrigin _, CancellationToken _) => new BulkWrite<Treatment>(batch.ToList(), 0));

        var time = new FakeTimeProvider(Instant);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var audit = new SystemAuditContext();
        return new SampleDataSeeder(
            tenant,
            contexts,
            new SubjectRepository(contexts, AccountLinkRoutes.Off),
            entries.Object,
            treatments.Object,
            sleep.Object,
            Mock.Of<IHeartRateService>(),
            Mock.Of<IStepCountService>(),
            new TrackerRepository(contexts, time),
            new AlertRuleRepository(contexts, time),
            Mock.Of<IRuleScopeClassifier>(),
            Mock.Of<IProfileWriteService>(),
            history ?? new RecordingHistoryWriter(treatments.Object),
            Mock.Of<ICompressionLowDetectionService>(),
            Mock.Of<ICompressionLowService>(),
            Mock.Of<ICompressionLowRepository>(),
            new TreatmentFoodRepository(contexts),
            new StateSpanRepository(
                contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<StateSpanRepository>.Instance),
            new ProfileActivationRepository(contexts, audit, NullLogger<ProfileActivationRepository>.Instance),
            new TempBasalRepository(
                contexts, Mock.Of<IDuplicateLinker>(), audit, NullLogger<TempBasalRepository>.Instance),
            new InAppNotificationRepository(contexts),
            Mock.Of<IDemoDataPurge>(),
            time,
            NullLoggerFactory.Instance,
            NullLogger<SampleDataSeeder>.Instance);
    }

    private async Task<(int Definitions, int Instances)> CountsAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return (await db.TrackerDefinitions.CountAsync(), await db.TrackerInstances.CountAsync());
    }

    [Fact]
    public async Task Seeding_twice_keeps_four_definitions_and_the_same_instances_and_leaves_another_tenant_alone()
    {
        var seeded = await InsertTenantAsync();
        var other = await InsertTenantAsync();
        var otherTrackers = new TrackerRepository(Contexts(other));
        var otherDefinition = await otherTrackers.CreateDefinitionAsync(
            TrackerDefinition.Create(
                new TrackerDefinitionDraft
                {
                    Name = "Other tenant sensor",
                    Category = TrackerCategory.Sensor,
                    LifespanHours = 240,
                    TriggerEventTypes = [TreatmentTypes.SensorStart],
                    StartEventType = TreatmentTypes.SensorStart,
                    Mode = TrackerMode.Duration,
                },
                "other",
                Instant.UtcDateTime).Definition!,
            CancellationToken.None);
        await otherTrackers.StartInstanceAsync(
            otherDefinition.Id, "other", startedAt: Instant.UtcDateTime.AddDays(-2), cancellationToken: CancellationToken.None);
        await otherTrackers.StartInstanceAsync(
            otherDefinition.Id, "other", startedAt: Instant.UtcDateTime.AddDays(-1), cancellationToken: CancellationToken.None);
        var context = new TenantContext(seeded, "tracker-seed", "Tracker seed", true, false);
        var owner = Guid.NewGuid();

        await CreateSeeder(seeded).SeedAsync(context, days: 30, ownerSubjectId: owner);
        var first = await CountsAsync(seeded);
        await CreateSeeder(seeded).SeedAsync(context, days: 30, ownerSubjectId: owner);
        var second = await CountsAsync(seeded);

        first.Definitions.Should().Be(4);
        first.Instances.Should().BeGreaterThan(0);
        second.Should().Be(first);
        (await CountsAsync(other)).Should().Be((1, 2));
    }

    [Fact]
    public async Task What_the_dashboard_reads_as_current_is_written_before_the_older_history()
    {
        var tenant = await InsertTenantAsync();
        var deviceChanges = 0;
        (int DeviceChanges, int TrackerInstances, int PumpModeSpans, int AlertRules)? beforeOlderHistory = null;
        var history = new RecordingHistoryWriter
        {
            BeforeChunk = async (index, ct) =>
            {
                if (index != 1)
                    return;
                await using var db = Context(tenant);
                beforeOlderHistory = (
                    deviceChanges,
                    await db.TrackerInstances.CountAsync(ct),
                    await db.StateSpans.CountAsync(s => s.Category == nameof(StateSpanCategory.PumpMode), ct),
                    await db.AlertRules.CountAsync(ct));
            },
        };

        await CreateSeeder(tenant, history, () => deviceChanges++).SeedAsync(
            new TenantContext(tenant, "seed-order", "Seed order", true, false), days: 3, ownerSubjectId: Guid.NewGuid());

        history.Chunks.Should().HaveCountGreaterThan(1, "the older days are written after the newest");
        beforeOlderHistory.Should().NotBeNull();
        var written = beforeOlderHistory!.Value;
        written.DeviceChanges.Should().BePositive("the device ages are current before the older history");
        written.TrackerInstances.Should().BePositive("the trackers are current before the older history");
        written.PumpModeSpans.Should().BePositive("the pump mode is current before the older history");
        written.AlertRules.Should().BePositive("the alert rules are in before the older history");
    }
}
