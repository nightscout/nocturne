using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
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
/// On PostgreSQL under the runtime role and Row Level Security: a tracker and its managed alert rules are saved
/// and deleted together or not at all, and <see cref="TrackerAlertRuleBackfillJob"/> repairs what does not match.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerWithRulesPostgresTests(TrackerWithRulesPostgresTests.Database database)
    : IClassFixture<TrackerWithRulesPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("tracker_rules");

    public enum DeletedFrom
    {
        TheTrackerPage,
        TheSetupHub,
    }

    /// <summary>Fails each command that holds <see cref="Statement"/>, after it has run.</summary>
    private sealed class Failure : DbCommandInterceptor
    {
        public string? Statement { get; set; }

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
            if (Statement is not null && command.CommandText.Contains(Statement))
                throw new InvalidOperationException($"injected failure of {Statement}");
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

    private IAlertRepository Alerts()
    {
        var alerts = new Mock<IAlertRepository>();
        alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken ct) =>
        {
            var rules = new AlertRuleRepository(Contexts(), TimeProvider.System);
            var all = new List<AlertRuleRecord>();
            foreach (var manager in await rules.GetManagersAsync(ct))
                all.AddRange((await rules.GetManagedRulesAsync(manager, ct)).Values);
            return all;
        });
        return alerts.Object;
    }

    private TrackerService Service() => new(
        Trackers(), Trackers(), _broadcast.Object, Sync(), Alerts(), new SettableTenantAccessor(),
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
        _failure.Statement = $"DELETE FROM {failing}";

        await delete.Should().ThrowAsync<Exception>();

        _failure.Statement = null;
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

    private static TrackerNotificationThreshold At(int hours) => new(Guid.Empty, NotificationUrgency.Warn, hours, null, 0);

    private async Task<TrackerDefinition> StoredTrackerAsync(Guid definition) =>
        (await Trackers().GetDefinitionByIdAsync(definition))!;

    /// <summary>The managed rules, as each one's condition type and the number it compares with.</summary>
    private async Task<List<(AlertConditionType Type, double Value)>> ConditionsAsync(Guid definition)
    {
        await using var db = Context(_tenant);
        var tag = TrackerAlertRuleSyncService.ManagedByTag(definition);
        return [.. (await db.AlertRules.AsNoTracking().Where(r => r.ManagedBy == tag).ToListAsync())
            .Select(Condition)
            .Order()];
    }

    private static (AlertConditionType Type, double Value) Condition(AlertRuleEntity r)
    {
        using var condition = JsonDocument.Parse(r.ConditionParams);
        var number = r.ConditionType == AlertConditionType.Reservoir ? "value" : "minutes";
        return (r.ConditionType, condition.RootElement.GetProperty(number).GetDouble());
    }

    private static (AlertConditionType, double) Age(int hours) => (AlertConditionType.TrackerAge, hours * 60);

    private static (AlertConditionType, double) Below(double units) => (AlertConditionType.Reservoir, units);

    private static TrackerDefinitionDraft ReservoirDraft(double? units, params int[] hours) => new()
    {
        Name = "Reservoir",
        Category = TrackerCategory.Reservoir,
        LifespanHours = 72,
        LowReservoirUnits = units,
        NotificationThresholds = [.. hours.Select(At)],
    };

    private async Task<Guid> CreateAsync(TrackerDefinitionDraft draft) =>
        (await Service().CreateDefinitionAsync(draft, "owner", default)).Definition!.Id;

    /// <summary>Writes the definition without its rules, as a save that stopped halfway did.</summary>
    private async Task SaveDefinitionAloneAsync(Guid definition, TrackerDefinitionEdit edit)
    {
        var revised = (await StoredTrackerAsync(definition)).Revise(edit).Definition!;
        if (edit.NotificationThresholds is not null)
            await Trackers().UpdateNotificationThresholdsAsync(definition, revised.NotificationThresholds);
        await Trackers().UpdateDefinitionAsync(revised);
    }

    [Theory]
    [InlineData("INSERT INTO tracker_notification_thresholds")]
    [InlineData("UPDATE tracker_definitions")]
    [InlineData("DELETE FROM alert_rules")]
    [InlineData("UPDATE alert_rules")]
    public async Task An_edit_that_fails_at_any_step_leaves_the_tracker_and_its_rules_and_a_second_one_stores_all(string failing)
    {
        var definition = await SeedTrackerAsync();
        var before = await StoredTrackerAsync(definition);
        var rules = await RulesAsync(definition);
        var edit = new TrackerDefinitionEdit { Name = "Renamed", NotificationThresholds = [At(100)] };
        _failure.Statement = failing;

        await FluentActions.Awaiting(() => Service().UpdateDefinitionAsync(definition, edit, default)).Should().ThrowAsync<Exception>();

        _failure.Statement = null;
        (await StoredTrackerAsync(definition)).Should().BeEquivalentTo(before);
        (await RulesAsync(definition)).Should().Equal(rules);
        (await ConditionsAsync(definition)).Should().Equal(Age(200), Age(230));
        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition), Times.Never);

        await Service().UpdateDefinitionAsync(definition, edit, default);

        (await StoredTrackerAsync(definition)).Name.Should().Be("Renamed");
        (await ConditionsAsync(definition)).Should().Equal(Age(100));
        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition), Times.Once);
    }

    [Fact]
    public async Task A_create_whose_rules_fail_stores_no_tracker()
    {
        _failure.Statement = "INSERT INTO alert_rules";

        await FluentActions.Awaiting(() => CreateAsync(ReservoirDraft(20, 48))).Should().ThrowAsync<Exception>();

        _failure.Statement = null;
        (await Trackers().GetAllDefinitionsAsync()).Should().BeEmpty();

        (await ConditionsAsync(await CreateAsync(ReservoirDraft(20, 48)))).Should().Equal(Below(20), Age(48));
    }

    [Fact]
    public async Task An_edit_that_takes_every_alert_away_and_one_that_asks_for_the_low_level_alone_change_the_rules()
    {
        var definition = await CreateAsync(ReservoirDraft(20, 48));

        await Service().UpdateDefinitionAsync(definition, new TrackerDefinitionEdit { NotificationThresholds = [] }, default);
        (await ConditionsAsync(definition)).Should().BeEmpty();

        await Service().UpdateDefinitionAsync(definition, new TrackerDefinitionEdit { LowReservoirUnits = 15 }, default);
        (await ConditionsAsync(definition)).Should().Equal(Below(15));
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_save_whose_commit_reports_a_failure_is_carried_through_once(TransactionFault fault)
    {
        _fault = new FirstTransactionFault(fault);
        var definition = await CreateAsync(ReservoirDraft(20, 48));
        _fault.Fired.Should().BeTrue();
        (await Trackers().GetAllDefinitionsAsync()).Should().ContainSingle().Which.Id.Should().Be(definition);
        (await ConditionsAsync(definition)).Should().Equal(Below(20), Age(48));

        _fault = new FirstTransactionFault(fault);
        var updated = await Service().UpdateDefinitionAsync(
            definition, new TrackerDefinitionEdit { NotificationThresholds = [At(24), At(36)] }, default);

        _fault.Fired.Should().BeTrue();
        updated!.Definition!.NotificationThresholds.Should().HaveCount(2);
        (await StoredTrackerAsync(definition)).NotificationThresholds.Should().HaveCount(2)
            .And.OnlyContain(t => t.AlertRuleId != null);
        (await ConditionsAsync(definition)).Should().Equal(Age(24), Age(36));
    }

    [Fact]
    public async Task An_edit_beside_another_save_waits_for_it_does_not_deadlock_and_keeps_what_it_stored()
    {
        var definition = await SeedTrackerAsync();
        await using var saving = await DbUnitOfWork.OpenAsync(
            new SuppliedContextFactory(() => TestContexts.Context(database.AppConnectionString, _tenant)));
        await using var transaction = await saving.Context.Database.BeginTransactionAsync();
        await new AlertRuleRepository(saving, TimeProvider.System).LockRelationsAsync(default);

        var editing = Task.Run(() => Service().UpdateDefinitionAsync(
            definition, new TrackerDefinitionEdit { Name = "Renamed", NotificationThresholds = [At(100)] }, default));
        editing.Wait(TimeSpan.FromSeconds(1)).Should().BeFalse("the other save holds the relation lock");
        await saving.Context.TrackerDefinitions.Where(d => d.Id == definition)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Description, "Left arm"));
        await transaction.CommitAsync();
        await editing;

        var stored = await StoredTrackerAsync(definition);
        (stored.Name, stored.Description).Should().Be(("Renamed", "Left arm"));
        (await ConditionsAsync(definition)).Should().Equal(Age(100));
    }

    [Fact]
    public async Task An_edit_turns_off_a_rule_that_another_rule_names_and_closes_its_alert_after_the_commit()
    {
        var definition = await SeedTrackerAsync();
        var rules = await RulesAsync(definition);
        _references.Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([Guid.NewGuid()]);
        var namesAtClose = new List<string>();
        _excursions.Setup(e => e.CloseDisabledAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => namesAtClose.Add(StoredTrackerAsync(definition).GetAwaiter().GetResult().Name));

        await Service().UpdateDefinitionAsync(
            definition, new TrackerDefinitionEdit { Name = "Renamed", NotificationThresholds = [] }, default);

        (await RulesAsync(definition)).Should().BeEmpty();
        foreach (var (rule, _) in rules)
            (await StoredAsync(rule)).Should().Be((false, (string?)null), "a person can then delete it");
        namesAtClose.Should().Equal(["Renamed", "Renamed"], "the close follows the commit");
    }

    [Fact]
    public async Task The_daily_job_repairs_each_tracker_whose_save_stopped_before_its_rules()
    {
        var thresholdsRemoved = await CreateAsync(ReservoirDraft(null, 24, 48));
        await SaveDefinitionAloneAsync(thresholdsRemoved, new TrackerDefinitionEdit { NotificationThresholds = [] });
        var thresholdsRemovedLevelKept = await CreateAsync(ReservoirDraft(20, 24, 48));
        await SaveDefinitionAloneAsync(
            thresholdsRemovedLevelKept, new TrackerDefinitionEdit { LowReservoirUnits = 20, NotificationThresholds = [] });
        var levelCleared = await CreateAsync(ReservoirDraft(20, 48));
        await SaveDefinitionAloneAsync(levelCleared, new TrackerDefinitionEdit());
        var levelSet = await CreateAsync(ReservoirDraft(null));
        await SaveDefinitionAloneAsync(levelSet, new TrackerDefinitionEdit { LowReservoirUnits = 15 });
        var thresholdAdded = await CreateAsync(ReservoirDraft(null));
        await SaveDefinitionAloneAsync(thresholdAdded, new TrackerDefinitionEdit { NotificationThresholds = [At(60)] });
        (await ConditionsAsync(thresholdsRemoved)).Should().HaveCount(2);
        (await ConditionsAsync(levelCleared)).Should().HaveCount(2);
        (await ConditionsAsync(levelSet)).Should().BeEmpty();

        await RunJobAsync();

        (await ConditionsAsync(thresholdsRemoved)).Should().BeEmpty();
        (await ConditionsAsync(thresholdsRemovedLevelKept)).Should().Equal(Below(20));
        (await ConditionsAsync(levelCleared)).Should().Equal(Age(48));
        (await ConditionsAsync(levelSet)).Should().Equal(Below(15));
        (await ConditionsAsync(thresholdAdded)).Should().Equal(Age(60));
        (await Sync().GetDefinitionsOutOfStepAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_threshold_whose_rule_a_person_made_a_low_level_rule_keeps_its_own_rule_beside_the_low_level_one()
    {
        var definition = await CreateAsync(ReservoirDraft(null, 48));
        await using (var db = Context(_tenant))
        {
            var rule = await db.AlertRules.SingleAsync();
            rule.ConditionType = AlertConditionType.Reservoir;
            rule.ConditionParams = """{"schema_version":2,"operator":"<","value":30}""";
            await db.SaveChangesAsync();
        }

        await Service().UpdateDefinitionAsync(definition, new TrackerDefinitionEdit { LowReservoirUnits = 20 }, default);

        (await ConditionsAsync(definition)).Should().Equal(Below(20), Age(48));
        (await Sync().GetDefinitionsOutOfStepAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task The_daily_job_leaves_a_tracker_in_step_and_what_a_person_changed_on_its_rules()
    {
        var definition = await CreateAsync(ReservoirDraft(20, 48));
        await using (var db = Context(_tenant))
        {
            foreach (var rule in await db.AlertRules.ToListAsync())
            {
                rule.IsEnabled = false;
                if (rule.ConditionType == AlertConditionType.Reservoir)
                {
                    rule.ConditionType = AlertConditionType.Composite;
                    rule.ConditionParams = """{"schema_version":2,"operator":"and","conditions":[]}""";
                }
                else
                    rule.ConditionParams = rule.ConditionParams.Replace("2880", "2000");
            }
            await db.SaveChangesAsync();
        }
        (await Sync().GetDefinitionsOutOfStepAsync()).Should().BeEmpty();

        await RunJobAsync();

        (await RulesAsync(definition)).Should().HaveCount(2).And.OnlyContain(r => !r.Enabled);
        await using var read = Context(_tenant);
        (await read.AlertRules.Select(r => r.ConditionType).ToListAsync())
            .Should().BeEquivalentTo([AlertConditionType.Composite, AlertConditionType.TrackerAge]);
    }

    [Fact]
    public async Task The_daily_job_leaves_on_a_rule_that_another_rule_names_and_no_threshold_asks_for()
    {
        var definition = await CreateAsync(ReservoirDraft(null, 48));
        await SaveDefinitionAloneAsync(definition, new TrackerDefinitionEdit { NotificationThresholds = [] });
        _references.Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([Guid.NewGuid()]);

        await RunJobAsync();

        (await RulesAsync(definition)).Should().ContainSingle().Which.Enabled.Should().BeTrue();
    }

    private void EveryRuleIsNamed() =>
        _references.Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([Guid.NewGuid()]);

    private async Task TurnOffAsync(Guid definition)
    {
        foreach (var (rule, _) in await RulesAsync(definition))
            await new AlertRuleRepository(Contexts(), TimeProvider.System).SetEnabledAsync(rule, false, default);
    }

    private static readonly TrackerDefinitionEdit AsksForNothing = new() { NotificationThresholds = [] };

    private static readonly TrackerDefinitionEdit AsksAgain = new() { LowReservoirUnits = 20, NotificationThresholds = [At(48)] };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_alert_added_again_after_its_rule_was_turned_off_gets_a_new_rule_that_is_on(bool ruleLeftManaged)
    {
        var definition = await CreateAsync(ReservoirDraft(20, 48));
        var old = await RulesAsync(definition);
        EveryRuleIsNamed();
        if (ruleLeftManaged)
        {
            await SaveDefinitionAloneAsync(definition, AsksForNothing);
            await TurnOffAsync(definition);
        }
        else
            await Service().UpdateDefinitionAsync(definition, AsksForNothing, default);

        await Service().UpdateDefinitionAsync(definition, AsksAgain, default);

        (await ConditionsAsync(definition)).Should().Equal(Below(20), Age(48));
        (await RulesAsync(definition)).Should().OnlyContain(r => r.Enabled).And.NotContain(r => old.Any(o => o.Id == r.Id));
        foreach (var (rule, _) in old)
            (await StoredAsync(rule)).Should().Be((false, (string?)null));
        var off = await Service().GetAlertsOffAsync([await StoredTrackerAsync(definition)], default);
        off.ThresholdRules.Should().BeEmpty();
        off.LowReservoirOf.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_alert_that_a_person_turned_off_stays_off_through_an_edit_and_is_reported_off(bool lastSaveStoppedHalfway)
    {
        var definition = await CreateAsync(ReservoirDraft(20, 48));
        var untouched = await CreateAsync(ReservoirDraft(20, 48));
        var rules = await RulesAsync(definition);
        EveryRuleIsNamed();
        await TurnOffAsync(definition);
        var edit = new TrackerDefinitionEdit { Name = "Renamed", LowReservoirUnits = 15, NotificationThresholds = [At(60)] };
        if (lastSaveStoppedHalfway)
            await SaveDefinitionAloneAsync(definition, edit);

        await Service().UpdateDefinitionAsync(definition, edit, default);

        (await ConditionsAsync(definition)).Should().Equal(Below(15), Age(60));
        (await RulesAsync(definition)).Should().Equal(rules.Select(r => (r.Id, false)));
        var stored = await StoredTrackerAsync(definition);
        var off = await Service().GetAlertsOffAsync([stored, await StoredTrackerAsync(untouched)], default);
        off.ThresholdRules.Should().Equal(stored.NotificationThresholds.Single().AlertRuleId!.Value);
        off.LowReservoirOf.Should().Equal(definition);
        var served = TrackerDefinitionDto.From(stored, off);
        served.LowReservoirAlertIsOff.Should().BeTrue();
        served.NotificationThresholds.Should().ContainSingle().Which.AlertIsOff.Should().BeTrue();
    }

    /// <summary>What the page posts: a stored threshold under its id, a new one under the empty id.</summary>
    private static TrackerDefinitionEdit Named(double? units, params TrackerNotificationThreshold[] thresholds) =>
        new() { LowReservoirUnits = units, NotificationThresholds = thresholds, NamesThresholds = true };

    private async Task<Dictionary<(AlertConditionType, double), bool>> EnabledAsync(Guid definition)
    {
        var enabled = (await RulesAsync(definition)).ToDictionary(r => r.Id, r => r.Enabled);
        await using var db = Context(_tenant);
        var tag = TrackerAlertRuleSyncService.ManagedByTag(definition);
        return (await db.AlertRules.AsNoTracking().Where(r => r.ManagedBy == tag).ToListAsync())
            .ToDictionary(Condition, r => enabled[r.Id]);
    }

    [Fact]
    public async Task An_edit_that_names_its_thresholds_moves_the_one_that_is_off_and_turns_on_the_new_one()
    {
        var definition = await CreateAsync(ReservoirDraft(null, 48));
        await TurnOffAsync(definition);
        var stored = (await StoredTrackerAsync(definition)).NotificationThresholds.Single();
        await Service().UpdateDefinitionAsync(
            definition,
            new TrackerDefinitionEdit { Name = "Renamed elsewhere", NotificationThresholds = [stored], NamesThresholds = true },
            default);

        await Service().UpdateDefinitionAsync(definition, Named(null, At(12), stored with { Hours = 60 }), default);

        (await EnabledAsync(definition)).Should().BeEquivalentTo(
            new Dictionary<(AlertConditionType, double), bool> { [Age(12)] = true, [Age(60)] = false });
    }

    [Fact]
    public async Task An_edit_that_replaces_the_threshold_that_is_off_gets_one_that_is_on()
    {
        var definition = await CreateAsync(ReservoirDraft(null, 48));
        await TurnOffAsync(definition);

        await Service().UpdateDefinitionAsync(definition, Named(null, At(12)), default);

        (await EnabledAsync(definition)).Should().BeEquivalentTo(
            new Dictionary<(AlertConditionType, double), bool> { [Age(12)] = true });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_that_names_a_threshold_it_cannot_find_or_twice_keeps_what_is_off(bool replacedMeanwhile)
    {
        var definition = await CreateAsync(ReservoirDraft(null, 48));
        await TurnOffAsync(definition);
        var read = (await StoredTrackerAsync(definition)).NotificationThresholds.Single();
        if (replacedMeanwhile)
            await Service().UpdateDefinitionAsync(definition, new TrackerDefinitionEdit { NotificationThresholds = [At(48)] }, default);
        var edit = replacedMeanwhile ? Named(null, read with { Hours = 60 }) : Named(null, read, read with { Hours = 60 });

        await Service().UpdateDefinitionAsync(definition, edit, default);

        var enabled = await EnabledAsync(definition);
        enabled.Should().HaveCount(edit.NotificationThresholds!.Count);
        enabled.Should().Contain(replacedMeanwhile ? Age(60) : Age(48), false);
    }

    [Fact]
    public async Task Rules_whose_condition_a_person_changed_and_turned_off_stay_off_when_the_tracker_is_saved()
    {
        var definition = await CreateAsync(ReservoirDraft(20, 48));
        var rules = await RulesAsync(definition);
        await using (var db = Context(_tenant))
        {
            foreach (var rule in await db.AlertRules.ToListAsync())
            {
                rule.IsEnabled = false;
                rule.ConditionType = AlertConditionType.Composite;
                rule.ConditionParams = """{"schema_version":2,"operator":"and","conditions":[]}""";
            }
            await db.SaveChangesAsync();
        }
        var stored = (await StoredTrackerAsync(definition)).NotificationThresholds.Single();

        await Service().UpdateDefinitionAsync(definition, Named(20, stored), default);

        (await ConditionsAsync(definition)).Should().Equal(Below(20), Age(48));
        (await RulesAsync(definition)).Should().Equal(rules.Select(r => (r.Id, false)));
    }
}
