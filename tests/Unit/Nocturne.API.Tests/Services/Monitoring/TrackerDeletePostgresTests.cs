using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// On PostgreSQL under the runtime role and Row Level Security: a tracker and its managed alert rules are deleted
/// together or not at all, and <see cref="TrackerAlertRuleBackfillJob"/> deletes the rules of a tracker that is gone.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerDeletePostgresTests(TrackerDeletePostgresTests.Database database)
    : IClassFixture<TrackerDeletePostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("tracker_delete");

    public enum DeletedFrom
    {
        TheTrackerPage,
        TheSetupHub,
    }

    /// <summary>Fails each statement that deletes from <see cref="Table"/>, after it has run.</summary>
    private sealed class Failure : DbCommandInterceptor
    {
        public string? Table { get; set; }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Check(command);
            return ValueTask.FromResult(result);
        }

        private void Check(DbCommand command)
        {
            if (Table is not null && command.CommandText.Contains($"DELETE FROM {Table}"))
                throw new InvalidOperationException($"injected failure deleting from {Table}");
        }
    }

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Failure _failure = new();
    private FirstTransactionFault? _fault;
    private readonly Mock<IAlertReferenceService> _references = new();
    private readonly Mock<IExcursionTracker> _excursions = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();

    public async Task InitializeAsync()
    {
        await SeedTenantAsync(_tenant);
        _references.Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _excursions.Setup(e => e.ForceCloseAsync(It.IsAny<Guid>(), It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()))
            .Callback((Guid rule, ExcursionCloseReason _, CancellationToken _) => RequireUnlocked(rule));
    }

    /// <summary>The close of an alert writes on a connection of its own, which a row the delete holds would block for good.</summary>
    private void RequireUnlocked(Guid rule)
    {
        using var db = TestContexts.Context(database.AppConnectionString, _tenant);
        db.Database.SqlQueryRaw<Guid>("SELECT id AS \"Value\" FROM alert_rules WHERE id = {0} FOR KEY SHARE NOWAIT", rule)
            .ToList().Should().ContainSingle();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task SeedTenantAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"delete-{tenant:N}", "tracker-delete-test");
    }

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)),
            interceptors: _fault is null ? [_failure] : [_failure, _fault]);

    private INocturneDbContextFactory Contexts(Guid? tenant = null) => new SuppliedContextFactory(() => Context(tenant ?? _tenant));

    private TrackerRepository Trackers() => new(Contexts(), TimeProvider.System);

    private TrackerAlertRuleSyncService Sync(Guid? tenant = null)
    {
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier.Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>())).Returns(RuleScopeClass.Undirected);
        return new TrackerAlertRuleSyncService(
            Contexts(tenant), classifier.Object, _references.Object, Rearms.Unannounced(),
            new AlertRuleRetirement(
                _excursions.Object, Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(),
                Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System, NullLogger<TrackerAlertRuleSyncService>.Instance, AccountLinkRoutes.Off);
    }

    private TrackerService Service() => new(
        Trackers(), Trackers(), _broadcast.Object, Sync(), Mock.Of<IAlertRepository>(), new SettableTenantAccessor(),
        Mock.Of<IAlertAcknowledgementService>(),
        new TrackerDeviceEventWriter(
            Mock.Of<IDeviceEventRepository>(), Mock.Of<IPatientDeviceStamper>(), NullLogger<TrackerDeviceEventWriter>.Instance),
        TimeProvider.System, NullLogger<TrackerService>.Instance);

    private DeviceSetupService Hub() => new(
        Contexts(),
        new ConnectorConfigurationRepository(Contexts(), time: TimeProvider.System),
        new PatientDeviceRepository(Contexts(), NullLogger<PatientDeviceRepository>.Instance, time: TimeProvider.System),
        new PatientInsulinRepository(Contexts(), NullLogger<PatientInsulinRepository>.Instance, time: TimeProvider.System),
        new PatientRecordRepository(Contexts(), NullLogger<PatientRecordRepository>.Instance),
        Mock.Of<IPatientDeviceHistory>(), DeviceDateClockDoubles.Utc(),
        Trackers(), Trackers(), Sync(), Mock.Of<ITherapySettingsResolver>(),
        new ConsumableTrackerWriter(
            Mock.Of<IDeviceEventRepository>(), Sync(), Rearms.Unannounced(), Mock.Of<IDeviceEventReactor>(),
            _broadcast.Object, TimeProvider.System, NullLogger<ConsumableTrackerWriter>.Instance),
        TimeProvider.System,
        NullLogger<DeviceSetupService>.Instance);

    /// <summary>A tracker with two thresholds, each with its managed rule, and a run.</summary>
    private async Task<Guid> SeedTrackerAsync(Guid? tenant = null)
    {
        var owner = tenant ?? _tenant;
        var definition = Guid.CreateVersion7();
        await using (var db = Context(owner))
        {
            db.TrackerDefinitions.Add(new TrackerDefinitionEntity
            {
                Id = definition,
                TenantId = owner,
                CreatedBy = "owner",
                Name = "Sensor",
                LifespanHours = 240,
                Category = TrackerCategory.Sensor,
                Mode = TrackerMode.Duration,
            });
            await db.SaveChangesAsync();
        }

        await AddRulesAsync(owner, definition);
        return definition;
    }

    private async Task AddRulesAsync(Guid tenant, Guid definition)
    {
        await using (var db = Context(tenant))
        {
            foreach (var hours in new[] { 200, 230 })
                db.TrackerNotificationThresholds.Add(new TrackerNotificationThresholdEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant,
                    TrackerDefinitionId = definition,
                    Hours = hours,
                    Urgency = NotificationUrgency.Warn,
                });
            db.TrackerInstances.Add(new TrackerInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                DefinitionId = definition,
                StartedAt = DateTime.UtcNow.AddDays(-1),
            });
            await db.SaveChangesAsync();
        }

        await Sync(tenant).SyncDefinitionAsync(definition);
        (await RulesAsync(definition, tenant)).Should().HaveCount(2);
    }

    /// <summary>Leaves the tracker's rules behind it, as a delete that stopped halfway did.</summary>
    private async Task DeleteDefinitionAloneAsync(Guid definition) =>
        (await Trackers().DeleteDefinitionAsync(definition)).Should().BeTrue();

    private async Task<List<(Guid Id, bool Enabled)>> RulesAsync(Guid definition, Guid? tenant = null)
    {
        await using var db = Context(tenant ?? _tenant);
        var tag = TrackerAlertRuleSyncService.ManagedByTag(definition);
        return [.. (await db.AlertRules.AsNoTracking().Where(r => r.ManagedBy == tag).OrderBy(r => r.Id).ToListAsync())
            .Select(r => (r.Id, r.IsEnabled))];
    }

    private async Task<(bool Enabled, string? ManagedBy)?> StoredAsync(Guid rule)
    {
        await using var db = Context(_tenant);
        return await db.AlertRules.AsNoTracking().SingleOrDefaultAsync(r => r.Id == rule) is { } stored
            ? (stored.IsEnabled, stored.ManagedBy)
            : null;
    }

    private async Task<bool> ExistsAsync(Guid definition)
    {
        await using var db = Context(_tenant);
        return await db.TrackerDefinitions.AnyAsync(d => d.Id == definition);
    }

    private async Task<int> HubRecordsAsync()
    {
        await using var db = Context(_tenant);
        return await db.SetupHubAdditions.CountAsync();
    }

    private async Task<(Guid Definition, Func<Task> Delete)> GivenAsync(DeletedFrom from)
    {
        if (from == DeletedFrom.TheTrackerPage)
        {
            var seeded = await SeedTrackerAsync();
            return (seeded, () => Service().DeleteDefinitionAsync(seeded, default));
        }

        await Hub().ConfirmDeviceAsync("dexcom-g7", null, default);
        await Hub().AddTrackerAsync(TrackerOfferKind.Sensor, "G7 sensor", "owner", default);
        Guid added;
        await using (var db = Context(_tenant))
            added = (await db.TrackerDefinitions.SingleAsync()).Id;
        await AddRulesAsync(_tenant, added);
        return (added, () => Hub().RemoveTrackerAsync(TrackerOfferKind.Sensor, default));
    }

    private async Task RunJobAsync()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<ITrackerRepository>(Trackers())
            .AddSingleton<ITrackerAlertRuleSyncService>(Sync())
            .BuildServiceProvider();
        await new TrackerAlertRuleBackfillJob(NullLogger<TrackerAlertRuleBackfillJob>.Instance).RunAsync(
            new JobRun(new TenantContext(_tenant, "t", "T", true, IsDemo: false), null, 0, services, DateTimeOffset.UtcNow),
            default);
    }

    [Theory]
    [InlineData(DeletedFrom.TheTrackerPage, "alert_rules")]
    [InlineData(DeletedFrom.TheTrackerPage, "tracker_definitions")]
    [InlineData(DeletedFrom.TheSetupHub, "alert_rules")]
    [InlineData(DeletedFrom.TheSetupHub, "tracker_definitions")]
    [InlineData(DeletedFrom.TheSetupHub, "setup_hub_additions")]
    public async Task A_delete_that_fails_at_any_step_leaves_the_tracker_and_its_rules_and_a_second_one_deletes_both(
        DeletedFrom from, string failing)
    {
        var (definition, delete) = await GivenAsync(from);
        var before = await RulesAsync(definition);
        var records = await HubRecordsAsync();
        _failure.Table = failing;

        await delete.Should().ThrowAsync<Exception>();

        _failure.Table = null;
        (await ExistsAsync(definition)).Should().BeTrue();
        (await RulesAsync(definition)).Should().Equal(before);
        (await HubRecordsAsync()).Should().Be(records);
        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition), from == DeletedFrom.TheSetupHub ? Times.Once : Times.Never);

        await delete();

        (await ExistsAsync(definition)).Should().BeFalse();
        (await RulesAsync(definition)).Should().BeEmpty();
        (await HubRecordsAsync()).Should().Be(0);
        foreach (var (rule, _) in before)
            _excursions.Verify(e => e.ForceCloseAsync(rule, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(DeletedFrom.TheTrackerPage)]
    [InlineData(DeletedFrom.TheSetupHub)]
    public async Task A_rule_that_another_rule_names_is_turned_off_and_its_alert_closed_after_the_commit(DeletedFrom from)
    {
        var (definition, delete) = await GivenAsync(from);
        var named = (await RulesAsync(definition))[0].Id;
        _references.Setup(r => r.FindReferencingRulesAsync(named, It.IsAny<CancellationToken>())).ReturnsAsync([Guid.NewGuid()]);
        var storedAtClose = new List<bool>();
        _excursions.Setup(e => e.CloseDisabledAsync(named, It.IsAny<CancellationToken>()))
            .Callback(() => storedAtClose.Add(ExistsAsync(definition).GetAwaiter().GetResult()));

        await delete();

        (await RulesAsync(definition)).Should().BeEmpty();
        (await StoredAsync(named)).Should().Be((false, (string?)null), "a person can then delete it");
        storedAtClose.Should().Equal([false], "the close follows the commit");
    }

    [Fact]
    public async Task A_tracker_saved_while_it_is_deleted_gets_no_rules_back()
    {
        var definition = await SeedTrackerAsync();
        Task? sync = null;
        _references.Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (sync is not null)
                    return;
                sync = Task.Run(() => Sync().SyncDefinitionAsync(definition));
                sync.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("the delete holds the relation lock");
            })
            .ReturnsAsync([]);

        (await Service().DeleteDefinitionAsync(definition, default)).Should().BeTrue();
        await sync!;

        (await ExistsAsync(definition)).Should().BeFalse();
        (await RulesAsync(definition)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(DeletedFrom.TheTrackerPage)]
    [InlineData(DeletedFrom.TheSetupHub)]
    public async Task A_delete_beside_a_save_of_the_tracker_waits_for_it_and_does_not_deadlock(DeletedFrom from)
    {
        var (definition, delete) = await GivenAsync(from);
        await using var saving = await DbUnitOfWork.OpenAsync(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, _tenant)));
        await using var transaction = await saving.Context.Database.BeginTransactionAsync();
        await new AlertRuleRepository(saving, TimeProvider.System).LockRelationsAsync(default);

        var deleting = Task.Run(delete);
        deleting.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("the save holds the relation lock");
        await saving.Context.TrackerDefinitions.Where(d => d.Id == definition)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Name, "Renamed"));
        await transaction.CommitAsync();
        await deleting;

        (await ExistsAsync(definition)).Should().BeFalse();
        (await RulesAsync(definition)).Should().BeEmpty();
    }

    [Fact]
    public async Task Deleting_a_tracker_that_is_gone_finds_none()
    {
        var definition = await SeedTrackerAsync();

        (await Service().DeleteDefinitionAsync(definition, default)).Should().BeTrue();
        (await Service().DeleteDefinitionAsync(definition, default)).Should().BeFalse();

        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition), Times.Once);
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_delete_whose_commit_reports_a_failure_is_carried_through_and_reported(TransactionFault fault)
    {
        var definition = await SeedTrackerAsync();
        _fault = new FirstTransactionFault(fault);

        (await Service().DeleteDefinitionAsync(definition, default)).Should().BeTrue();

        _fault.Fired.Should().BeTrue();
        (await ExistsAsync(definition)).Should().BeFalse();
        (await RulesAsync(definition)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_daily_job_deletes_the_rules_of_a_tracker_that_is_gone_and_no_others()
    {
        var other = Guid.NewGuid();
        await SeedTenantAsync(other);
        var gone = await SeedTrackerAsync();
        var kept = await SeedTrackerAsync();
        var elsewhere = await SeedTrackerAsync(other);
        Guid own;
        await using (var db = Context(_tenant))
        {
            var rule = new AlertRuleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenant,
                Name = "mine",
                ConditionType = AlertConditionType.Reservoir,
                ConditionParams = """{"schema_version":2,"operator":"<","value":25}""",
                Severity = AlertRuleSeverity.Info,
            };
            own = rule.Id;
            db.AlertRules.Add(rule);
            await db.SaveChangesAsync();
        }
        await DeleteDefinitionAloneAsync(gone);
        (await RulesAsync(gone)).Should().HaveCount(2);

        await RunJobAsync();

        (await RulesAsync(gone)).Should().BeEmpty();
        (await RulesAsync(kept)).Should().HaveCount(2);
        (await RulesAsync(elsewhere, other)).Should().HaveCount(2);
        await using var read = Context(_tenant);
        (await read.AlertRules.AnyAsync(r => r.Id == own)).Should().BeTrue();
    }

    [Fact]
    public async Task The_daily_job_leaves_a_rule_kept_for_another_rule_that_a_person_turned_on_again()
    {
        var definition = await SeedTrackerAsync();
        var named = (await RulesAsync(definition))[0].Id;
        _references.Setup(r => r.FindReferencingRulesAsync(named, It.IsAny<CancellationToken>())).ReturnsAsync([Guid.NewGuid()]);
        await DeleteDefinitionAloneAsync(definition);
        await RunJobAsync();
        (await StoredAsync(named)).Should().Be((false, (string?)null));
        await new AlertRuleRepository(Contexts(), TimeProvider.System).SetEnabledAsync(named, true, default);
        _references.Setup(r => r.FindReferencingRulesAsync(named, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await RunJobAsync();

        (await StoredAsync(named)).Should().Be((true, (string?)null));
    }
}
