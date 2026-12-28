using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Health;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Health;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.Health;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Health.GoogleHealth;

public class GoogleHealthTests : IDisposable
{
    private readonly List<HttpClient> _httpClients = [];

    public void Dispose() => _httpClients.ForEach(client => client.Dispose());

    [Theory]
    [InlineData("invalid")]
    [InlineData("")]
    [InlineData("999")]
    [InlineData("Reading")]
    public async Task Invalid_persisted_progress_does_not_block_status(string phase)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "invalid-progress", DisplayName = "Synthetic", IsActive = true });
        await db.SaveChangesAsync();
        db.TenantId = tenantId;
        db.GoogleHealthWork.Add(new GoogleHealthWorkEntity
        {
            TenantId = tenantId,
            ProgressPhase = phase,
            ProgressTotalDataTypes = 1,
            ProgressWorkerOwned = true
        });
        await db.SaveChangesAsync();
        var services = new ServiceCollection();
        services.AddSingleton(db.AsFactory());
        services.AddSingleton<ITenantAccessor>(new SettableTenantAccessor());
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IGoogleHealthWorkStore, GoogleHealthWorkRepository>();
        using var provider = services.BuildServiceProvider();
        var coordinator = new GoogleHealthCoordinator(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        Assert.Null(await coordinator.ProgressAsync(tenantId, default));
    }

    /// <summary>
    /// An empty read of a window in the trailing reread of food and fluid logs is a log deleted in Google;
    /// an empty read of history keeps what was stored.
    /// </summary>
    [Fact]
    public async Task An_empty_read_of_the_recent_logs_withdraws_them_and_one_of_history_keeps_them()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "empty-read", DisplayName = "Synthetic", IsActive = true });
        await db.SaveChangesAsync();
        db.TenantId = tenantId;
        var now = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var recentFrom = new DateTimeOffset(now.UtcDateTime.Date.AddDays(-2), TimeSpan.Zero);
        db.FluidIntakes.Add(new FluidIntakeEntity { Id = Guid.NewGuid(), Timestamp = now.UtcDateTime.AddHours(-3), VolumeMl = 250, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "recent" });
        db.FluidIntakes.Add(new FluidIntakeEntity { Id = Guid.NewGuid(), Timestamp = now.UtcDateTime.AddDays(-40), VolumeMl = 250, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "history" });
        await db.SaveChangesAsync();
        var foods = new Mock<IConnectorFoodEntryRepository>();
        foods.Setup(r => r.GetBySourceConsumedInAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ConnectorFoodEntry>());
        var nutrition = new GoogleHealthNutritionWriter(
            foods.Object, Mock.Of<IConnectorFoodEntryService>(), Mock.Of<IMealMatchingService>(), Mock.Of<ICarbIntakeRepository>(),
            Mock.Of<ITreatmentFoodRepository>(), Mock.Of<ITenantOwnerResolver>(), Mock.Of<ITenantAccessor>(), new AuditContext(),
            new FakeTimeProvider(now), NullLogger<GoogleHealthNutritionWriter>.Instance);
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), nutrition, Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), new FakeTimeProvider(now), NullLogger<GoogleHealthReadingWriter>.Instance);
        string[] types = ["nutrition-log", "hydration-log"];

        var history = await writer.BeginReconciliationAsync(types, now.AddDays(-60), now.AddDays(-30), default);
        await writer.CompleteReconciliationAsync(history, default);
        var recent = await writer.BeginReconciliationAsync(types, recentFrom, now, default);
        await writer.CompleteReconciliationAsync(recent, default);

        Assert.Equal(["history"], await db.FluidIntakes.AsNoTracking().Select(f => f.SyncIdentifier).ToListAsync());
        foods.Verify(r => r.GetBySourceConsumedInAsync(GoogleHealthReadingWriter.Source, recentFrom, now, It.IsAny<CancellationToken>()), Times.Once);
        foods.Verify(r => r.GetBySourceConsumedInAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Writer_uses_existing_native_tables_and_preserves_empty_types_and_other_tenants()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var from = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        db.Tenants.AddRange(
            new TenantEntity { Id = tenantId, Slug = "reconcile-test", DisplayName = "Synthetic", IsActive = true },
            new TenantEntity { Id = otherTenantId, Slug = "reconcile-other", DisplayName = "Other", IsActive = true });
        await db.SaveChangesAsync();
        foreach (var tenant in new[] { tenantId, otherTenantId })
        {
            db.TenantId = tenant;
            foreach (var identifier in new[] { "retained", "stale", "other-source", "outside" })
            {
                var timestamp = identifier == "outside" ? from.AddDays(2).UtcDateTime : from.AddHours(6).UtcDateTime;
                var source = identifier == "other-source" ? "manual" : GoogleHealthReadingWriter.Source;
                db.HeartRates.Add(new HeartRateEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Bpm = 60, DataSource = source, SyncIdentifier = identifier });
                db.StepCounts.Add(new StepCountEntity { Id = Guid.NewGuid(), Timestamp = timestamp, Metric = 42, DataSource = source, SyncIdentifier = identifier });
                db.BodyWeights.Add(new BodyWeightEntity { Id = Guid.NewGuid(), Mills = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds(), WeightKg = 70, DataSource = source, SyncIdentifier = identifier });
                db.SleepSessions.Add(new SleepSessionEntity { Id = Guid.NewGuid(), StartTime = timestamp.AddHours(-8), EndTime = timestamp, Source = identifier == "other-source" ? "Manual" : "Google", SourceApp = "Google Health", OriginalId = identifier });
                db.FluidIntakes.Add(new FluidIntakeEntity { Id = Guid.NewGuid(), Timestamp = timestamp, VolumeMl = 250, DataSource = source, SyncIdentifier = identifier });
            }
            await db.SaveChangesAsync();
        }
        db.TenantId = tenantId;
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        string[] types = ["heart-rate", "steps", "weight", "sleep", "hydration-log"];
        var emptyRun = await writer.BeginReconciliationAsync(types, from, from.AddDays(1), default);
        foreach (var type in types) await writer.StageReconciliationIdsAsync(emptyRun, type, ["", " "], default);
        await writer.CompleteReconciliationAsync(emptyRun, default);
        Assert.Equal(4, await db.HeartRates.CountAsync());
        Assert.Equal(4, await db.StepCounts.CountAsync());
        Assert.Equal(4, await db.BodyWeights.CountAsync());
        Assert.Equal(4, await db.SleepSessions.CountAsync());
        Assert.Equal(4, await db.FluidIntakes.CountAsync());

        var mixedRun = await writer.BeginReconciliationAsync(types, from, from.AddDays(1), default);
        await writer.StageReconciliationIdsAsync(mixedRun, "steps", ["retained"], default);
        await writer.CompleteReconciliationAsync(mixedRun, default);
        Assert.Equal(3, await db.StepCounts.CountAsync());
        Assert.Equal(4, await db.HeartRates.CountAsync());
        Assert.Equal(4, await db.BodyWeights.CountAsync());
        Assert.Equal(4, await db.SleepSessions.CountAsync());
        Assert.Equal(4, await db.FluidIntakes.CountAsync());

        var run = await writer.BeginReconciliationAsync(types, from, from.AddDays(1), default);
        foreach (var type in types) await writer.StageReconciliationIdsAsync(run, type, ["retained", "retained"], default);
        await writer.CompleteReconciliationAsync(run, default);
        Assert.Equal(3, await db.HeartRates.CountAsync());
        Assert.Equal(3, await db.StepCounts.CountAsync());
        Assert.Equal(3, await db.BodyWeights.CountAsync());
        Assert.Equal(3, await db.SleepSessions.CountAsync());
        Assert.Equal(3, await db.FluidIntakes.CountAsync());
        Assert.False(await db.StepCounts.IgnoreQueryFilters().Where(record => record.TenantId == tenantId && record.SyncIdentifier == "stale")
            .Select(record => EF.Property<bool>(record, NocturneDbContext.DeletedByUserProperty)).SingleAsync());
        db.TenantId = otherTenantId;
        Assert.Equal(4, await db.HeartRates.CountAsync());
        Assert.Equal(4, await db.StepCounts.CountAsync());
        Assert.Equal(4, await db.BodyWeights.CountAsync());
        Assert.Equal(4, await db.SleepSessions.CountAsync());
        Assert.Equal(4, await db.FluidIntakes.CountAsync());
    }

    [Fact]
    public async Task Purge_removes_the_tenants_user_deleted_rows_and_leaves_another_tenants()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        db.Tenants.AddRange(
            new TenantEntity { Id = tenantId, Slug = "purge-test", DisplayName = "Synthetic", IsActive = true },
            new TenantEntity { Id = otherTenantId, Slug = "purge-other", DisplayName = "Other", IsActive = true });
        await db.SaveChangesAsync();
        var at = new DateTime(2026, 9, 1, 6, 0, 0, DateTimeKind.Utc);
        var deletedAt = at.AddDays(1);
        foreach (var tenant in new[] { tenantId, otherTenantId })
        {
            db.TenantId = tenant;
            var rows = new object[]
            {
                new HeartRateEntity { Id = Guid.NewGuid(), Timestamp = at, Bpm = 60, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "gone", DeletedAt = deletedAt },
                new StepCountEntity { Id = Guid.NewGuid(), Timestamp = at, Metric = 42, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "gone", DeletedAt = deletedAt },
                new BodyWeightEntity { Id = Guid.NewGuid(), Mills = new DateTimeOffset(at).ToUnixTimeMilliseconds(), WeightKg = 70, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "gone", DeletedAt = deletedAt },
                new SleepSessionEntity { Id = Guid.NewGuid(), StartTime = at.AddHours(-8), EndTime = at, Source = "Google", SourceApp = "Google Health", OriginalId = "gone", DeletedAt = deletedAt },
                new FluidIntakeEntity { Id = Guid.NewGuid(), Timestamp = at, VolumeMl = 250, DataSource = GoogleHealthReadingWriter.Source, SyncIdentifier = "gone", DeletedAt = deletedAt },
            };
            foreach (var row in rows) db.Entry(row).State = EntityState.Added;
            foreach (var row in rows) db.Entry(row).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
            await db.SaveChangesAsync();
        }
        db.TenantId = tenantId;
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);

        await writer.PurgeAsync(default);

        Assert.Equal(0, await db.HeartRates.IncludingDeleted().CountAsync());
        Assert.Equal(0, await db.StepCounts.IncludingDeleted().CountAsync());
        Assert.Equal(0, await db.BodyWeights.IncludingDeleted().CountAsync());
        Assert.Equal(0, await db.SleepSessions.IncludingDeleted().CountAsync());
        Assert.Equal(0, await db.FluidIntakes.IncludingDeleted().CountAsync());
        db.TenantId = otherTenantId;
        Assert.Equal(1, await db.HeartRates.IncludingDeleted().CountAsync());
        Assert.Equal(1, await db.StepCounts.IncludingDeleted().CountAsync());
        Assert.Equal(1, await db.BodyWeights.IncludingDeleted().CountAsync());
        Assert.Equal(1, await db.SleepSessions.IncludingDeleted().CountAsync());
        Assert.Equal(1, await db.FluidIntakes.IncludingDeleted().CountAsync());
    }

    [Fact]
    public async Task Reconciliation_is_bounded_and_rejects_cross_tenant_runs()
    {
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        db.TenantId = tenantId;
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var run = await writer.BeginReconciliationAsync(["steps"], from, from.AddDays(1), default);
        var identifiers = Enumerable.Range(0, 100_000).Select(index => "id-" + index).ToArray();
        await writer.StageReconciliationIdsAsync(run, "steps", identifiers, default);
        await writer.StageReconciliationIdsAsync(run, "steps", ["id-0", "", " "], default);
        var limit = await Assert.ThrowsAsync<GoogleHealthException>(() =>
            writer.StageReconciliationIdsAsync(run, "steps", ["over-limit"], default));
        Assert.Equal("history_too_large", limit.Message);

        db.TenantId = otherTenantId;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.StageReconciliationIdsAsync(run, "steps", ["cross-tenant"], default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.CompleteReconciliationAsync(run, default));
        await writer.AbandonReconciliationAsync(run, default);
        db.TenantId = tenantId;
        await writer.AbandonReconciliationAsync(run, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.CompleteReconciliationAsync(run, default));
    }

    [Fact]
    public async Task Sleep_reconciliation_uses_end_time_and_preserves_other_sources_and_tenants()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        db.TenantId = tenantId;
        db.Tenants.AddRange(
            new TenantEntity { Id = tenantId, Slug = "sleep-window", DisplayName = "Sleep window", IsActive = true },
            new TenantEntity { Id = otherTenantId, Slug = "other-sleep", DisplayName = "Other sleep", IsActive = true });
        var from = new DateTimeOffset(2026, 9, 5, 0, 0, 0, TimeSpan.Zero);
        var to = from.AddDays(1);
        var reconciledAt = new DateTimeOffset(2026, 10, 29, 3, 4, 5, TimeSpan.Zero);
        SleepSessionEntity Session(string identifier, DateTimeOffset end, string source = "Google", string app = "Google Health") => new()
        {
            Id = Guid.NewGuid(),
            OriginalId = identifier,
            Source = source,
            SourceApp = app,
            StartTime = end.AddHours(-8).UtcDateTime,
            EndTime = end.UtcDateTime
        };
        db.SleepSessions.AddRange(
            Session("before", from.AddSeconds(-1)),
            Session("lower-bound", from),
            Session("stale-overnight", from.AddHours(6)),
            Session("retained", from.AddHours(7)),
            Session("upper-bound", to),
            Session("after", to.AddHours(6)),
            Session("other-source", from.AddHours(6), "Manual"),
            Session("other-app", from.AddHours(6), app: "Other app"));
        var userDeletedAt = from.AddDays(-1).UtcDateTime;
        var userDeleted = Session("user-deleted", from.AddHours(6));
        userDeleted.DeletedAt = userDeletedAt;
        db.SleepSessions.Add(userDeleted);
        db.Entry(userDeleted).Property("DeletedByUser").CurrentValue = true;
        await db.SaveChangesAsync();
        db.TenantId = otherTenantId;
        db.SleepSessions.Add(Session("other-tenant", from.AddHours(6)));
        await db.SaveChangesAsync();
        db.TenantId = tenantId;
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), new FakeTimeProvider(reconciledAt), NullLogger<GoogleHealthReadingWriter>.Instance);

        var run = await writer.BeginReconciliationAsync(["sleep"], from, to, default);
        await writer.StageReconciliationIdsAsync(run, "sleep", ["retained"], default);
        await writer.CompleteReconciliationAsync(run, default);

        var remaining = await db.SleepSessions.AsNoTracking().Select(session => session.OriginalId).ToListAsync();
        Assert.Equal(6, remaining.Count);
        Assert.DoesNotContain("lower-bound", remaining);
        Assert.DoesNotContain("stale-overnight", remaining);
        Assert.Contains("retained", remaining);
        Assert.Contains("upper-bound", remaining);
        Assert.Contains("after", remaining);
        Assert.Contains("before", remaining);
        Assert.Contains("other-source", remaining);
        Assert.Contains("other-app", remaining);
        var stored = await db.SleepSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(session => session.TenantId == tenantId)
            .Select(session => new { session.OriginalId, session.DeletedAt, DeletedByUser = EF.Property<bool>(session, NocturneDbContext.DeletedByUserProperty) })
            .ToListAsync();
        Assert.Equal(9, stored.Count);
        var stale = Assert.Single(stored, session => session.OriginalId == "stale-overnight");
        Assert.Equal(reconciledAt.UtcDateTime, stale.DeletedAt);
        Assert.False(stale.DeletedByUser);
        var deleted = Assert.Single(stored, session => session.OriginalId == "user-deleted");
        Assert.Equal(userDeletedAt, deleted.DeletedAt);
        Assert.True(deleted.DeletedByUser);
        db.TenantId = otherTenantId;
        Assert.Equal("other-tenant", (await db.SleepSessions.AsNoTracking().SingleAsync()).OriginalId);
    }

    [Fact]
    public async Task Reimporting_and_purging_google_health_sleep_preserves_other_google_sources()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options;
        await using var db = new NocturneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        db.TenantId = tenantId;
        db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "sleep-test", DisplayName = "Sleep test", IsActive = true });
        await db.SaveChangesAsync();
        var factory = new Mock<INocturneDbContextFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(new NocturneDbContext(options) { TenantId = tenantId }));
        var repository = new SleepSessionRepository(factory.Object, time: TimeProvider.System);
        var sleepService = new Mock<ISleepService>();
        sleepService.Setup(value => value.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Returns<SleepSession, CancellationToken>(repository.UpsertSessionAsync);
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), sleepService.Object, Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var start = new DateTime(2026, 9, 1, 22, 0, 0, DateTimeKind.Utc);
        var otherSource = await repository.UpsertSessionAsync(new SleepSession
        {
            Source = SleepSource.Google,
            OriginalId = "google-sleep-1",
            SourceApp = "Google Fit",
            StartTime = start,
            EndTime = start.AddHours(8),
            Stages = [new SleepStageInterval { StartTime = start, EndTime = start.AddHours(1), Stage = SleepStageType.Light }]
        });
        using var document = JsonDocument.Parse("""
            {"dataPointName":"google-sleep-1","sleep":{
              "interval":{"startTime":"2026-09-01T22:00:00Z","endTime":"2026-09-02T06:00:00Z"},
              "stages":[{"startTime":"2026-09-01T22:00:00Z","endTime":"2026-09-01T23:00:00Z","type":"LIGHT"}]
            }}
            """);
        var session = GoogleHealthClient.ParseSleep(document.RootElement);
        await writer.WriteAsync([], [session], 25, WriteOrigin.Live, default);
        var first = await db.SleepSessions.AsNoTracking().SingleAsync(value => value.SourceApp == "Google Health");
        session.Stages = [new SleepStageInterval { StartTime = start, EndTime = start.AddHours(2), Stage = SleepStageType.Deep }];
        await writer.WriteAsync([], [session], 25, WriteOrigin.Live, default);
        var second = await db.SleepSessions.Include(value => value.Stages).AsNoTracking()
            .SingleAsync(value => value.SourceApp == "Google Health");
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.CreatedAt, second.CreatedAt);
        var stage = Assert.Single(second.Stages);
        Assert.Equal("Deep", stage.Stage);
        Assert.Equal(first.Id, stage.SleepSessionId);
        Assert.Equal(tenantId, stage.TenantId);
        Assert.Equal(2, await db.SleepStages.CountAsync());
        Assert.Equal(2, await db.SleepSessions.CountAsync());
        await writer.PurgeAsync(default);
        var retained = await db.SleepSessions.Include(value => value.Stages).AsNoTracking().SingleAsync();
        Assert.Equal(otherSource.Id, retained.Id.ToString());
        Assert.Equal("Google Fit", retained.SourceApp);
        Assert.Equal("google-sleep-1", retained.OriginalId);
        Assert.Equal("Light", Assert.Single(retained.Stages).Stage);
    }

    [Fact]
    public void Sync_phase_uses_the_stable_wire_value() => Assert.Equal(
        "\"refreshing_session\"",
        JsonSerializer.Serialize(GoogleHealthSyncPhase.RefreshingSession));

    [Fact]
    public async Task Queue_tracks_one_manual_import_per_tenant()
    {
        var tenantId = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();

        Assert.True(await coordinator.QueueAsync(tenantId, 4, default));
        Assert.False(await coordinator.QueueAsync(tenantId, 4, default));
        await using var requests = coordinator.ReadRequestsAsync(default).GetAsyncEnumerator();
        Assert.True(await requests.MoveNextAsync());
        Assert.Equal(tenantId, requests.Current);
        await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.RefreshingSession);
        Assert.True(await coordinator.StartQueuedAsync(tenantId, default));
        await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, "steps", 1, 4, 3);

        var progress = Assert.IsType<GoogleHealthSyncProgress>(await coordinator.ProgressAsync(tenantId, default));
        Assert.Equal((GoogleHealthSyncPhase.Reading, "steps", 1, 4, 3),
            (progress.Phase, progress.DataType, progress.CompletedDataTypes,
                progress.TotalDataTypes, progress.PagesRead));
        await coordinator.CompleteAsync(tenantId);
        Assert.Null(await coordinator.ProgressAsync(tenantId, default));
    }

    [Fact]
    public async Task Queue_does_not_block_scheduled_progress_and_replaces_only_abandoned_snapshots()
    {
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var tenant = Guid.NewGuid();
        var operation = await coordinator.AcquireAsync(tenant, default);
        try
        {
            await coordinator.ReportAsync(tenant, GoogleHealthSyncPhase.Reading);
            Assert.False(await coordinator.QueueAsync(tenant, 4, default).WaitAsync(Eventually.DefaultPatience));
            await coordinator.ReportAsync(tenant, GoogleHealthSyncPhase.Integrating).WaitAsync(Eventually.DefaultPatience);
            Assert.Equal(GoogleHealthSyncPhase.Integrating, (await coordinator.ProgressAsync(tenant, default))!.Phase);
        }
        finally { await operation!.DisposeAsync(); }
        Assert.True(await coordinator.QueueAsync(tenant, 4, default));
        Assert.True((await coordinator.ProgressAsync(tenant, default))!.WorkerOwned);
    }

    [Fact]
    public void Import_selection_and_history_are_validated()
    {
        var service = Service(new TestConnectorStore(), new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var options = Options();
        options.DataTypes = [];
        options.ImportFrom = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        service.ValidateOptions(options);

        options.DataTypes = ["body-fat"];
        Assert.Throws<GoogleHealthException>(() => service.ValidateOptions(options));
        options.DataTypes = ["weight"];
        options.ImportFrom = DateTimeOffset.UtcNow.AddDays(2);
        Assert.Throws<GoogleHealthException>(() => service.ValidateOptions(options));
    }

    [Fact]
    public void Import_start_may_be_at_most_a_day_ahead_of_the_clock()
    {
        var now = new DateTimeOffset(2026, 10, 29, 3, 0, 0, TimeSpan.Zero);
        var service = Service(new TestConnectorStore(), new StubHandler(_ => Json("{}")), Guid.NewGuid(),
            time: new FakeTimeProvider(now));
        var options = Options();
        options.DataTypes = ["weight"];

        options.ImportFrom = now.AddDays(1);
        service.ValidateOptions(options);

        options.ImportFrom = now.AddDays(1).AddTicks(1);
        var rejected = Assert.Throws<GoogleHealthException>(() => service.ValidateOptions(options));
        Assert.Equal("invalid_configuration", rejected.Message);
    }

    [Fact]
    public async Task OAuth_and_options_use_only_connector_storage()
    {
        var tenantId = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            "/revoke" => Json("{}"),
            _ => Json("{}")
        });
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var service = Service(store, handler, tenantId, coordinator);
        var options = Options();
        options.DataTypes = ["weight", "steps"];

        await service.SaveAsync(options, subject, default);
        Assert.False(await store.EnabledAsync());
        var authorization = await service.StartAsync(subject, null, default);
        var query = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query);
        Assert.Equal("S256", query["code_challenge_method"]);

        await service.CompleteAsync(new GoogleHealthCallback
        {
            State = query["state"].ToString(),
            Code = "code"
        }, subject, default);

        var status = await service.StatusAsync(default);
        Assert.True(status.Configured);
        Assert.True(status.Connected);
        Assert.True(await store.EnabledAsync());
        Assert.Equal("partial_consent", status.ErrorCode);
        Assert.Equal("refresh", store.Secrets["refreshToken"]);
        var accountKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("account")));
        Assert.Equal(accountKey, store.Secrets["accountKey"]);

        await service.DisconnectAsync(subject, default);
        var disconnected = await service.StatusAsync(default);
        Assert.False(disconnected.Connected);
        Assert.True(disconnected.Configured);
        Assert.False(await store.EnabledAsync());
        Assert.Equal(accountKey, store.Secrets["accountKey"]);
        var reconnect = await service.StartAsync(subject, null, default);
        Assert.Contains("client_id=synthetic.apps.googleusercontent.com", reconnect.Url);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[{\"dataType\":7}]")]
    [InlineData("\"legacy\"")]
    [InlineData("true")]
    [InlineData("42")]
    public async Task Malformed_scan_keeps_valid_connection_status(string inventory)
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var options = Options();
        await service.SaveAsync(options, Guid.NewGuid(), default);
        var secrets = store.Secrets.ToDictionary(value => value.Key, value => value.Value);
        secrets["refreshToken"] = "refresh";
        secrets["grantedScopes"] = GoogleHealthClient.MetricsScope;
        secrets["clientId"] = Platform().ClientId;
        await store.Configurations.SaveSecretsAsync("GoogleHealth", secrets, modifiedBy: null, saver: null);
        store.State.Vendor[GoogleHealthState.Inventory] = JsonNode.Parse(inventory)!;
        var status = await service.StatusAsync(default);
        Assert.True(status.Configured);
        Assert.True(status.Connected);
        Assert.Null(status.ErrorCode);
        Assert.Equal(options.DataTypes, status.SelectedTypes);
        Assert.Null(status.BackfillSyncedThrough);
        Assert.False(status.BackfillComplete);
    }

    [Fact]
    public async Task Status_exposes_persisted_historical_import_progress()
    {
        var store = new TestConnectorStore();
        store.SetConfiguration("""
            {
              "clientId":"synthetic.apps.googleusercontent.com",
              "callbackUrl":"https://example.test:8450/settings/connectors/google-health/callback",
              "syncBodyWeight":true,
              "historyDays":7
            }
            """);
        store.State.Resume[GoogleHealthState.BackfillCursor] = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.BackfillFloor] = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());

        var status = await service.StatusAsync(default);

        Assert.Equal(new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero), status.BackfillSyncedThrough);
        Assert.False(status.BackfillComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OAuth_scope_fallback_matches_the_authorization_request_unless_google_returns_scopes(bool explicitScopes)
    {
        var subject = Guid.NewGuid();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json(explicitScopes
                ? $$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""
                : """{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        var options = Options();
        options.DataTypes = ["weight"];
        await service.SaveAsync(options, subject, default);
        var authorization = await service.StartAsync(subject, null, default);
        var query = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query);

        await service.CompleteAsync(new GoogleHealthCallback
        {
            State = query["state"].ToString(),
            Code = "code"
        }, subject, default);

        var expectedScopes = explicitScopes
            ? new[] { "openid", GoogleHealthClient.MetricsScope }
            : query["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(expectedScopes.Order(StringComparer.Ordinal),
            store.Secrets["grantedScopes"].Split(' ').Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Status_reports_a_stored_import_date_that_does_not_parse_as_an_unreadable_configuration()
    {
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"enabled":true,"importFrom":"not a date"}""");
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());

        var status = await service.StatusAsync(default);

        Assert.True(status.Configured);
        Assert.Equal("stored_google_configuration_unreadable", status.ErrorCode);
    }

    [Fact]
    public async Task Status_reports_a_stored_configuration_that_does_not_parse_as_an_unreadable_configuration()
    {
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"enabled":true}""");
        store.ConfigurationReadFailure = new JsonException("malformed");
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());

        var status = await service.StatusAsync(default);

        Assert.True(status.Configured);
        Assert.Equal("stored_google_configuration_unreadable", status.ErrorCode);
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(NullReferenceException))]
    public async Task Status_lets_a_defect_reading_the_stored_configuration_fail_the_request(Type defect)
    {
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"enabled":true}""");
        store.FailNextSecretsRead((Exception)Activator.CreateInstance(defect)!);
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());

        await Assert.ThrowsAsync(defect, () => service.StatusAsync(default));
    }

    [Fact]
    public async Task Changing_import_history_restarts_backfill_without_losing_the_live_watermark()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var options = Options();
        var subject = Guid.NewGuid();
        await service.SaveAsync(options, subject, default);
        var watermark = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        var finished = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.LastSyncedTo] = watermark;
        store.State.Resume[GoogleHealthState.BackfillCursor] = finished;
        store.State.Resume[GoogleHealthState.BackfillFloor] = finished;
        store.State.Vendor[GoogleHealthState.BackfillChunkDays] = 7;
        await service.SaveAsync(options, subject, default);
        Assert.Equal(3, store.State.Resume.Count);
        Assert.True(store.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
        Assert.True((await service.StatusAsync(default)).BackfillComplete);
        options.ImportFrom = DateTimeOffset.Parse("2019-01-01T00:00:00Z");
        await service.SaveAsync(options, subject, default);
        Assert.Equal(watermark, Assert.Single(store.State.Resume, pair => pair.Key == GoogleHealthState.LastSyncedTo).Value);
        Assert.Single(store.State.Resume);
        Assert.False(store.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
        Assert.False((await service.StatusAsync(default)).BackfillComplete);
    }

    [Fact]
    public async Task Changing_the_selected_types_forgets_the_live_watermark_too()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var options = Options();
        var subject = Guid.NewGuid();
        await service.SaveAsync(options, subject, default);
        store.State.Resume[GoogleHealthState.LastSyncedTo] = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Vendor[GoogleHealthState.Inventory] = new JsonArray();
        options.DataTypes = ["weight", "steps"];
        await service.SaveAsync(options, subject, default);
        Assert.Empty(store.State.Resume);
        Assert.True(store.State.Vendor.ContainsKey(GoogleHealthState.Inventory));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"legacy\"")]
    [InlineData("true")]
    [InlineData("1.5")]
    public async Task Saving_import_settings_repairs_an_unreadable_retry_window(string chunkDays)
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var options = Options();
        var subject = Guid.NewGuid();
        await service.SaveAsync(options, subject, default);
        store.State.Vendor[GoogleHealthState.BackfillChunkDays] = JsonNode.Parse(chunkDays)!;
        options.ImportFrom = DateTimeOffset.Parse("2019-01-01T00:00:00Z");
        await service.SaveAsync(options, subject, default);
        Assert.Empty(store.State.Vendor);
        Assert.Equal(options.ImportFrom, (await service.StatusAsync(default)).ImportFrom);
    }

    [Fact]
    public async Task OAuth_flow_survives_a_restart_and_is_consumed_once()
    {
        var store = new TestConnectorStore();
        var tenant = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json("""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer"}"""),
            "/v1/userinfo" => Json("""{"sub":"account"}"""),
            _ => throw new InvalidOperationException(request.RequestUri!.ToString())
        });
        var first = Service(store, handler, tenant, InMemoryGoogleHealthCoordinator.Create());
        await first.SaveAsync(Options(), subject, default);
        var authorization = await first.StartAsync(subject, null, default);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(authorization.Url).Query)["state"]!;
        Assert.True(store.Secrets.ContainsKey("oauthFlow"));
        var second = Service(store, handler, tenant, InMemoryGoogleHealthCoordinator.Create());
        var persistedFlow = store.Secrets["oauthFlow"];
        foreach (var (badState, badSubject) in new[] { ("", subject), ("mismatched", subject), (state, Guid.NewGuid()) })
        {
            var rejected = await Assert.ThrowsAsync<GoogleHealthException>(() => second.CompleteAsync(
                new GoogleHealthCallback { State = badState, Code = "code" }, badSubject, default));
            Assert.Equal("expired_signin", rejected.Message);
            Assert.Equal(persistedFlow, store.Secrets["oauthFlow"]);
        }
        var callback = new GoogleHealthCallback { State = state, Code = "code" };
        await second.CompleteAsync(callback, subject, default);
        Assert.False(store.Secrets.ContainsKey("oauthFlow"));
        Assert.True((await second.StatusAsync(default)).Connected);
        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => first.CompleteAsync(callback, subject, default));
        Assert.Equal("expired_signin", error.Message);
    }

    [Theory]
    [InlineData("replacement.apps.googleusercontent.com", null)]
    [InlineData(null, "https://other.test/api/v4/google-health/oauth/callback")]
    public async Task A_client_changed_during_consent_restarts_the_signin_without_calling_google(
        string? clientId, string? redirectUri)
    {
        var store = new TestConnectorStore();
        var tenant = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var handler = new StubHandler(_ => throw new InvalidOperationException("No Google request expected"));
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var first = Service(store, handler, tenant, coordinator);
        await first.SaveAsync(Options(), subject, default);
        var authorization = await first.StartAsync(subject, null, default);
        var state = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query)["state"].ToString();

        var changed = Platform(clientId ?? "synthetic.apps.googleusercontent.com");
        if (redirectUri is not null) changed.RedirectUri = redirectUri;
        var afterChange = Service(store, handler, tenant, coordinator, platform: changed);
        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => afterChange.CompleteAsync(
            new GoogleHealthCallback { State = state, Code = "code" }, subject, default));
        Assert.Equal("expired_signin", error.Message);
        Assert.False(store.Secrets.ContainsKey("oauthFlow"));
        Assert.Contains("https://accounts.google.com/", (await afterChange.StartAsync(subject, null, default)).Url);
    }

    [Fact]
    public async Task Purge_invalidates_a_pending_oauth_flow_and_allows_a_fresh_signin()
    {
        var store = new TestConnectorStore();
        var tenant = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var handler = new StubHandler(_ => throw new InvalidOperationException("No Google request expected"));
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        var first = Service(store, handler, tenant, InMemoryGoogleHealthCoordinator.Create(), tokenCache);
        await first.SaveAsync(Options(), subject, default);
        var authorization = await first.StartAsync(subject, null, default);
        var state = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query)["state"].ToString();

        await tokenCache.SetAsync("GoogleHealth", tenant, new ConnectorSession("stale-access", DateTime.UtcNow.AddHours(1)));
        var second = Service(store, handler, tenant, InMemoryGoogleHealthCoordinator.Create(), tokenCache);
        await second.PurgeAsync(subject, default);

        Assert.False(store.Secrets.ContainsKey("oauthFlow"));
        Assert.Null(await tokenCache.GetAsync("GoogleHealth", tenant));
        var rejected = await Assert.ThrowsAsync<GoogleHealthException>(() => first.CompleteAsync(
            new GoogleHealthCallback { State = state, Code = "code" }, subject, default));
        Assert.Equal("expired_signin", rejected.Message);
        Assert.False((await first.StatusAsync(default)).Connected);
        Assert.False(await store.EnabledAsync());
        var fresh = await second.StartAsync(subject, null, default);
        Assert.NotEqual(state, QueryHelpers.ParseQuery(new Uri(fresh.Url).Query)["state"].ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Connector_purge_deletes_google_health_sleep_and_honours_allow_reimport(bool allowReimport)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options;
        await using var db = new NocturneDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        db.TenantId = tenantId;
        db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "sleep-purge", DisplayName = "Sleep purge", IsActive = true });
        await db.SaveChangesAsync();
        var factory = new Mock<INocturneDbContextFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<CancellationToken>()))
            .Returns(() => ValueTask.FromResult(new NocturneDbContext(options) { TenantId = tenantId }));
        var repository = new SleepSessionRepository(factory.Object, time: TimeProvider.System);
        var sleepService = new Mock<ISleepService>();
        sleepService.Setup(value => value.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Returns<SleepSession, CancellationToken>(repository.UpsertSessionAsync);
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), sleepService.Object, Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var start = new DateTime(2026, 9, 1, 22, 0, 0, DateTimeKind.Utc);
        await repository.UpsertSessionAsync(new SleepSession
        {
            Source = SleepSource.Google,
            OriginalId = "fit-sleep-1",
            SourceApp = "Google Fit",
            StartTime = start,
            EndTime = start.AddHours(8)
        });
        var session = new SleepSession
        {
            Source = SleepSource.Google,
            OriginalId = "google-sleep-1",
            SourceApp = "Google Health",
            StartTime = start,
            EndTime = start.AddHours(8)
        };
        await writer.WriteAsync([], [session], 25, WriteOrigin.Live, default);
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"dataTypes":["sleep"]}""");
        store.State.Resume[GoogleHealthState.LastSyncedTo] = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Vendor[GoogleHealthState.BackfillChunkDays] = 7;
        IConnectorDataPurge purge = Service(store, new StubHandler(_ => Json("{}")), tenantId, writer: writer);
        Assert.Equal(GoogleHealthConnectorService.ConnectorName, purge.ConnectorName);

        var described = Assert.Single(await purge.DescribeAsync(null, start.AddHours(1), default));
        Assert.Equal(("Sleep", 1L, 0, start), (described.DataType, described.Count, described.CountLast24Hours, described.Latest));
        Assert.Empty(await purge.DescribeAsync(start.AddDays(1), start.AddDays(1), default));

        var deleted = await purge.PurgeAsync(allowReimport,
            new AuditContext { SubjectId = Guid.NewGuid(), SubjectName = "owner", AuthType = "Session" }, default);

        Assert.Equal(1, deleted["Sleep"]);
        Assert.Equal("Google Fit", (await db.SleepSessions.AsNoTracking().SingleAsync()).SourceApp);
        await writer.WriteAsync([], [session], 25, WriteOrigin.Live, default);
        Assert.Equal(allowReimport, await db.SleepSessions.AsNoTracking().AnyAsync(value => value.SourceApp == "Google Health"));
        Assert.True(store.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.True(store.State.Vendor.ContainsKey(GoogleHealthState.BackfillChunkDays));
    }

    [Fact]
    public async Task Purging_a_disconnected_account_removes_all_resume_state_and_preserves_import_settings()
    {
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"enabled":false,"syncIntervalMinutes":30,"importFrom":"2020-01-01T00:00:00Z","dataTypes":["steps"]}""");
        store.State.Resume[GoogleHealthState.LastSyncedTo] = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.BackfillCursor] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.BackfillFloor] = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Vendor[GoogleHealthState.BackfillChunkDays] = 7;
        store.State.Vendor[GoogleHealthState.Inventory] = new JsonArray();
        await store.Configurations.SaveSecretsAsync("GoogleHealth", new Dictionary<string, string> { ["accountKey"] = "previous-account" }, modifiedBy: null, saver: null);
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());

        await service.PurgeAsync(Guid.NewGuid(), default);

        Assert.Empty(store.State.Resume);
        Assert.Empty(store.State.Vendor);
        Assert.False(store.Secrets.ContainsKey("accountKey"));
        Assert.Equal("2020-01-01T00:00:00Z", store.Configuration.GetProperty("importFrom").GetString());
        Assert.Equal("steps", store.Configuration.GetProperty("dataTypes")[0].GetString());
        Assert.False(store.Configuration.GetProperty("enabled").GetBoolean());
        Assert.Equal(30, store.Configuration.GetProperty("syncIntervalMinutes").GetInt32());
    }

    [Fact]
    public async Task Setup_without_session_stays_disabled_and_allows_explicit_reconnect()
    {
        var tenantId = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var store = new TestConnectorStore();
        store.SetConfiguration("""{"enabled":false,"syncIntervalMinutes":30,"activeThresholdMinutes":45}""");
        var service = Service(store, new StubHandler(_ => Json("{}")), tenantId);

        await service.SaveAsync(Options(), subject, default);

        Assert.False(await store.EnabledAsync());
        Assert.Equal(30, store.Configuration.GetProperty("syncIntervalMinutes").GetInt32());
        Assert.Equal(45, store.Configuration.GetProperty("activeThresholdMinutes").GetInt32());
        Assert.Contains("https://accounts.google.com/", (await service.StartAsync(subject, null, default)).Url);
    }

    [Fact]
    public async Task Saving_import_settings_preserves_operational_health()
    {
        foreach (var error in new[] { "google_unavailable", "internal_sync" })
        {
            var store = new TestConnectorStore();
            var service = Service(store, new StubHandler(_ => throw new InvalidOperationException("No Google request expected")), Guid.NewGuid());
            await service.SaveAsync(Options(), Guid.NewGuid(), default);
            var failedAt = DateTime.UtcNow.AddMinutes(-5);
            var succeededAt = failedAt.AddDays(-1);
            await store.Configurations.UpdateHealthStateAsync("GoogleHealth", lastSyncAttempt: failedAt,
                lastSuccessfulSync: succeededAt, lastErrorMessage: error,
                lastErrorReason: GoogleHealthErrorCode.ReasonOf(error), lastErrorAt: failedAt, isHealthy: false);
            var options = Options();
            options.DataTypes = ["steps"];

            await service.SaveAsync(options, Guid.NewGuid(), default);

            var health = await store.Configurations.GetConfigurationAsync("GoogleHealth");
            Assert.False(health!.IsHealthy);
            Assert.Equal(error, health.LastErrorMessage);
            Assert.Equal(failedAt, health.LastErrorAt);
            Assert.Equal(failedAt, health.LastSyncAttempt);
            Assert.Equal(succeededAt, health.LastSuccessfulSync);
            Assert.Equal(error, (await service.StatusAsync(default)).ErrorCode);
        }
    }

    [Fact]
    public async Task Status_reads_the_error_code_and_its_data_types_off_the_stored_reason_and_never_off_the_detail()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => throw new InvalidOperationException("No Google request expected")), Guid.NewGuid());
        await service.SaveAsync(Options(), Guid.NewGuid(), default);
        var healthy = await service.StatusAsync(default);
        Assert.Null(healthy.ErrorCode);
        Assert.Null(healthy.ErrorReason);

        var at = DateTime.UtcNow.AddMinutes(-5);
        await store.Configurations.UpdateHealthStateAsync("GoogleHealth", lastSyncAttempt: at,
            lastSuccessfulSync: null, lastErrorMessage: "an old unlabelled failure",
            lastErrorReason: null, lastErrorAt: at, isHealthy: false);
        var unlabelled = await service.StatusAsync(default);
        Assert.Equal("failed", unlabelled.ErrorCode);
        Assert.Equal(ConnectorSyncReason.Failed, unlabelled.ErrorReason);
        Assert.Empty(unlabelled.ErrorDataTypes);

        await store.Configurations.UpdateHealthStateAsync("GoogleHealth", lastSyncAttempt: at,
            lastSuccessfulSync: null, lastErrorMessage: "rate_limited:steps",
            lastErrorReason: ConnectorSyncReason.GoogleHealthRateLimited, lastErrorAt: at, isHealthy: false);
        var labelled = await service.StatusAsync(default);
        Assert.Equal("rate_limited", labelled.ErrorCode);
        Assert.Equal(ConnectorSyncReason.GoogleHealthRateLimited, labelled.ErrorReason);
        Assert.Empty(labelled.ErrorDataTypes);

        store.State.Vendor[GoogleHealthState.FailedTypes] =
            GoogleHealthFailedTypes.Of(ConnectorSyncReason.GoogleHealthRateLimited, ["steps"])!;
        Assert.Equal(["steps"], (await service.StatusAsync(default)).ErrorDataTypes);

        await store.Configurations.UpdateHealthStateAsync("GoogleHealth", lastSyncAttempt: at,
            lastSuccessfulSync: null, lastErrorMessage: "account_mismatch",
            lastErrorReason: ConnectorSyncReason.GoogleHealthAccountMismatch, lastErrorAt: at, isHealthy: false);
        var mismatch = await service.StatusAsync(default);
        Assert.Equal("account_mismatch", mismatch.ErrorCode);
        Assert.Equal(ConnectorSyncReason.GoogleHealthAccountMismatch, mismatch.ErrorReason);
        Assert.Empty(mismatch.ErrorDataTypes);
    }

    [Fact]
    public async Task Preview_reports_each_capability_without_importing()
    {
        var tenantId = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}} {{GoogleHealthClient.SleepScope}} {{GoogleHealthClient.NutritionScope}}"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            _ => Json("{\"dataPoints\":[{}]}")
        });
        var service = Service(store, handler, tenantId);
        await service.SaveAsync(Options(), subject, default);
        var authorization = await service.StartAsync(subject, null, default);
        var state = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query)["state"].ToString();
        await service.CompleteAsync(new GoogleHealthCallback { State = state, Code = "code" }, subject, default);

        var preview = await service.PreviewAsync(subject, default);

        Assert.Equal(GoogleHealthClient.Capabilities.Length, Types(preview).Count());
        Assert.All(SupportedTypes(preview), item =>
        {
            Assert.Equal(GoogleHealthFound.Found, item.Found);
            Assert.Equal(1, item.Count);
        });
        Assert.All(Types(preview).Except(SupportedTypes(preview)), item =>
        {
            Assert.Equal(GoogleHealthFound.NotScanned, item.Found);
            Assert.Equal(0, item.Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_preserves_refreshed_tokens_without_a_second_refresh(bool expireCachedToken)
    {
        var tokenCalls = 0;
        var oldTokenCalls = 0;
        var freshTokenCalls = 0;
        var store = new TestConnectorStore();
        var tenantId = Guid.NewGuid();
        var tokenCache = new ConnectorTokenCache(TimeProvider.System);
        store.OnSave = () => tokenCache.Invalidate("GoogleHealth", tenantId);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                var token = ++tokenCalls == 1 ? "cached" : "refreshed";
                return Json($$"""{"access_token":"{{token}}","refresh_token":"{{token}}-refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}} {{GoogleHealthClient.SleepScope}} {{GoogleHealthClient.NutritionScope}}"}""");
            }
            if (request.RequestUri.AbsolutePath == "/v1/userinfo") return Json("{\"sub\":\"account\"}");
            if (request.Headers.Authorization?.Parameter == "cached")
                return ++oldTokenCalls == 1 ? Json("{\"dataPoints\":[{},{}]}") : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            Assert.Equal("refreshed", request.Headers.Authorization?.Parameter);
            freshTokenCalls++;
            return Json("{\"dataPoints\":[{}]}");
        });
        var service = Service(store, handler, tenantId, tokenCache: tokenCache);
        await ConnectAsync(service);
        if (expireCachedToken) tokenCache.Invalidate("GoogleHealth", tenantId);

        var preview = await service.PreviewAsync(Guid.NewGuid(), default);

        Assert.Equal(2, tokenCalls);
        var supportedCount = GoogleHealthClient.Capabilities.Count(capability => capability.Supported);
        Assert.Equal(expireCachedToken ? 0 : supportedCount, oldTokenCalls);
        Assert.Equal(supportedCount, freshTokenCalls);
        Assert.All(SupportedTypes(preview), item =>
        {
            Assert.Equal(1, item.Count);
            Assert.Null(item.ErrorCode);
        });
        Assert.Equal("refreshed-refresh", store.Secrets["refreshToken"]);
        var status = await service.StatusAsync(default);
        Assert.True(status.Connected);
        await service.PreviewAsync(Guid.NewGuid(), default);
        Assert.Equal(2, tokenCalls);
        Assert.Equal(expireCachedToken ? 0 : supportedCount, oldTokenCalls);
    }

    [Fact]
    public async Task Preview_requires_reconnection_only_after_the_refreshed_token_is_rejected()
    {
        var tokenCalls = 0;
        var inventoryCalls = 0;
        var store = new TestConnectorStore();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
                return Json($$"""{"access_token":"access-{{++tokenCalls}}","refresh_token":"refresh-{{tokenCalls}}","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}} {{GoogleHealthClient.SleepScope}} {{GoogleHealthClient.NutritionScope}}"}""");
            if (request.RequestUri.AbsolutePath == "/v1/userinfo") return Json("{\"sub\":\"account\"}");
            inventoryCalls++;
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);
        var accountKey = store.Secrets["accountKey"];

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => service.PreviewAsync(Guid.NewGuid(), default));

        Assert.Equal("reconnect_required", error.Message);
        Assert.Equal(2, tokenCalls);
        var supportedCount = GoogleHealthClient.Capabilities.Count(capability => capability.Supported);
        Assert.Equal(supportedCount * 2, inventoryCalls);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
        Assert.Equal(accountKey, store.Secrets["accountKey"]);
        var status = await service.StatusAsync(default);
        Assert.False(status.Connected);
        Assert.Equal("reconnect_required", status.ErrorCode);
        Assert.False((await store.Configurations.GetConfigurationAsync("GoogleHealth"))!.IsHealthy);
        await Assert.ThrowsAsync<GoogleHealthException>(() => service.PreviewAsync(Guid.NewGuid(), default));
        Assert.Equal(2, tokenCalls);
        Assert.Equal(supportedCount * 2, inventoryCalls);
    }

    [Fact]
    public async Task Preview_cancellation_during_token_recovery_preserves_the_session_and_releases_the_gate()
    {
        using var cancellation = new CancellationTokenSource();
        var tokenCalls = 0;
        var store = new TestConnectorStore();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                if (++tokenCalls == 2)
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException(cancellation.Token);
                }
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}""");
            }
            if (request.RequestUri.AbsolutePath == "/v1/userinfo") return Json("{\"sub\":\"account\"}");
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var service = Service(store, handler, tenant, coordinator);
        await ConnectAsync(service);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PreviewAsync(Guid.NewGuid(), cancellation.Token));

        Assert.Equal(2, tokenCalls);
        Assert.Equal("refresh", store.Secrets["refreshToken"]);
        Assert.True((await service.StatusAsync(default)).Connected);
        await using var released = await coordinator.AcquireAsync(tenant, default, TimeSpan.Zero);
        Assert.NotNull(released);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "google_unavailable")]
    public async Task Preview_keeps_non_token_failures_per_capability(HttpStatusCode responseStatus, string expectedError)
    {
        var tokenCalls = 0;
        var store = new TestConnectorStore();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                tokenCalls++;
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}} {{GoogleHealthClient.SleepScope}} {{GoogleHealthClient.NutritionScope}}"}""");
            }
            if (request.RequestUri.AbsolutePath == "/v1/userinfo") return Json("{\"sub\":\"account\"}");
            return new HttpResponseMessage(responseStatus);
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);

        var preview = await service.PreviewAsync(Guid.NewGuid(), default);

        Assert.Equal(1, tokenCalls);
        Assert.All(SupportedTypes(preview), item =>
        {
            Assert.Equal(expectedError, item.ErrorCode);
            Assert.Equal(GoogleHealthTypeState.ReadFailed, item.State);
        });
        Assert.Equal("refresh", store.Secrets["refreshToken"]);
        Assert.True((await service.StatusAsync(default)).Connected);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant", "reconnect_required", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable", "google_unavailable", true)]
    public async Task Preview_refresh_failure_distinguishes_revoked_session_from_temporary_failure(
        HttpStatusCode responseStatus, string providerError, string expectedError, bool connected)
    {
        var tokenCalls = 0;
        var store = new TestConnectorStore();
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                if (++tokenCalls == 2)
                    return new HttpResponseMessage(responseStatus)
                    {
                        Content = new StringContent($$"""{"error":"{{providerError}}"}""", Encoding.UTF8, "application/json")
                    };
                return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}""");
            }
            if (request.RequestUri.AbsolutePath == "/v1/userinfo") return Json("{\"sub\":\"account\"}");
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => service.PreviewAsync(Guid.NewGuid(), default));

        Assert.Equal(expectedError, error.Message);
        Assert.Equal(2, tokenCalls);
        Assert.Equal(connected, (await service.StatusAsync(default)).Connected);
        Assert.Equal(connected, store.Secrets.ContainsKey("refreshToken"));
    }

    [Fact]
    public async Task Writer_uses_native_health_tables_without_deleting_on_an_empty_response()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        db.TenantId = tenantId;
        db.Tenants.Add(new TenantEntity
        {
            Id = tenantId,
            Slug = "synthetic",
            DisplayName = "Synthetic",
            IsActive = true
        });
        var timestamp = DateTime.UtcNow.AddHours(-1);
        db.HeartRates.Add(new HeartRateEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Bpm = 60,
            DataSource = GoogleHealthReadingWriter.Source,
            SyncIdentifier = "old-heart"
        });
        db.BodyWeights.Add(new BodyWeightEntity
        {
            Id = Guid.CreateVersion7(),
            Mills = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds(),
            WeightKg = 70,
            DataSource = GoogleHealthReadingWriter.Source,
            SyncIdentifier = "old-weight"
        });
        db.StepCounts.Add(new StepCountEntity
        {
            Id = Guid.CreateVersion7(),
            Timestamp = timestamp,
            Metric = 123,
            DataSource = GoogleHealthReadingWriter.Source,
            SyncIdentifier = "old-steps"
        });
        db.SleepSessions.Add(new SleepSessionEntity
        {
            Id = Guid.CreateVersion7(),
            StartTime = timestamp.AddHours(-8),
            EndTime = timestamp,
            Source = "Google",
            SourceApp = "Google Health",
            OriginalId = "old-sleep"
        });
        await db.SaveChangesAsync();
        var writer = new GoogleHealthReadingWriter(
            Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(),
            TimeProvider.System,
            NullLogger<GoogleHealthReadingWriter>.Instance);

        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var to = DateTimeOffset.UtcNow;
        await writer.WriteAsync([], [], 2, WriteOrigin.Live, default);
        var run = await writer.BeginReconciliationAsync(["weight", "steps", "heart-rate", "sleep"], from, to, default);
        foreach (var type in new[] { "weight", "steps", "heart-rate", "sleep" })
            await writer.StageReconciliationIdsAsync(run, type, ["", " "], default);
        await writer.CompleteReconciliationAsync(run, default);

        Assert.Single(await db.HeartRates.AsNoTracking().ToListAsync());
        Assert.Single(await db.BodyWeights.AsNoTracking().ToListAsync());
        Assert.Single(await db.StepCounts.AsNoTracking().ToListAsync());
        Assert.Single(await db.SleepSessions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Writer_skips_manually_deleted_sleep_and_continues_the_import()
    {
        await using var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        var deleted = new SleepSession { Id = "deleted", EndTime = DateTime.UtcNow };
        var next = new SleepSession { Id = "next", EndTime = deleted.EndTime };
        var sleep = new Mock<ISleepService>();
        sleep.Setup(service => service.UpsertSessionAsync(deleted, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RecreationBlockedException("sleep session", "deleted"));
        sleep.Setup(service => service.UpsertSessionAsync(next, It.IsAny<CancellationToken>()))
            .ReturnsAsync(next);
        var writer = new GoogleHealthReadingWriter(Mock.Of<IHeartRateService>(), Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), sleep.Object, Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);

        await writer.WriteAsync([], [deleted, next], 2, WriteOrigin.Live, default);

        sleep.Verify(service => service.UpsertSessionAsync(next, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Writer_uses_the_configured_batch_size_for_native_history_writes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var heartRates = new Mock<IHeartRateService>();
        var batches = new List<HeartRate[]>();
        heartRates.Setup(service => service.CreateHeartRatesAsync(
                It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<HeartRate>, WriteOrigin, CancellationToken>((items, _, _) => batches.Add(items.ToArray()))
            .ReturnsAsync([]);
        var writer = new GoogleHealthReadingWriter(
            heartRates.Object, Mock.Of<IStepCountService>(), Mock.Of<IBodyWeightService>(),
            Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var readings = Enumerable.Range(0, 5).Select(index => new GoogleHealthReading
        {
            DataType = "heart-rate",
            Mills = index,
            Value = 60 + index
        }).ToArray();

        await writer.WriteAsync(readings, [], 2, WriteOrigin.Live, default);

        Assert.Equal([2, 2, 1], batches.Select(batch => batch.Length));
    }

    [Fact]
    public async Task Writer_quarantines_a_single_malformed_reading_without_failing_the_batch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var heartRates = new Mock<IHeartRateService>();
        var batches = new List<HeartRate[]>();
        heartRates.Setup(service => service.CreateHeartRatesAsync(
                It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<HeartRate>, WriteOrigin, CancellationToken>((items, _, _) => batches.Add(items.ToArray()))
            .ReturnsAsync([]);
        var writer = new GoogleHealthReadingWriter(
            heartRates.Object, Mock.Of<IStepCountService>(), Mock.Of<IBodyWeightService>(),
            Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var readings = new[]
        {
            new GoogleHealthReading { DataType = "heart-rate", Mills = 1, Value = 60 },
            // Out of int range: must be quarantined, not thrown, so the other reading still lands.
            new GoogleHealthReading { DataType = "heart-rate", Mills = 2, Value = (decimal)int.MaxValue + 1 },
            new GoogleHealthReading { DataType = "heart-rate", Mills = 3, Value = 70 },
        };

        await writer.WriteAsync(readings, [], 10, WriteOrigin.Live, default);

        Assert.Equal(2, Assert.Single(batches).Length);
        Assert.Equal([60, 70], batches.Single().Select(record => record.Bpm));
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task Writer_stores_every_reading_type_under_the_origin_it_is_given(WriteOrigin origin)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new NocturneDbContext(
            new DbContextOptionsBuilder<NocturneDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var heartRates = new Mock<IHeartRateService>();
        var stepCounts = new Mock<IStepCountService>();
        var bodyWeights = new Mock<IBodyWeightService>();
        var writer = new GoogleHealthReadingWriter(
            heartRates.Object, stepCounts.Object, bodyWeights.Object,
            Mock.Of<ISleepService>(), Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db), TenantOf(db), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);
        var readings = new[]
        {
            new GoogleHealthReading { DataType = "heart-rate", Mills = 1, Value = 60 },
            new GoogleHealthReading { DataType = "steps", Mills = 2, Value = 100 },
            new GoogleHealthReading { DataType = "weight", Mills = 3, Value = 70 },
        };

        await writer.WriteAsync(readings, [], 10, origin, default);

        heartRates.Verify(s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), origin, It.IsAny<CancellationToken>()), Times.Once);
        stepCounts.Verify(s => s.CreateStepCountsAsync(It.IsAny<IEnumerable<StepCount>>(), origin, It.IsAny<CancellationToken>()), Times.Once);
        bodyWeights.Verify(s => s.CreateBodyWeightsAsync(It.IsAny<IEnumerable<BodyWeight>>(), origin, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sync_endpoint_maps_network_failure_to_problem_details()
    {
        var controller = new GoogleHealthController(new ThrowingGoogleHealthService(), Microsoft.Extensions.Options.Options.Create(new BaseDomainOptions()));

        var result = await controller.SyncGoogleHealth(default);

        var response = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(502, response.StatusCode);
        Assert.Equal("google_unavailable", Assert.IsType<ProblemDetails>(response.Value).Detail);
    }

    [Theory]
    [InlineData("rate_limited", 429)]
    [InlineData("google_unavailable", 502)]
    [InlineData("configure_first", 400)]
    public async Task Sync_endpoint_preserves_provider_error_codes_and_retryable_status(string code, int status)
    {
        var controller = new GoogleHealthController(new ThrowingGoogleHealthService(new GoogleHealthException(code)), Microsoft.Extensions.Options.Options.Create(new BaseDomainOptions()));

        var result = await controller.SyncGoogleHealth(default);

        var response = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, Assert.IsType<ProblemDetails>(response.Value).Detail);
    }

    [Theory]
    [InlineData("rate_limited", 29.2, 429, "30")]
    [InlineData("google_unavailable", 30, 502, null)]
    public async Task Only_a_rate_limit_tells_the_caller_when_to_retry(
        string code, double retryAfterSeconds, int status, string? retryAfter)
    {
        var controller = new GoogleHealthController(
            new ThrowingGoogleHealthService(new GoogleHealthException(code, TimeSpan.FromSeconds(retryAfterSeconds))),
            Microsoft.Extensions.Options.Options.Create(new BaseDomainOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

        var result = await controller.SyncGoogleHealth(default);

        Assert.Equal(status, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(retryAfter, controller.Response.Headers.TryGetValue("Retry-After", out var header) ? header.ToString() : null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_import_reports_rejection_when_another_import_is_active(bool scheduled)
    {
        var tenant = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json("""{"sub":"account"}"""),
            _ => Json("{}")
        }), tenant, coordinator);
        await ConnectAsync(service);
        var options = Options();
        options.PreviewOnly = false;
        await service.SaveAsync(options, Guid.NewGuid(), default);
        await using var operation = scheduled ? await coordinator.AcquireAsync(tenant, default) : null;
        if (!scheduled) await service.QueueSyncAsync(default);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => service.QueueSyncAsync(default));

        Assert.Equal("already_running", error.Message);
        Assert.Equal("sync_queue", error.Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_and_purge_cancel_queued_work_before_reconnect(bool purge)
    {
        var tenantId = Guid.NewGuid();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json("""{"sub":"account"}"""),
            _ => Json("{}")
        }), tenantId, coordinator);
        await ConnectAsync(service);
        if (purge) await service.DisconnectAsync(Guid.NewGuid(), default);
        Assert.True(await coordinator.QueueAsync(tenantId, 1, default));
        Assert.True((await service.StatusAsync(default)).IsSyncing);

        if (purge) await service.PurgeAsync(Guid.NewGuid(), default);
        else await service.DisconnectAsync(Guid.NewGuid(), default);

        Assert.False((await service.StatusAsync(default)).IsSyncing);
        Assert.False(await coordinator.StartQueuedAsync(tenantId, default));
        await ConnectAsync(service);
        Assert.True((await service.StatusAsync(default)).Connected);
        Assert.False((await service.StatusAsync(default)).IsSyncing);
        Assert.False(await coordinator.StartQueuedAsync(tenantId, default));
    }

    [Fact]
    public async Task An_instance_without_a_client_is_unavailable_and_refuses_google_calls()
    {
        var store = new TestConnectorStore();
        var handler = new StubHandler(_ => throw new InvalidOperationException("Google must not be called."));
        var service = Service(store, handler, Guid.NewGuid(), platform: new GoogleHealthPlatformOptions());
        await service.SaveAsync(Options(), Guid.NewGuid(), default);

        Assert.False((await service.StatusAsync(default)).Available);
        foreach (var call in new Func<Task>[]
                 {
                     () => service.StartAsync(Guid.NewGuid(), null, default),
                     () => service.PreviewAsync(Guid.NewGuid(), default),
                     () => service.QueueSyncAsync(default)
                 })
            Assert.Equal("platform_not_configured", (await Assert.ThrowsAsync<GoogleHealthException>(call)).Message);
    }

    [Fact]
    public async Task Sign_in_uses_the_instance_client_and_a_state_that_routes_to_the_starting_tenant()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var subject = Guid.NewGuid();
        await service.SaveAsync(Options(), subject, default);

        var query = QueryHelpers.ParseQuery(new Uri((await service.StartAsync(subject, "alice", default)).Url).Query);

        Assert.True((await service.StatusAsync(default)).Available);
        Assert.Equal("synthetic.apps.googleusercontent.com", query["client_id"]);
        Assert.Equal(Platform().RedirectUri, query["redirect_uri"]);
        Assert.Equal("alice", OAuthState.TryReadTenantSlug(query["state"]));
    }

    [Fact]
    public async Task A_state_this_instance_issued_for_another_flow_does_not_complete_the_sign_in()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var subject = Guid.NewGuid();
        await service.SaveAsync(Options(), subject, default);
        await service.StartAsync(subject, "alice", default);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => service.CompleteAsync(new GoogleHealthCallback
        {
            State = OAuthState.Protect("alice", DateTimeOffset.UtcNow.AddMinutes(10)),
            Code = "code"
        }, subject, default));

        Assert.Equal("expired_signin", error.Message);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
    }

    [Fact]
    public async Task The_session_records_its_client_and_a_rotated_instance_client_requires_reconnection()
    {
        var tokenCalls = 0;
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access-{{++tokenCalls}}","refresh_token":"refresh","expires_in":1,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            "/revoke" => Revoked(request, revoked),
            _ => Json("{}")
        });
        await ConnectAsync(Service(store, handler, Guid.NewGuid()));
        Assert.Equal("synthetic.apps.googleusercontent.com", store.Secrets["clientId"]);
        Assert.Equal(1, tokenCalls);

        var rotated = Service(store, handler, Guid.NewGuid(), platform: Platform("rotated.apps.googleusercontent.com"));
        var status = await rotated.StatusAsync(default);
        Assert.False(status.Connected);
        Assert.Equal("client_changed", status.ErrorCode);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => rotated.PreviewAsync(Guid.NewGuid(), default));

        Assert.Equal("client_changed", error.Message);
        Assert.Equal(1, tokenCalls);
        Assert.Equal(["token=refresh"], revoked);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
        Assert.Equal("client_changed", (await rotated.StatusAsync(default)).ErrorCode);
    }

    [Fact]
    public async Task A_session_from_a_former_client_does_not_block_connecting_again()
    {
        var refreshTokens = 0;
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh-{{++refreshTokens}}","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            "/revoke" => Revoked(request, revoked),
            _ => Json("{}")
        });
        await ConnectAsync(Service(store, handler, Guid.NewGuid()));

        await ConnectAsync(Service(store, handler, Guid.NewGuid(), platform: Platform("rotated.apps.googleusercontent.com")));

        Assert.Equal("rotated.apps.googleusercontent.com", store.Secrets["clientId"]);
        Assert.Equal(["token=refresh-1"], revoked);
        Assert.Equal("refresh-2", store.Secrets["refreshToken"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaving_a_connection_drops_a_former_tenant_client_secret(bool purge)
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        store.SetConfiguration("""{"clientId":"synthetic.apps.googleusercontent.com","callbackUrl":"https://tenant.example/settings/connectors/google-health/callback"}""");
        await store.Configurations.SaveSecretsAsync("GoogleHealth", new Dictionary<string, string>
        {
            ["refreshToken"] = "refresh",
            ["clientSecret"] = "tenant-secret"
        }, modifiedBy: null, saver: null);

        await service.DisconnectAsync(Guid.NewGuid(), default);
        if (purge) await service.PurgeAsync(Guid.NewGuid(), default);
        await service.SaveAsync(Options(), Guid.NewGuid(), default);

        Assert.False(store.Secrets.ContainsKey("clientSecret"));
        Assert.False(store.Configuration.TryGetProperty("callbackUrl", out _));
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("Enabled")]
    public async Task Saving_options_enables_a_connector_whose_stored_flag_is_off(string spelling)
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        store.SetConfiguration($$"""{"{{spelling}}":false,"callbackUrl":"https://tenant.example/settings/connectors/google-health/callback"}""");

        await service.SaveAsync(Options(), Guid.NewGuid(), default);

        Assert.True(ConnectorEnabledKey.IsEnabled(store.Configuration.GetRawText()));
        Assert.False(store.Configuration.TryGetProperty("callbackUrl", out _));
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("Enabled")]
    public async Task Reconnecting_enables_a_connector_whose_stored_flag_is_off(string spelling)
    {
        var store = new TestConnectorStore();
        var service = Service(store, Google([], _ => "account"), Guid.NewGuid());
        store.SetConfiguration($$"""{"{{spelling}}":false,"lookbackDays":7}""");
        var subject = Guid.NewGuid();

        var authorization = await service.StartAsync(subject, null, default);
        var state = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query)["state"].ToString();
        await service.CompleteAsync(new GoogleHealthCallback { State = state, Code = "code" }, subject, default);

        Assert.True(ConnectorEnabledKey.IsEnabled(store.Configuration.GetRawText()));
    }

    [Fact]
    public async Task A_scan_does_not_outlive_its_session()
    {
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}} {{GoogleHealthClient.ActivityScope}}"}"""),
            "/v1/userinfo" => Json("{\"sub\":\"account\"}"),
            "/revoke" => Json("{}"),
            _ => Json("{\"dataPoints\":[{}]}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);
        await service.PreviewAsync(Guid.NewGuid(), default);
        Assert.True(store.State.Vendor.ContainsKey(GoogleHealthState.Inventory));

        await service.DisconnectAsync(Guid.NewGuid(), default);

        Assert.False(store.State.Vendor.ContainsKey(GoogleHealthState.Inventory));
        Assert.All(SupportedTypes(await service.StatusAsync(default)),
            type => Assert.Equal(GoogleHealthTypeState.NotScanned, type.State));
    }

    [Theory]
    [InlineData(false, true, false, 1, true, GoogleHealthConnectionState.Unavailable)]
    [InlineData(false, false, false, 1, true, GoogleHealthConnectionState.Unavailable)]
    [InlineData(true, false, false, 1, true, GoogleHealthConnectionState.Disconnected)]
    [InlineData(true, true, true, 1, true, GoogleHealthConnectionState.ReviewRequired)]
    [InlineData(true, true, false, 0, true, GoogleHealthConnectionState.NothingSelected)]
    [InlineData(true, true, false, 1, true, GoogleHealthConnectionState.Syncing)]
    [InlineData(true, true, false, 1, false, GoogleHealthConnectionState.Active)]
    public void Connection_state_is_the_first_lifecycle_stage_that_applies_whatever_the_error(
        bool available, bool connected, bool previewRequired, int selected, bool syncing,
        GoogleHealthConnectionState expected)
    {
        var status = new GoogleHealthStatus
        {
            Available = available,
            Connected = connected,
            PreviewRequired = previewRequired,
            SelectedTypes = selected == 0 ? [] : ["steps"],
            ErrorCode = "partial_consent"
        };

        Assert.Equal(expected, GoogleHealthService.ConnectionState(status, syncing));
    }

    private static string AllScopes => "openid " + string.Join(' ', GoogleHealthClient.SupportedScopes);

    [Fact]
    public async Task A_sign_in_over_a_grant_without_meal_access_adds_it_without_a_disconnect()
    {
        var scope = $"openid {GoogleHealthClient.MetricsScope}";
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{scope}}"}"""),
            "/v1/userinfo" => Json("""{"sub":"account-1"}"""),
            "/revoke" => Revoked(request, revoked),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);
        // A grant made before Nocturne asked for meal access.
        store.State.Vendor.Remove(GoogleHealthState.AskedScopes);
        var before = await service.StatusAsync(default);
        Assert.True(before.AccessMissing);
        Assert.False(before.AccessDeclined, "a scope no sign-in asked for was not declined");
        store.State.Resume[GoogleHealthState.LastSyncedTo] = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.BackfillCursor] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        scope = AllScopes;

        await ConnectAsync(service);

        Assert.Empty(revoked);
        Assert.Contains(GoogleHealthClient.NutritionScope, store.Secrets["grantedScopes"]);
        Assert.False((await service.StatusAsync(default)).AccessMissing);
        Assert.False(store.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.False(store.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    [Fact]
    public async Task Access_the_person_declined_at_sign_in_is_not_asked_for_again_but_can_still_be_given()
    {
        var scope = $"openid {GoogleHealthClient.MetricsScope}";
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{scope}}"}"""),
            "/v1/userinfo" => Json("""{"sub":"account-1"}"""),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());

        await ConnectAsync(service);

        var status = await service.StatusAsync(default);
        Assert.True(status.Connected);
        Assert.False(status.AccessMissing);
        Assert.True(status.AccessDeclined);

        scope = AllScopes;
        await ConnectAsync(service);

        status = await service.StatusAsync(default);
        Assert.Contains(GoogleHealthClient.NutritionScope, store.Secrets["grantedScopes"]);
        Assert.False(status.AccessMissing);
        Assert.False(status.AccessDeclined);
    }

    [Fact]
    public async Task A_save_that_does_not_name_the_carbs_choice_keeps_the_saved_one()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var subject = Guid.NewGuid();
        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = true }, subject, default);

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"] }, subject, default);

        Assert.True((await service.StatusAsync(default)).NutritionAsCarbs);
    }

    [Fact]
    public async Task Meals_reach_the_loop_only_when_the_person_turns_it_on_and_turning_it_off_holds_what_was_served()
    {
        var store = new TestConnectorStore();
        var writer = new Mock<IGoogleHealthReadingWriter>();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid(), writer: writer.Object);
        var subject = Guid.NewGuid();

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = true }, subject, default);
        Assert.False((await service.StatusAsync(default)).NutritionToLoops);

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionToLoops = true }, subject, default);
        Assert.True((await service.StatusAsync(default)).NutritionToLoops);
        writer.Verify(w => w.HoldServedNutritionAsync(It.IsAny<CancellationToken>()), Times.Never);

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionToLoops = false }, subject, default);

        Assert.False((await service.StatusAsync(default)).NutritionToLoops);
        Assert.True((await service.StatusAsync(default)).NutritionAsCarbs);
        writer.Verify(w => w.HoldServedNutritionAsync(It.IsAny<CancellationToken>()), Times.Once);
        writer.Verify(w => w.EnforceNutritionFormAsync(true, false, It.IsAny<CancellationToken>()), Times.Once,
            "a sync in another process may have served a meal between the hold and the save");

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = false }, subject, default);

        writer.Verify(w => w.EnforceNutritionFormAsync(false, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Meals_never_reach_the_loop_without_counting_meals_as_carbs()
    {
        var store = new TestConnectorStore();
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid());
        var subject = Guid.NewGuid();
        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = true, NutritionToLoops = true }, subject, default);

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = false }, subject, default);
        Assert.False((await service.StatusAsync(default)).NutritionToLoops);

        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionToLoops = true }, subject, default);
        Assert.False((await service.StatusAsync(default)).NutritionToLoops);
    }

    [Fact]
    public async Task A_carbs_switch_that_fails_part_way_keeps_the_saved_form_and_reads_the_history_again()
    {
        var store = new TestConnectorStore();
        var writer = new Mock<IGoogleHealthReadingWriter>();
        writer.Setup(w => w.SwitchNutritionFormAsync(false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the database went away"));
        var service = Service(store, new StubHandler(_ => Json("{}")), Guid.NewGuid(), writer: writer.Object);
        var subject = Guid.NewGuid();
        await service.SaveAsync(new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = true }, subject, default);
        store.State.Resume[GoogleHealthState.LastSyncedTo] = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);
        store.State.Resume[GoogleHealthState.BackfillCursor] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(
            new GoogleHealthOptions { DataTypes = ["nutrition-log"], NutritionAsCarbs = false }, subject, default));

        Assert.True((await service.StatusAsync(default)).NutritionAsCarbs);
        Assert.False(store.State.Resume.ContainsKey(GoogleHealthState.LastSyncedTo));
        Assert.False(store.State.Resume.ContainsKey(GoogleHealthState.BackfillCursor));
    }

    [Fact]
    public async Task A_sign_in_over_a_grant_with_every_access_still_asks_for_a_disconnect()
    {
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"{{AllScopes}}"}"""),
            "/v1/userinfo" => Json("""{"sub":"account-1"}"""),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => service.StartAsync(Guid.NewGuid(), null, default));

        Assert.Equal("disconnect_first", error.Message);
    }

    [Fact]
    public async Task Adding_access_from_another_google_account_is_refused_its_grant_revoked_and_the_stored_one_kept()
    {
        var accounts = 0;
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh-{{accounts + 1}}","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json($$"""{"sub":"account-{{++accounts}}"}"""),
            "/revoke" => Revoked(request, revoked),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);
        store.State.Vendor[GoogleHealthState.FailedTypes] =
            GoogleHealthFailedTypes.Of(ConnectorSyncReason.GoogleHealthAccountMismatch, ["steps"])!;

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(service));

        Assert.Equal("account_mismatch", error.Message);
        Assert.False(store.State.Vendor.ContainsKey(GoogleHealthState.FailedTypes));
        Assert.Equal("refresh-1", store.Secrets["refreshToken"]);
        Assert.Contains(revoked, body => body.Contains("refresh-2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_different_google_account_is_refused_even_when_its_token_cannot_be_revoked()
    {
        var accounts = 0;
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json($$"""{"sub":"account-{{++accounts}}"}"""),
            "/revoke" => throw new HttpRequestException("unreachable"),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid());
        await ConnectAsync(service);
        await service.DisconnectAsync(Guid.NewGuid(), default);

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(service));

        Assert.Equal("account_mismatch", error.Message);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
    }

    private async Task<(GoogleHealthService Service, InMemoryGoogleHealthGrantHolders Holders)> ServiceRefusingASecondAccountAsync(
        List<string>? revoked = null, TestConnectorStore? store = null)
    {
        store ??= new TestConnectorStore();
        var accounts = 0;
        var holders = new InMemoryGoogleHealthGrantHolders();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => Json($$"""{"sub":"account-{{store.ArmSecretsReadFailureOnAccount(++accounts)}}"}"""),
            "/revoke" => Revoked(request, revoked ?? []),
            _ => Json("{}")
        });
        var service = Service(store, handler, Guid.NewGuid(), holders: holders);
        await ConnectAsync(service);
        await service.DisconnectAsync(Guid.NewGuid(), default);
        return (service, holders);
    }

    [Fact]
    public async Task A_failed_release_of_the_hold_on_an_unstored_grant_does_not_hide_why_the_sign_in_was_refused()
    {
        var (service, holders) = await ServiceRefusingASecondAccountAsync();
        holders.ReleaseFailure = new NpgsqlException("connection refused");

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(service));

        Assert.Equal("account_mismatch", error.Message);
    }

    [Fact]
    public async Task A_down_store_behind_the_connectors_view_while_releasing_the_hold_does_not_hide_why_the_sign_in_was_refused()
    {
        var store = new TestConnectorStore();
        var (service, _) = await ServiceRefusingASecondAccountAsync(store: store);
        store.SecretsReadFailure = new ConnectorStoreUnavailableException(
            "connection refused", new NpgsqlException("connection refused"));

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(service));

        Assert.Equal("account_mismatch", error.Message);
    }

    [Fact]
    public async Task A_hold_that_cannot_be_recorded_does_not_keep_an_unstored_grant_live_or_hide_the_refusal()
    {
        var revoked = new List<string>();
        var (service, holders) = await ServiceRefusingASecondAccountAsync(revoked);
        revoked.Clear();
        holders.ReleaseFailure = new GoogleHealthGrantHolderNotRecordedException(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(service));

        Assert.Equal("account_mismatch", error.Message);
        Assert.Single(revoked);
    }

    [Theory]
    [InlineData(typeof(NullReferenceException))]
    [InlineData(typeof(TimeoutException))]
    public async Task A_defect_releasing_the_hold_on_an_unstored_grant_reaches_the_caller(Type defect)
    {
        var (service, holders) = await ServiceRefusingASecondAccountAsync();
        holders.ReleaseFailure = (Exception)Activator.CreateInstance(defect)!;

        await Assert.ThrowsAsync(defect, () => ConnectAsync(service));
    }

    [Fact]
    public async Task A_grant_the_cancelled_callback_never_stored_is_revoked()
    {
        using var cancellation = new CancellationTokenSource();
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var service = Service(store, Google(revoked, lookup => $"account-{lookup}", lookup =>
        {
            if (lookup == 2) cancellation.Cancel();
        }), Guid.NewGuid());
        await ConnectAsync(service);
        await service.DisconnectAsync(Guid.NewGuid(), default);
        revoked.Clear();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectAsync(service, cancellation.Token));

        Assert.Contains(revoked, body => body.Contains("token=refresh-2"));
        Assert.DoesNotContain("refresh-2", store.Secrets.Values);
    }

    [Fact]
    public async Task A_failed_activation_keeps_the_grant_syncing_and_reports_a_warning()
    {
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var service = Service(store, Google(revoked, _ => "account"), Guid.NewGuid(),
            tokenCache: new ThrowingTokenCache(() => new InvalidOperationException("token cache unavailable")));

        await ConnectAsync(service);

        Assert.Empty(revoked);
        Assert.Equal("refresh-1", store.Secrets["refreshToken"]);
        Assert.True(await store.EnabledAsync());
        var status = await service.StatusAsync(default);
        Assert.True(status.Connected);
        Assert.Equal("activation_failed", status.ErrorCode);
        var options = Options();
        options.PreviewOnly = false;
        await service.SaveAsync(options, Guid.NewGuid(), default);
        await service.QueueSyncAsync(default);
        Assert.True((await service.StatusAsync(default)).IsSyncing);
    }

    [Fact]
    public async Task A_failed_activation_health_write_keeps_the_grant_syncing()
    {
        var revoked = new List<string>();
        var store = new TestConnectorStore { FailActivationWrite = true };
        var service = Service(store, Google(revoked, _ => "account"), Guid.NewGuid());

        await ConnectAsync(service);

        Assert.Empty(revoked);
        Assert.Equal("refresh-1", store.Secrets["refreshToken"]);
        Assert.True(await store.EnabledAsync());
        Assert.Equal("activation_failed", (await service.StatusAsync(default)).ErrorCode);
    }

    [Fact]
    public async Task A_cancelled_callback_after_the_grant_is_stored_propagates_and_is_not_an_activation_failure()
    {
        using var cancellation = new CancellationTokenSource();
        var store = new TestConnectorStore();
        var service = Service(store, Google(new List<string>(), _ => "account"), Guid.NewGuid(),
            tokenCache: new ThrowingTokenCache(() =>
            {
                cancellation.Cancel();
                return new OperationCanceledException(cancellation.Token);
            }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectAsync(service, cancellation.Token));

        Assert.Equal("refresh-1", store.Secrets["refreshToken"]);
        Assert.NotEqual("activation_failed", (await service.StatusAsync(default)).ErrorCode);
    }

    [Fact]
    public async Task Disconnecting_one_tenant_leaves_the_grant_another_tenant_holds_for_the_same_account()
    {
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        var google = Google(revoked, _ => "shared-account");
        var first = Service(new TestConnectorStore(), google, Guid.NewGuid(), holders: holders);
        var secondStore = new TestConnectorStore();
        var second = Service(secondStore, google, Guid.NewGuid(), holders: holders);
        await ConnectAsync(first);
        await ConnectAsync(second);

        await second.DisconnectAsync(Guid.NewGuid(), default);

        Assert.Empty(revoked);
        Assert.False(secondStore.Secrets.ContainsKey("refreshToken"));
        Assert.Null((await second.StatusAsync(default)).ErrorCode);
        Assert.True((await first.StatusAsync(default)).Connected);

        await first.DisconnectAsync(Guid.NewGuid(), default);

        Assert.Equal(["token=refresh-1"], revoked);
        Assert.Empty(holders.Holders);
    }

    [Fact]
    public async Task A_refused_account_is_not_revoked_while_another_tenant_holds_it()
    {
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        var holder = Service(new TestConnectorStore(), Google(revoked, _ => "account-b"), Guid.NewGuid(), holders: holders);
        await ConnectAsync(holder);
        var refusingStore = new TestConnectorStore();
        var refusing = Service(refusingStore, Google(revoked, lookup => lookup == 1 ? "account-a" : "account-b"),
            Guid.NewGuid(), holders: holders);
        await ConnectAsync(refusing);
        await refusing.DisconnectAsync(Guid.NewGuid(), default);
        revoked.Clear();

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(refusing));

        Assert.Equal("account_mismatch", error.Message);
        Assert.Empty(revoked);
        Assert.False(refusingStore.Secrets.ContainsKey("refreshToken"));
    }

    [Fact]
    public async Task A_cancelled_callback_does_not_revoke_a_grant_another_tenant_holds()
    {
        using var cancellation = new CancellationTokenSource();
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        await ConnectAsync(Service(new TestConnectorStore(), Google(revoked, _ => "shared-account"), Guid.NewGuid(), holders: holders));
        var cancelled = Service(new TestConnectorStore(), Google(revoked, _ => "shared-account", _ => cancellation.Cancel()),
            Guid.NewGuid(), holders: holders);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectAsync(cancelled, cancellation.Token));

        Assert.Empty(revoked);
    }

    [Fact]
    public async Task A_sign_in_that_never_stored_its_grant_does_not_keep_holding_the_account()
    {
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        var failedTenant = Guid.NewGuid();
        var failedStore = new TestConnectorStore { FailTokenSaves = true };
        var failed = Service(failedStore, Google(revoked, _ => "shared-account"), failedTenant, holders: holders);
        await Assert.ThrowsAsync<NpgsqlException>(() => ConnectAsync(failed));
        Assert.DoesNotContain(failedTenant, holders.Holders.Keys);
        revoked.Clear();
        var other = Service(new TestConnectorStore(), Google(revoked, _ => "shared-account"), Guid.NewGuid(), holders: holders);
        await ConnectAsync(other);

        await other.DisconnectAsync(Guid.NewGuid(), default);

        Assert.Equal(["token=refresh-1"], revoked);
    }

    [Fact]
    public async Task A_disconnect_that_cannot_tell_who_else_holds_the_account_keeps_the_grant_without_advising_revocation()
    {
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        var service = Service(new TestConnectorStore(), Google(revoked, _ => "account"), Guid.NewGuid(), holders: holders);
        await ConnectAsync(service);
        holders.Readable = false;

        await service.DisconnectAsync(Guid.NewGuid(), default);

        Assert.Empty(revoked);
        var status = await service.StatusAsync(default);
        Assert.False(status.Connected);
        Assert.Null(status.ErrorCode);
    }

    [Fact]
    public async Task A_grant_whose_account_cannot_be_identified_is_not_revoked()
    {
        var revoked = new List<string>();
        var store = new TestConnectorStore();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
            "/v1/userinfo" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") },
            "/revoke" => Revoked(request, revoked),
            _ => Json("{}")
        });

        await Assert.ThrowsAsync<GoogleHealthException>(() => ConnectAsync(Service(store, handler, Guid.NewGuid())));

        Assert.Empty(revoked);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
    }

    [Fact]
    public async Task Leaving_a_former_client_keeps_the_account_another_tenant_holds_on_the_current_client()
    {
        var revoked = new List<string>();
        var holders = new InMemoryGoogleHealthGrantHolders();
        var google = Google(revoked, _ => "shared-account");
        await ConnectAsync(Service(new TestConnectorStore(), google, Guid.NewGuid(), holders: holders));
        var formerStore = new TestConnectorStore();
        var formerTenant = Guid.NewGuid();
        await ConnectAsync(Service(formerStore, google, formerTenant,
            platform: Platform("former.apps.googleusercontent.com"), holders: holders));

        await Service(formerStore, google, formerTenant, holders: holders).StartAsync(Guid.NewGuid(), null, default);

        Assert.Empty(revoked);
        Assert.False(formerStore.Secrets.ContainsKey("refreshToken"));
        Assert.DoesNotContain(formerTenant, holders.Holders.Keys);
    }

    /// <summary>
    /// Google's token, userinfo and revoke endpoints. Each exchange issues the next
    /// <c>refresh-N</c>; <paramref name="onAccountLookup"/> runs before the Nth userinfo answer.
    /// </summary>
    private static AsyncHandler Google(
        List<string> revoked, Func<int, string> accountFor, Action<int>? onAccountLookup = null)
    {
        var exchanges = 0;
        var lookups = 0;
        return new AsyncHandler((request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/token" => Json($$"""{"access_token":"access","refresh_token":"refresh-{{++exchanges}}","expires_in":3600,"token_type":"Bearer","scope":"openid {{GoogleHealthClient.MetricsScope}}"}"""),
                "/v1/userinfo" => UserInfo(++lookups),
                "/revoke" => Revoked(request, revoked),
                _ => Json("{}")
            });
        });

        HttpResponseMessage UserInfo(int lookup)
        {
            onAccountLookup?.Invoke(lookup);
            return Json($$"""{"sub":"{{accountFor(lookup)}}"}""");
        }
    }

    private static HttpResponseMessage Revoked(HttpRequestMessage request, List<string> revoked)
    {
        revoked.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return Json("{}");
    }

    private static async Task ConnectAsync(GoogleHealthService service, CancellationToken callbackCancellation = default)
    {
        var subject = Guid.NewGuid();
        await service.SaveAsync(Options(), subject, default);
        var authorization = await service.StartAsync(subject, null, default);
        var state = QueryHelpers.ParseQuery(new Uri(authorization.Url).Query)["state"].ToString();
        await service.CompleteAsync(new GoogleHealthCallback { State = state, Code = "code" }, subject, callbackCancellation);
    }

    [Fact]
    public async Task Disconnect_interrupts_preview_and_survives_browser_cancellation_before_google_revocation()
    {
        // Every step waits on a signal; this only fails a hang, and a CI runner collecting coverage across
        // the unit assemblies at once can stall the thread pool for seconds.
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/token": return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"openid {{GoogleHealthClient.MetricsScope}}"}""");
                case "/v1/userinfo": return Json("""{"sub":"account"}""");
                case "/revoke":
                    revoking.TrySetResult();
                    await releaseRevoke.Task.WaitAsync(ct);
                    return Json("{}");
                default:
                    scanning.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, ct); }
                    catch (OperationCanceledException) { scanCancelled.TrySetResult(); throw; }
                    return Json("{}");
            }
        });
        var store = new TestConnectorStore();
        var coordinator = InMemoryGoogleHealthCoordinator.Create();
        var tenant = Guid.NewGuid();
        var service = Service(store, handler, tenant, coordinator, revokeTimeout: Eventually.DefaultPatience);
        await ConnectAsync(service);
        var preview = service.PreviewAsync(Guid.NewGuid(), default);
        await scanning.Task.WaitAsync(Eventually.DefaultPatience);
        using var browser = new CancellationTokenSource();
        var disconnect = service.DisconnectAsync(Guid.NewGuid(), browser.Token);
        browser.Cancel();
        var recoveredDisconnect = service.DisconnectAsync(Guid.NewGuid(), default);
        var requestId = (await coordinator.DisconnectRequestAsync(tenant, default))!.RequestId;
        try
        {
            await revoking.Task.WaitAsync(Eventually.DefaultPatience);
            await scanCancelled.Task.WaitAsync(Eventually.DefaultPatience);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preview);
            var status = await service.StatusAsync(default);
            Assert.False(status.Connected);
            Assert.True(status.IsDisconnecting);
            Assert.False(await store.EnabledAsync());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PreviewAsync(Guid.NewGuid(), default));
        }
        finally { releaseRevoke.TrySetResult(); }
        await disconnect.WaitAsync(Eventually.DefaultPatience);
        await recoveredDisconnect.WaitAsync(Eventually.DefaultPatience);
        Assert.False((await service.StatusAsync(default)).IsDisconnecting);
        Assert.False(store.Secrets.ContainsKey("refreshToken"));
        Assert.True(store.Secrets.ContainsKey("accountKey"));
        await ConnectAsync(service);
        await service.ResumeDisconnectAsync(Guid.NewGuid(), requestId);
        Assert.True((await service.StatusAsync(default)).Connected);
    }

    [Fact]
    public async Task A_disconnect_whose_revocation_outlasts_the_timeout_advises_revoking_in_google()
    {
        var time = new FakeTimeProvider();
        var revoking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/token": return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"openid {{GoogleHealthClient.MetricsScope}}"}""");
                case "/v1/userinfo": return Json("""{"sub":"account"}""");
                case "/revoke":
                    revoking.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return Json("{}");
                default: return Json("{}");
            }
        });
        var service = Service(new TestConnectorStore(), handler, Guid.NewGuid(), time: time, revokeTimeout: TimeSpan.FromMinutes(5));
        await ConnectAsync(service);

        var disconnect = service.DisconnectAsync(Guid.NewGuid(), default);
        await revoking.Task.WaitAsync(Eventually.DefaultPatience);
        Assert.False(disconnect.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(5));
        await disconnect.WaitAsync(Eventually.DefaultPatience);

        var status = await service.StatusAsync(default);
        Assert.False(status.Connected);
        Assert.Equal("revoke_in_google", status.ErrorCode);
    }

    [Fact]
    public async Task A_preview_that_outlasts_its_timeout_reports_google_unavailable()
    {
        var time = new FakeTimeProvider();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncHandler(async (request, ct) =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/token": return Json($$"""{"access_token":"access","refresh_token":"refresh","expires_in":3600,"scope":"openid {{GoogleHealthClient.MetricsScope}}"}""");
                case "/v1/userinfo": return Json("""{"sub":"account"}""");
                default:
                    reading.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return Json("{}");
            }
        });
        var service = Service(new TestConnectorStore(), handler, Guid.NewGuid(), time: time);
        await ConnectAsync(service);

        var preview = service.PreviewAsync(Guid.NewGuid(), default);
        await reading.Task.WaitAsync(Eventually.DefaultPatience);
        Assert.False(preview.IsCompleted);
        time.Advance(TimeSpan.FromMinutes(3));

        var error = await Assert.ThrowsAsync<GoogleHealthException>(() => preview.WaitAsync(Eventually.DefaultPatience));
        Assert.Equal("google_unavailable", error.Message);
        Assert.Equal("preview_timeout", error.Stage);
    }

    private sealed class ThrowingTokenCache(Func<Exception> failure) : IConnectorTokenCache
    {
        public Task<ConnectorSession?> GetAsync(string connectorName, Guid tenantId) => Task.FromResult<ConnectorSession?>(null);
        public Task SetAsync(string connectorName, Guid tenantId, ConnectorSession session) => throw failure();
        public Task<SemaphoreSlim> GetLockAsync(string connectorName, Guid tenantId) => Task.FromResult(new SemaphoreSlim(1, 1));
        public ConnectorSyncReason? GetSignInFailure(string connectorName, Guid tenantId) => null;
        public void SetSignInFailure(string connectorName, Guid tenantId, ConnectorSyncReason? reason) { }
        public void Invalidate(string connectorName, Guid tenantId) { }
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => responder(request, ct);
    }

    private GoogleHealthService Service(
        TestConnectorStore store,
        HttpMessageHandler handler,
        Guid tenantId,
        GoogleHealthCoordinator? coordinator = null,
        IConnectorTokenCache? tokenCache = null,
        GoogleHealthPlatformOptions? platform = null,
        IGoogleHealthReadingWriter? writer = null,
        Nocturne.Core.Models.V4.BiologicalSex? sex = null,
        IGoogleHealthGrantHolders? holders = null,
        TimeProvider? time = null,
        TimeSpan? revokeTimeout = null)
    {
        var platformOptions = new FixedGoogleHealthPlatformSettings(platform ?? Platform());
        var tenant = SettableTenantAccessor.Resolved(tenantId);
        var http = new HttpClient(handler, false);
        _httpClients.Add(http);
        var oauth = new GoogleHealthAuthTokenProvider(
            http,
            tokenCache ?? new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<GoogleHealthConnectorConfiguration>(null, null, null),
            tenant,
            platformOptions,
            NullLogger<GoogleHealthAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        var patientRecords = new Mock<IPatientRecordRepository>();
        patientRecords.Setup(value => value.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(sex is null ? null : new Nocturne.Core.Models.V4.PatientRecord { Sex = sex });
        return new GoogleHealthService(
            coordinator ?? InMemoryGoogleHealthCoordinator.Create(),
            new GoogleHealthClient(http, timeProvider: TimeProvider.System),
            oauth,
            new GoogleHealthSessionStore(store.Configurations, oauth,
                holders ?? new InMemoryGoogleHealthGrantHolders(), tenant, platformOptions,
                NullLogger<GoogleHealthSessionStore>.Instance, time ?? TimeProvider.System, revokeTimeout),
            store.Configurations,
            store.Loader,
            tenant,
            store.State,
            patientRecords.Object,
            platformOptions,
            OAuthState,
            writer ?? Mock.Of<IGoogleHealthReadingWriter>(),
            time ?? TimeProvider.System,
            NullLogger<GoogleHealthService>.Instance);
    }

    private static IEnumerable<GoogleHealthDataTypeStatus> Types(GoogleHealthStatus status) =>
        status.Categories.SelectMany(category => category.Types);

    private static IEnumerable<GoogleHealthDataTypeStatus> SupportedTypes(GoogleHealthStatus status) =>
        Types(status).Where(type => GoogleHealthClient.SupportedTypes.Contains(type.DataType));

    private static readonly GoogleHealthOAuthState OAuthState = new(new EphemeralDataProtectionProvider());

    private static GoogleHealthPlatformOptions Platform(string clientId = "synthetic.apps.googleusercontent.com") => new()
    {
        ClientId = clientId,
        ClientSecret = "synthetic-secret",
        RedirectUri = "https://example.test:8450" + GoogleHealthPlatformOptions.CallbackPath
    };

    private static GoogleHealthOptions Options() => new() { DataTypes = ["weight"] };

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json")
    };

    private sealed class TestConnectorStore
    {
        private JsonDocument? configuration;
        private Dictionary<string, string> secrets = new(StringComparer.OrdinalIgnoreCase);
        private ConnectorConfigurationResponse? response;
        public Action? OnSave { get; set; }
        public bool FailConfigurationSaves { get; set; }
        public bool FailTokenSaves { get; set; }
        public bool FailActivationWrite { get; set; }
        public Exception? SecretsReadFailure { get; set; }
        public Exception? ConfigurationReadFailure { get; set; }
        private int? secretReadsBeforeFailure;

        /// <summary>
        /// Once the second account is looked up, the read that follows the account check fails with
        /// <see cref="SecretsReadFailure"/>: the session store's read when it releases the hold.
        /// </summary>
        public int ArmSecretsReadFailureOnAccount(int account)
        {
            if (account == 2 && SecretsReadFailure is not null) secretReadsBeforeFailure = 1;
            return account;
        }

        public void FailNextSecretsRead(Exception failure)
        {
            SecretsReadFailure = failure;
            secretReadsBeforeFailure = 0;
        }

        public async Task<bool> EnabledAsync() => (await Loader.LoadForTenantAsync(default)).Enabled;

        public InMemoryConnectorStateStore State { get; } = new();

        public TestConnectorStore()
        {
            var configurations = new Mock<IConnectorConfigurationService>();
            configurations.Setup(value => value.GetConfigurationAsync(
                    "GoogleHealth", It.IsAny<CancellationToken>()))
                .Returns(() => ConfigurationReadFailure is { } failure
                    ? Task.FromException<ConnectorConfigurationResponse?>(failure)
                    : Task.FromResult(response));
            configurations.Setup(value => value.SaveConfigurationAsync(
                    "GoogleHealth", It.IsAny<JsonDocument>(), It.IsAny<string?>(),
                    It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<CancellationToken>()))
                .Callback<string, JsonDocument, string?, IReadOnlyCollection<UnreadableAddress>?, CancellationToken>((_, document, _, _, _) =>
                {
                    if (FailConfigurationSaves) throw new NpgsqlException("configuration store unavailable");
                    Store(ConnectorEnabledKey.CarryOver(
                        document.RootElement.GetRawText(), configuration?.RootElement.GetRawText() ?? "{}"));
                    OnSave?.Invoke();
                })
                .ReturnsAsync(() => new StoredConnectorConfiguration(response!, [], false));
            configurations.Setup(value => value.SetActiveAsync(
                    "GoogleHealth", It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Callback<string, bool, string?, CancellationToken>((_, isActive, _, _) =>
                    Store(ConnectorEnabledKey.With(configuration?.RootElement.GetRawText() ?? "{}", isActive)))
                .Returns(Task.CompletedTask);
            configurations.Setup(value => value.GetSecretsAsync(
                    "GoogleHealth", It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((_, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (secretReadsBeforeFailure-- == 0 && SecretsReadFailure is { } failure)
                    {
                        SecretsReadFailure = null;
                        return Task.FromException<Dictionary<string, string>>(failure);
                    }
                    return Task.FromResult(new Dictionary<string, string>(secrets, StringComparer.OrdinalIgnoreCase));
                });
            void RecordSecrets(Dictionary<string, string> values, CancellationToken ct, bool invalidatesCaches)
            {
                ct.ThrowIfCancellationRequested();
                if (FailTokenSaves && values.ContainsKey("refreshToken"))
                    throw new NpgsqlException("secret store unavailable");
                secrets = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);
                if (invalidatesCaches) OnSave?.Invoke();
            }
            configurations.Setup(value => value.SaveSecretsAsync(
                    "GoogleHealth", It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, Dictionary<string, string>, string?, Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?, CancellationToken>(
                    (_, values, _, _, ct) => RecordSecrets(values, ct, invalidatesCaches: true))
                .ReturnsAsync(new ConnectorSecretsSaveResult());
            configurations.Setup(value => value.SaveRuntimeSecretsAsync(
                    "GoogleHealth", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback<string, IReadOnlyDictionary<string, string>, Dictionary<string, string>, CancellationToken>(
                    (_, _, values, ct) => RecordSecrets(values, ct, invalidatesCaches: false))
                .ReturnsAsync(true);
            configurations.Setup(value => value.UpdateHealthStateAsync(
                    "GoogleHealth", It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                    It.IsAny<string?>(), It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, DateTime?, DateTime?, string?, ConnectorSyncReason?, ConnectorFailedRead?, DateTime?, bool?, CancellationToken>(
                    (_, attempt, success, error, reason, _, errorAt, healthy, _) =>
                    {
                        if (FailActivationWrite && healthy == true) throw new NpgsqlException("health store unavailable");
                        if (response is null) return;
                        if (attempt is not null) response.LastSyncAttempt = attempt;
                        if (success is not null) response.LastSuccessfulSync = success;
                        if (error is not null)
                        {
                            response.LastErrorMessage = error.Length == 0 ? null : error;
                            response.LastErrorReason = error.Length == 0 ? null : reason;
                        }
                        if (errorAt is not null) response.LastErrorAt = errorAt == DateTime.MinValue ? null : errorAt;
                        if (healthy is not null) response.IsHealthy = healthy.Value;
                    })
                .Returns(Task.CompletedTask);
            Configurations = configurations.Object;

            Loader = new GoogleHealthConfigurationLoader(
                new ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>(
                    new ConnectorRegistration<GoogleHealthConnectorConfiguration>(new(), "GoogleHealth"),
                    Configurations,
                    NullLogger<ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>>.Instance,
                    TimeProvider.System),
                new FixedGoogleHealthPlatformSettings(Platform()));
        }

        public IConnectorConfigurationService Configurations { get; }
        public IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> Loader { get; }
        public IReadOnlyDictionary<string, string> Secrets => secrets;
        public JsonElement Configuration => configuration!.RootElement;

        private void Store(string value)
        {
            configuration?.Dispose();
            configuration = JsonDocument.Parse(value);
            response ??= new ConnectorConfigurationResponse { ConnectorName = "GoogleHealth" };
            response.Configuration = configuration;
            response.IsActive = ConnectorEnabledKey.IsEnabled(value);
        }

        public void SetConfiguration(string value)
        {
            configuration?.Dispose();
            configuration = JsonDocument.Parse(value);
            response = new ConnectorConfigurationResponse
            {
                ConnectorName = "GoogleHealth",
                Configuration = configuration,
                IsActive = !configuration.RootElement.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean()
            };
        }
    }

    private sealed class ThrowingGoogleHealthService(Exception? failure = null) : IGoogleHealthService
    {
        public Task<GoogleHealthStatus> StatusAsync(CancellationToken ct) =>
            Task.FromResult(new GoogleHealthStatus());
        public Task SaveAsync(GoogleHealthOptions options, Guid subject, CancellationToken ct) =>
            Task.CompletedTask;
        public Task<GoogleHealthAuthorize> StartAsync(Guid subject, string? tenantSlug, CancellationToken ct) =>
            Task.FromResult(new GoogleHealthAuthorize());
        public Task CompleteAsync(GoogleHealthCallback callback, Guid subject, CancellationToken ct) =>
            Task.CompletedTask;
        public Task DisconnectAsync(Guid subject, CancellationToken ct) => Task.CompletedTask;
        public Task ResumeDisconnectAsync(Guid subject, Guid requestId) => Task.CompletedTask;
        public Task PurgeAsync(Guid subject, CancellationToken ct) => Task.CompletedTask;
        public Task<GoogleHealthStatus> PreviewAsync(Guid subject, CancellationToken ct) =>
            Task.FromResult(new GoogleHealthStatus());
        public Task QueueSyncAsync(CancellationToken ct) =>
            throw failure ?? new HttpRequestException("synthetic");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }

    /// <summary>The tenant <paramref name="db"/> is on, read live, as the writer's scope accessor reads it.</summary>
    private static ITenantAccessor TenantOf(NocturneDbContext db)
    {
        // A mock because the answer is read from the context on each call, and the test repins the context.
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(a => a.TenantId).Returns(() => db.TenantId);
        return tenant.Object;
    }

    /// <summary>A person can start the sync, and what it writes is then still no edit of theirs.</summary>
    [Fact]
    public async Task A_sync_in_a_persons_request_writes_as_the_connector()
    {
        await using var db = TestDbContextFactory.CreateInMemoryContext();
        var actor = new AuditContext { SubjectId = Guid.NewGuid(), AuthType = nameof(Nocturne.Core.Models.Authorization.AuthType.SessionCookie) };
        var writers = new List<bool>();
        var heartRates = new Mock<IHeartRateService>();
        heartRates.Setup(s => s.CreateHeartRatesAsync(It.IsAny<IEnumerable<HeartRate>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => writers.Add(actor.IsSystemWriter())).ReturnsAsync([]);
        var sleep = new Mock<ISleepService>();
        sleep.Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .Callback(() => writers.Add(actor.IsSystemWriter())).ReturnsAsync(new SleepSession());
        var writer = new GoogleHealthReadingWriter(heartRates.Object, Mock.Of<IStepCountService>(),
            Mock.Of<IBodyWeightService>(), sleep.Object, Mock.Of<IFluidIntakeService>(), Nutrition(), Records(db), SleepSessions(db),
            TenantOf(db), actor, TimeProvider.System, NullLogger<GoogleHealthReadingWriter>.Instance);

        await writer.WriteAsync(
            [new GoogleHealthReading { DataType = "heart-rate", Value = 60, OriginalId = "beat" }], [new SleepSession()], 10, WriteOrigin.Live, default);

        Assert.Equal([true, true], writers);
        Assert.True(actor.IsPerson());
    }

    private static HealthRecordTransactions Records(NocturneDbContext db) => new(db.AsFactory(), TimeProvider.System);

    private static GoogleHealthNutritionWriter Nutrition() => new(
        Mock.Of<IConnectorFoodEntryRepository>(), Mock.Of<IConnectorFoodEntryService>(), Mock.Of<IMealMatchingService>(),
        Mock.Of<ICarbIntakeRepository>(r => r.GetWrittenByAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<CarbIntake>>(Array.Empty<CarbIntake>())), Mock.Of<ITreatmentFoodRepository>(), Mock.Of<ITenantOwnerResolver>(),
        Mock.Of<ITenantAccessor>(), new AuditContext(), TimeProvider.System, NullLogger<GoogleHealthNutritionWriter>.Instance);

    private static SleepSessionRepository SleepSessions(NocturneDbContext db) => new(db.AsFactory(), time: TimeProvider.System);
}
