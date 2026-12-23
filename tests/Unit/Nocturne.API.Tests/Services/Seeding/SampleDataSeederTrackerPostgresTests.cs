using Nocturne.Core.Contracts.Connectors;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Seeding;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Services.Demo.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// Seeding trackers twice leaves the tenant's four sample definitions and the instances its device
/// schedule calls for, and the purge that rebuilds instances reaches only the seeded tenant's rows,
/// on PostgreSQL under the runtime role and Row Level Security. What the dashboard reads as current is
/// written before the older history. Seeding alert rules over the rules an older seed made leaves one
/// rule per starter, on the same ids, with the alarm history rebuilt on them.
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

    private SampleDataSeeder CreateSeeder(
        Guid tenantId, RecordingHistoryWriter? history = null, Action? onDeviceChanges = null,
        Mock<IExcursionTracker>? excursions = null)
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
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            entries.Object,
            treatments.Object,
            sleep.Object,
            new TrackerRepository(contexts, time),
            new AlertRuleRepository(contexts, time),
            new AlertReferenceService(new AlertRepository(contexts), tenant, NullLogger<AlertReferenceService>.Instance),
            new AlertRuleRetirement((excursions ?? new Mock<IExcursionTracker>()).Object, Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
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
        var otherTrackers = new TrackerRepository(Contexts(other), timeProvider: TimeProvider.System);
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

    private async Task<bool> WalkRequestedAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT count(*) FROM job_ledger WHERE job = '{ISensorGlucoseRepository.RecomputeStreamsRequestedJob}' AND tenant_id = '{tenant}' AND next_due_at IS NOT NULL", conn);
        return (long)(await cmd.ExecuteScalarAsync())! > 0;
    }

    private async Task ClearWalkRequestAsync(Guid tenant)
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"DELETE FROM job_ledger WHERE job = '{ISensorGlucoseRepository.RecomputeStreamsRequestedJob}' AND tenant_id = '{tenant}'", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task SetCgmRanksAsync(Guid tenant, int? primary, int? comparison, string? ownSerialSuffix = "", bool clearSerials = false)
    {
        await using var db = Context(tenant);
        foreach (var device in await db.PatientDevices.Where(d => d.DeviceCategory == nameof(DeviceCategory.CGM)).ToListAsync())
        {
            device.Rank = device.SerialNumber == DemoCoverageSeeds.PrimaryCgmSerial ? primary : comparison;
            if (clearSerials)
                device.SerialNumber = null;
            else
                device.SerialNumber += ownSerialSuffix;
        }
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<string, int?>> CgmRanksAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.PatientDevices.AsNoTracking()
            .Where(d => d.DeviceCategory == nameof(DeviceCategory.CGM))
            .ToDictionaryAsync(d => d.SerialNumber!, d => d.Rank);
    }

    [Fact]
    public async Task A_re_seed_fills_a_missing_cgm_rank_and_requests_the_stream_walk()
    {
        var tenant = await InsertTenantAsync();
        var context = new TenantContext(tenant, "rank-fill", "Rank fill", true, false);
        await CreateSeeder(tenant).SeedAsync(context, days: 1, ownerSubjectId: Guid.NewGuid());
        await SetCgmRanksAsync(tenant, primary: null, comparison: null, clearSerials: true);
        await ClearWalkRequestAsync(tenant);

        await CreateSeeder(tenant).SeedAsync(context, days: 1, ownerSubjectId: Guid.NewGuid());

        (await CgmRanksAsync(tenant)).Should().BeEquivalentTo(new Dictionary<string, int?>
        {
            [DemoCoverageSeeds.PrimaryCgmSerial] = 0,
            [DemoCoverageSeeds.ComparisonCgmSerial] = 1,
        });
        (await WalkRequestedAsync(tenant)).Should().BeTrue();
    }

    [Fact]
    public async Task A_re_seed_leaves_a_set_cgm_rank_alone_and_requests_no_stream_walk()
    {
        var tenant = await InsertTenantAsync();
        var context = new TenantContext(tenant, "rank-keep", "Rank keep", true, false);
        await CreateSeeder(tenant).SeedAsync(context, days: 1, ownerSubjectId: Guid.NewGuid());
        await SetCgmRanksAsync(tenant, primary: 5, comparison: 3, ownSerialSuffix: "-own");
        await ClearWalkRequestAsync(tenant);

        await CreateSeeder(tenant).SeedAsync(context, days: 1, ownerSubjectId: Guid.NewGuid());

        (await CgmRanksAsync(tenant)).Should().BeEquivalentTo(new Dictionary<string, int?>
        {
            [DemoCoverageSeeds.PrimaryCgmSerial + "-own"] = 5,
            [DemoCoverageSeeds.ComparisonCgmSerial + "-own"] = 3,
        });
        (await WalkRequestedAsync(tenant)).Should().BeFalse();
    }

    private static readonly (StarterAlertKind Kind, string OldName)[] OldDemoRules =
    [
        (StarterAlertKind.UrgentLow, "Urgent Low"),
        (StarterAlertKind.Low, "Low"),
        (StarterAlertKind.High, "High"),
        (StarterAlertKind.NoReadings, "Signal Loss"),
    ];

    private static readonly DateTime OldHistoryAt = Instant.UtcDateTime.AddYears(-1);

    private async Task<Guid> InsertOldRuleAsync(
        Guid tenant, string name, StarterAlertKind? kind = null, string? managedBy = null,
        AlertConditionType? conditionType = null, string? conditionParams = null, DateTime? createdAt = null)
    {
        await using var db = Context(tenant);
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Name = name,
            ManagedBy = managedBy,
            CreatedAt = createdAt ?? Instant.UtcDateTime,
            StarterKind = kind,
            Preset = kind is null ? null : AlertPresets.Starter(kind.Value).Id,
            Severity = AlertRuleSeverity.Info,
            AutoResolveEnabled = false,
            AllowThroughDnd = false,
        };
        if (conditionType is { } type)
            rule.ConditionType = type;
        if (conditionParams is not null)
            rule.ConditionParams = conditionParams;
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            AlertRuleId = rule.Id,
            StartedAt = OldHistoryAt,
            EndedAt = OldHistoryAt.AddMinutes(20),
        };
        excursion.Instances.Add(new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            AlertExcursionId = excursion.Id,
            Status = "resolved",
            TriggeredAt = OldHistoryAt,
            ResolvedAt = OldHistoryAt.AddMinutes(20),
            ResolutionReason = "hysteresis",
        });
        db.AlertRules.Add(rule);
        db.AlertExcursions.Add(excursion);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    private async Task SeedAsync(Guid tenant, Mock<IExcursionTracker>? excursions = null) =>
        await CreateSeeder(tenant, excursions: excursions).SeedAsync(
            new TenantContext(tenant, "alert-seed", "Alert seed", true, false), days: 30, ownerSubjectId: Guid.NewGuid());

    [Fact]
    public async Task Seeding_over_the_rules_an_older_seed_made_adopts_each_and_rebuilds_its_history()
    {
        var tenant = await InsertTenantAsync();
        var oldIds = new Dictionary<StarterAlertKind, Guid>();
        foreach (var (kind, oldName) in OldDemoRules)
            oldIds[kind] = await InsertOldRuleAsync(tenant, oldName);

        await SeedAsync(tenant);

        await using var db = Context(tenant);
        var rules = await db.AlertRules.ToListAsync();
        rules.Should().HaveCount(4, "a re-seed leaves one rule per starter");
        foreach (var (kind, oldId) in oldIds)
        {
            var rule = rules.Should().ContainSingle(r => r.StarterKind == kind).Subject;
            var starter = StarterAlertRules.Of(kind);
            rule.Id.Should().Be(oldId);
            rule.Name.Should().Be(starter.Name);
            rule.Preset.Should().Be(starter.Preset.Id);
            rule.Severity.Should().Be(starter.Preset.Severity);
            rule.AllowThroughDnd.Should().Be(StarterAlertRules.ThroughDnd(kind, AlertRouting.ToYou));
            rule.AutoResolveEnabled.Should().Be(starter.Operator is not null);
        }

        var urgentLow = rules.Single(r => r.StarterKind == StarterAlertKind.UrgentLow);
        var low = rules.Single(r => r.StarterKind == StarterAlertKind.Low);
        urgentLow.Supersedes.Should().Contain(low.Id);

        var excursions = await db.AlertExcursions.ToListAsync();
        excursions.Should().NotBeEmpty();
        excursions.Should().OnlyContain(e => e.StartedAt > OldHistoryAt.AddDays(1), "the old history is rebuilt");
        excursions.Should().OnlyContain(e => oldIds.Values.Contains(e.AlertRuleId));
        (await db.AlertInstances.CountAsync()).Should().Be(excursions.Count);
    }

    [NativeFact]
    public async Task Seeding_next_to_a_starter_rule_retires_the_old_demo_rule_of_its_kind_and_its_history_only()
    {
        var tenant = await InsertTenantAsync();
        var kept = await InsertOldRuleAsync(tenant, "Urgent low", StarterAlertKind.UrgentLow);
        var oldUrgent = await InsertOldRuleAsync(tenant, "Urgent Low");
        var yours = await InsertOldRuleAsync(tenant, "Before bed");
        var excursions = new Mock<IExcursionTracker>();

        await SeedAsync(tenant, excursions);

        await using var db = Context(tenant);
        var rules = await db.AlertRules.ToListAsync();
        rules.Where(r => r.StarterKind == StarterAlertKind.UrgentLow).Should().ContainSingle().Which.Id.Should().Be(kept);
        rules.Should().NotContain(r => r.Id == oldUrgent);
        rules.Should().Contain(r => r.Id == yours, "a rule with any other name is never touched");
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == oldUrgent)).Should().Be(0);
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == yours && e.StartedAt == OldHistoryAt)).Should().Be(1);
        excursions.Verify(e => e.ForceCloseAsync(oldUrgent, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()), Times.Once);
        excursions.Verify(e => e.ForceCloseAsync(It.Is<Guid>(id => id != oldUrgent), It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [NativeFact]
    public async Task Seeding_adopts_one_of_two_old_rules_of_a_kind_and_retires_the_other_on_the_first_re_seed()
    {
        var tenant = await InsertTenantAsync();
        var first = await InsertOldRuleAsync(tenant, "Urgent Low", createdAt: Instant.UtcDateTime.AddDays(-2));
        var second = await InsertOldRuleAsync(tenant, "Urgent Low", createdAt: Instant.UtcDateTime.AddDays(-1));

        await SeedAsync(tenant);

        await using var db = Context(tenant);
        var rules = await db.AlertRules.ToListAsync();
        rules.Where(r => r.StarterKind == StarterAlertKind.UrgentLow).Should().ContainSingle().Which.Id.Should().Be(first);
        rules.Should().NotContain(r => r.Id == second);
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == second)).Should().Be(0);
    }

    [NativeFact]
    public async Task Seeding_switches_off_an_old_named_rule_that_another_rule_references_and_leaves_a_managed_one()
    {
        var tenant = await InsertTenantAsync();
        var kept = await InsertOldRuleAsync(tenant, "Urgent low", StarterAlertKind.UrgentLow);
        var referenced = await InsertOldRuleAsync(tenant, "Urgent Low");
        var referencer = await InsertOldRuleAsync(
            tenant, "Watcher", conditionType: AlertConditionType.AlertState,
            conditionParams: ConditionSchema.Stamp($$"""{"alert_id":"{{referenced}}","state":"firing"}"""));
        var managed = await InsertOldRuleAsync(tenant, "Low", StarterAlertKind.Low);
        var managedOld = await InsertOldRuleAsync(tenant, "Low", managedBy: "tracker");
        var excursions = new Mock<IExcursionTracker>();

        await SeedAsync(tenant, excursions);

        await using var db = Context(tenant);
        var rules = await db.AlertRules.ToListAsync();
        rules.Select(r => r.Id).Should().Contain([kept, referenced, referencer, managed, managedOld]);
        rules.Single(r => r.Id == referenced).IsEnabled.Should().BeFalse("it is closed and switched off, and its reference stays whole");
        rules.Single(r => r.Id == managedOld).IsEnabled.Should().BeTrue();
        rules.Single(r => r.Id == managedOld).Name.Should().Be("Low");
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == referenced && e.StartedAt == OldHistoryAt)).Should().Be(1);
        (await db.AlertExcursions.CountAsync(e => e.AlertRuleId == managedOld && e.StartedAt == OldHistoryAt)).Should().Be(1);
        excursions.Verify(e => e.ForceCloseAsync(referenced, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()), Times.Once);
        foreach (var untouched in new[] { managedOld, kept, managed, referencer })
            excursions.Verify(e => e.ForceCloseAsync(untouched, It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Each_seeded_alarm_notification_is_urgent_for_an_urgent_low_and_a_warning_otherwise_under_the_starter_name()
    {
        var tenant = await InsertTenantAsync();

        await SeedAsync(tenant);

        await using var db = Context(tenant);
        var notifications = await db.InAppNotifications.ToListAsync();
        notifications.Should().NotBeEmpty();
        var kindsByName = Enum.GetValues<StarterAlertKind>().ToDictionary(k => StarterAlertRules.Of(k).Name);
        notifications.Should().OnlyContain(n => kindsByName.ContainsKey(n.Title));
        notifications.Should().OnlyContain(n => n.Urgency == SampleDataSeeder.AlarmUrgencyOf(kindsByName[n.Title]));
    }

    [Fact]
    public async Task Seeded_alarm_history_holds_silence_inside_each_excursion_and_acknowledges_each_notified_alarm_after_its_notification()
    {
        var tenant = await InsertTenantAsync();

        await SeedAsync(tenant);

        await using var db = Context(tenant);
        var excursions = await db.AlertExcursions.ToListAsync();
        var rules = await db.AlertRules.ToDictionaryAsync(r => r.Id, r => r.StarterKind);
        var notifications = await db.InAppNotifications.OrderByDescending(n => n.CreatedAt).ToListAsync();
        var kindsByName = Enum.GetValues<StarterAlertKind>().ToDictionary(k => StarterAlertRules.Of(k).Name);

        excursions.Should().OnlyContain(e =>
            e.SilencedAt == null || (e.SilencedAt >= e.StartedAt && e.SilencedAt <= e.EndedAt));

        notifications.Should().HaveCountLessThanOrEqualTo(SampleDataSeeder.MaxAlarmNotifications);
        foreach (var excursion in excursions.Where(e => e.AcknowledgedAt != null))
        {
            var kind = rules[excursion.AlertRuleId];
            var notification = notifications.SingleOrDefault(n =>
                kindsByName[n.Title] == kind && n.CreatedAt >= excursion.StartedAt && n.CreatedAt <= excursion.EndedAt);
            if (notification is null)
                continue;
            excursion.AcknowledgedAt.Should().BeAfter(notification.CreatedAt);
            notification.ReadAt.Should().Be(excursion.AcknowledgedAt);
        }
        foreach (var notification in notifications)
        {
            var excursion = excursions.Single(e =>
                rules[e.AlertRuleId] == kindsByName[notification.Title]
                && notification.CreatedAt >= e.StartedAt && notification.CreatedAt <= e.EndedAt);
            (excursion.SilencedAt == excursion.StartedAt).Should().BeFalse("an episode that opened silent and stayed silent is never notified");
        }
    }
}
