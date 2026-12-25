using Nocturne.Tests.Shared.Infrastructure;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Monitoring;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

[Trait("Category", "Unit")]
public class TrackerAlertRuleSyncServiceTests
{
    private readonly DbContextOptions<NocturneDbContext> _options;
    private readonly TrackerAlertRuleSyncService _sut;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 4, 12, 6, 0, 0, TimeSpan.Zero));

    public TrackerAlertRuleSyncServiceTests()
    {
        _options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"tracker_rule_sync_tests_{Guid.NewGuid()}")
            .Options;
        using (var db = new NocturneDbContext(_options))
        {
            db.Database.EnsureCreated();
        }

        _classifier
            .Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Returns(RuleScopeClass.Undirected);

        _referenceService
            .Setup(r => r.FindReferencingRulesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Guid>());

        _sut = Sync(Rearms.Unannounced());
    }

    private TrackerAlertRuleSyncService Sync(AlertRuleRearm rearm) =>
        new(
            new SuppliedContextFactory(() => new NocturneDbContext(_options) { TenantId = _tenantId }),
            _classifier.Object,
            _referenceService.Object,
            rearm,
            new AlertRuleRetirement(_excursionTracker.Object, _resolutionHandler.Object, Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            _clock,
            NullLogger<TrackerAlertRuleSyncService>.Instance, AccountLinkRoutes.Off);

    private readonly Mock<IRuleScopeClassifier> _classifier = new();
    private readonly Mock<IAlertReferenceService> _referenceService = new();
    private readonly Mock<IExcursionTracker> _excursionTracker = new();
    private readonly Mock<IExcursionResolutionHandler> _resolutionHandler = new();

    private NocturneDbContext Db() => new(_options) { TenantId = _tenantId };

    private readonly Guid _definitionOwner = Guid.NewGuid();

    private async Task AddMemberAsync(Guid subjectId, bool isSystemSubject = false, bool isOwner = false)
    {
        await using var db = Db();
        if (await db.Subjects.AnyAsync(s => s.Id == subjectId))
            return;
        var membership = new TenantMemberEntity
        {
            Id = Guid.NewGuid(), TenantId = _tenantId, SubjectId = subjectId, DirectPermissions = ["*"],
        };
        db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Member", IsSystemSubject = isSystemSubject });
        db.TenantMembers.Add(membership);
        if (isOwner)
        {
            var role = new TenantRoleEntity { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Owner", Slug = "owner" };
            db.TenantRoles.Add(role);
            db.TenantMemberRoles.Add(new TenantMemberRoleEntity
            {
                Id = Guid.NewGuid(), TenantMemberId = membership.Id, TenantRoleId = role.Id,
            });
        }
        await db.SaveChangesAsync();
    }

    private async Task<TrackerDefinitionEntity> SeedDefinitionAsync(
        TrackerMode mode = TrackerMode.Duration,
        int? lifespanHours = 240,
        TrackerCategory category = TrackerCategory.Consumable,
        double? lowReservoirUnits = null,
        NotificationUrgency lowReservoirUrgency = NotificationUrgency.Warn,
        string? userId = null,
        string name = "Sensor",
        params TrackerNotificationThresholdEntity[] thresholds)
    {
        if (userId is null)
            await AddMemberAsync(_definitionOwner);

        await using var db = Db();
        var definition = new TrackerDefinitionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CreatedBy = userId ?? _definitionOwner.ToString(),
            Name = name,
            Mode = mode,
            LifespanHours = lifespanHours,
            Category = category,
            LowReservoirUnits = lowReservoirUnits,
            LowReservoirUrgency = lowReservoirUrgency,
        };
        foreach (var threshold in thresholds)
        {
            threshold.Id = threshold.Id == Guid.Empty ? Guid.NewGuid() : threshold.Id;
            threshold.TenantId = _tenantId;
            threshold.TrackerDefinitionId = definition.Id;
            definition.NotificationThresholds.Add(threshold);
        }
        db.TrackerDefinitions.Add(definition);
        await db.SaveChangesAsync();
        return definition;
    }

    private static TrackerNotificationThresholdEntity Threshold(
        int hours,
        NotificationUrgency urgency = NotificationUrgency.Warn,
        string? description = null) => new()
    {
        Hours = hours,
        Urgency = urgency,
        Description = description,
    };

    private static JsonElement Params(AlertRuleEntity rule) =>
        JsonSerializer.Deserialize<JsonElement>(rule.ConditionParams);

    [Fact]
    public async Task Sync_creates_one_managed_rule_per_threshold_with_baked_minutes()
    {
        var definition = await SeedDefinitionAsync(
            lifespanHours: 240,
            thresholds: [Threshold(228), Threshold(-12, NotificationUrgency.Urgent)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rules = await db.AlertRules.Include(r => r.Channels).OrderBy(r => r.Name).ToListAsync();
        rules.Should().HaveCount(2);
        rules.Should().OnlyContain(r =>
            r.ManagedBy == $"tracker:{definition.Id}"
            && r.ConditionType == AlertConditionType.TrackerAge
            && r.IsEnabled);

        // Positive threshold: hours * 60. Negative duration threshold: (lifespan + hours) * 60.
        foreach (var rule in rules)
        {
            var p = Params(rule);
            p.GetProperty("tracker_definition_id").GetGuid().Should().Be(definition.Id);
            p.GetProperty("operator").GetString().Should().Be(">=");
            p.GetProperty("minutes").GetInt32().Should().Be(228 * 60);
        }

        var thresholds = await db.TrackerNotificationThresholds.ToListAsync();
        thresholds.Should().OnlyContain(t => t.AlertRuleId != null);
    }

    [Fact]
    public async Task Sync_stamps_new_rules_and_channels_with_the_clock()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(12)]);
        var created = _clock.GetUtcNow().UtcDateTime;

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
        rule.CreatedAt.Should().Be(created);
        rule.UpdatedAt.Should().Be(created);
        rule.Channels.Should().ContainSingle().Which.CreatedAt.Should().Be(created);
    }

    [Fact]
    public async Task Resync_moves_updated_at_to_the_clock_and_keeps_created_at()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(12)]);
        var created = _clock.GetUtcNow().UtcDateTime;
        await _sut.SyncDefinitionAsync(definition.Id);
        _clock.Advance(TimeSpan.FromHours(3));

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rule = await db.AlertRules.SingleAsync();
        rule.CreatedAt.Should().Be(created);
        rule.UpdatedAt.Should().Be(created.AddHours(3));
    }

    [Fact]
    public async Task Sync_routes_every_threshold_to_the_definition_creator_in_app_and_never_to_web_push()
    {
        var definition = await SeedDefinitionAsync(
            thresholds:
            [
                Threshold(1, NotificationUrgency.Info),
                Threshold(2, NotificationUrgency.Urgent),
            ]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rules = await db.AlertRules.Include(r => r.Channels).ToListAsync();

        var info = rules.Single(r => Params(r).GetProperty("minutes").GetInt32() == 60);
        info.Severity.Should().Be(AlertRuleSeverity.Info);
        info.AllowThroughDnd.Should().BeFalse();
        info.ClientConfiguration.Should().Be("{}");
        var urgent = rules.Single(r => Params(r).GetProperty("minutes").GetInt32() == 120);
        urgent.Severity.Should().Be(AlertRuleSeverity.Critical);
        urgent.AllowThroughDnd.Should().BeFalse();

        foreach (var rule in new[] { info, urgent })
        {
            rule.Channels.Should().ContainSingle()
                .Which.Should().Match<AlertRuleChannelEntity>(c =>
                    c.ChannelType == ChannelType.InApp && c.Destination == definition.CreatedBy);
        }
    }

    [Fact]
    public async Task Sync_event_mode_keeps_negative_minutes_relative_to_schedule()
    {
        var definition = await SeedDefinitionAsync(
            mode: TrackerMode.Event,
            lifespanHours: null,
            thresholds: [Threshold(-24)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rule = await db.AlertRules.SingleAsync();
        Params(rule).GetProperty("minutes").GetInt32().Should().Be(-24 * 60);
    }

    [Fact]
    public async Task Sync_skips_negative_duration_threshold_without_lifespan()
    {
        var definition = await SeedDefinitionAsync(
            lifespanHours: null,
            thresholds: [Threshold(-12)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(240)]
    [InlineData(null)]
    public async Task Sync_a_threshold_of_0_hours_fires_at_the_start_with_or_without_a_lifespan(int? lifespanHours)
    {
        var definition = await SeedDefinitionAsync(lifespanHours: lifespanHours, thresholds: [Threshold(0)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        Params(await db.AlertRules.SingleAsync()).GetProperty("minutes").GetInt32().Should().Be(0);
    }

    /// <summary>
    /// "4 hours before the end" has no time once the lifespan is cleared, but the rule and the channels
    /// chosen for it stay, for when the lifespan is set again.
    /// </summary>
    [Fact]
    public async Task Resync_keeps_the_rule_of_a_threshold_that_lost_its_lifespan()
    {
        var definition = await SeedDefinitionAsync(lifespanHours: 240, thresholds: [Threshold(-4)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid rule;
        await using (var db = Db())
        {
            rule = (await db.AlertRules.SingleAsync()).Id;
            (await db.TrackerDefinitions.SingleAsync()).LifespanHours = null;
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var after = Db();
        var kept = await after.AlertRules.Include(r => r.Channels).SingleAsync();
        kept.Id.Should().Be(rule);
        kept.IsEnabled.Should().BeTrue();
        kept.Channels.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Resync_preserves_user_edited_channels_and_enabled_state()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid ruleId;
        await using (var db = Db())
        {
            var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
            ruleId = rule.Id;
            rule.IsEnabled = false;
            rule.Channels.Add(new AlertRuleChannelEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertRuleId = rule.Id,
                ChannelType = ChannelType.Telegram,
                Destination = "@someone",
                SortOrder = 2,
            });
            await db.SaveChangesAsync();
        }

        // Change the threshold hours and re-sync: condition is overwritten, user edits stay.
        await using (var db = Db())
        {
            var threshold = await db.TrackerNotificationThresholds.SingleAsync();
            threshold.Hours = 48;
            await db.SaveChangesAsync();
        }
        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
            rule.Id.Should().Be(ruleId);
            Params(rule).GetProperty("minutes").GetInt32().Should().Be(48 * 60);
            rule.IsEnabled.Should().BeFalse();
            rule.Channels.Should().Contain(c => c.ChannelType == ChannelType.Telegram);
        }
    }

    [Fact]
    public async Task Resync_adopts_orphaned_rules_after_wholesale_threshold_replacement()
    {
        // The threshold editor replaces the whole list with fresh rows (new ids, null
        // AlertRuleId); an unchanged threshold must keep its rule and channel edits.
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid originalRuleId;
        await using (var db = Db())
        {
            var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
            originalRuleId = rule.Id;
            rule.Channels.Add(new AlertRuleChannelEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                AlertRuleId = rule.Id,
                ChannelType = ChannelType.Webhook,
                Destination = "https://example.test/hook",
                SortOrder = 5,
            });

            var old = await db.TrackerNotificationThresholds.SingleAsync();
            db.TrackerNotificationThresholds.Remove(old);
            db.TrackerNotificationThresholds.Add(new TrackerNotificationThresholdEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                TrackerDefinitionId = definition.Id,
                Hours = 24,
                Urgency = NotificationUrgency.Warn,
            });
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
            rule.Id.Should().Be(originalRuleId);
            rule.Channels.Should().Contain(c => c.ChannelType == ChannelType.Webhook);
            (await db.TrackerNotificationThresholds.SingleAsync()).AlertRuleId.Should().Be(originalRuleId);
        }
    }

    /// <summary>
    /// The editor replaces thresholds at 24 and 48 hours. Each new threshold takes the rule that was at
    /// its hours, else the earliest rule left, in order of hours, and no two take the same one, so a
    /// rule's channels and open excursion stay with the step they belong to.
    /// </summary>
    [Theory]
    [InlineData(new[] { 12, 36 }, new[] { 24, 48 })]
    [InlineData(new[] { 12, 24 }, new[] { 48, 24 })]
    [InlineData(new[] { 24, 40 }, new[] { 24, 48 })]
    [InlineData(new[] { 48 }, new[] { 48 })]
    public async Task Resync_gives_each_replaced_threshold_the_rule_of_its_hours_or_the_earliest_left(
        int[] replacements, int[] rulesWereAt)
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24), Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        static string Webhook(int hours) => $"https://example.test/{hours}";
        var ruleAt = new Dictionary<int, Guid>();
        await using (var db = Db())
        {
            foreach (var rule in await db.AlertRules.ToListAsync())
            {
                var hours = Params(rule).GetProperty("minutes").GetInt32() / 60;
                ruleAt[hours] = rule.Id;
                db.AlertRuleChannels.Add(new AlertRuleChannelEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = _tenantId,
                    AlertRuleId = rule.Id,
                    ChannelType = ChannelType.Webhook,
                    Destination = Webhook(hours),
                    SortOrder = 5,
                });
            }
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            foreach (var hours in replacements)
            {
                var threshold = Threshold(hours);
                threshold.Id = Guid.NewGuid();
                threshold.TenantId = _tenantId;
                threshold.TrackerDefinitionId = definition.Id;
                db.TrackerNotificationThresholds.Add(threshold);
            }
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var after = Db();
        var ruleOf = await after.TrackerNotificationThresholds.ToDictionaryAsync(t => t.Hours, t => t.AlertRuleId);
        var rules = await after.AlertRules.Include(r => r.Channels).ToDictionaryAsync(r => r.Id);
        rules.Should().HaveCount(replacements.Length);
        foreach (var (hours, wasAt) in replacements.Zip(rulesWereAt))
        {
            ruleOf[hours].Should().Be(ruleAt[wasAt], "the threshold at {0} hours takes the rule that was at {1}", hours, wasAt);
            var rule = rules[ruleAt[wasAt]];
            Params(rule).GetProperty("minutes").GetInt32().Should().Be(hours * 60);
            rule.Channels.Where(c => c.ChannelType == ChannelType.Webhook).Select(c => c.Destination)
                .Should().Equal(Webhook(wasAt));
        }
    }

    [Fact]
    public async Task Resync_deletes_rules_for_removed_thresholds()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24), Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid? ruleOfTheOther;
        await using (var db = Db())
        {
            var removed = await db.TrackerNotificationThresholds.FirstAsync(t => t.Hours == 24);
            ruleOfTheOther = (await db.TrackerNotificationThresholds.SingleAsync(t => t.Hours == 48)).AlertRuleId;
            db.TrackerNotificationThresholds.Remove(removed);
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db2 = Db())
        {
            var rules = await db2.AlertRules.ToListAsync();
            rules.Should().HaveCount(1);
            rules[0].Id.Should().Be(ruleOfTheOther!.Value, "a threshold that has a rule keeps it, with its open alert");
            Params(rules[0]).GetProperty("minutes").GetInt32().Should().Be(48 * 60);
        }
    }

    [Fact]
    public async Task Resync_gives_an_added_threshold_a_rule_of_its_own_and_leaves_the_other_its_rule()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid first;
        await using (var db = Db())
        {
            first = (await db.AlertRules.SingleAsync()).Id;
            var added = Threshold(12);
            added.Id = Guid.NewGuid();
            added.TenantId = _tenantId;
            added.TrackerDefinitionId = definition.Id;
            db.TrackerNotificationThresholds.Add(added);
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var after = Db();
        var minutes = (await after.AlertRules.ToListAsync()).ToDictionary(r => r.Id, r => Params(r).GetProperty("minutes").GetInt32());
        minutes.Values.Should().BeEquivalentTo([12 * 60, 48 * 60]);
        minutes[first].Should().Be(48 * 60);
    }

    /// <summary>The rule's name is what a person reads in the alert.</summary>
    [Theory]
    [InlineData(TrackerMode.Duration, 24, "Change it", "Sensor: Change it")]
    [InlineData(TrackerMode.Duration, 24, null, "Sensor: 24h elapsed")]
    [InlineData(TrackerMode.Duration, 0, null, "Sensor: 0h elapsed")]
    [InlineData(TrackerMode.Duration, -12, null, "Sensor: 12h before end")]
    [InlineData(TrackerMode.Event, -24, null, "Sensor: 24h before")]
    [InlineData(TrackerMode.Event, 2, null, "Sensor: 2h after")]
    public async Task Sync_names_a_rule_by_its_thresholds_description_else_by_when_it_alerts(
        TrackerMode mode, int hours, string? description, string expected)
    {
        var definition = await SeedDefinitionAsync(
            mode: mode,
            lifespanHours: mode == TrackerMode.Event ? null : 240,
            thresholds: [Threshold(hours, description: description)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.SingleAsync()).Name.Should().Be(expected);
    }

    [Fact]
    public async Task DeleteRulesForDefinition_removes_all_managed_rules()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24), Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        await _sut.DeleteRulesForDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Resync_edited_hours_updates_the_rule_in_place_via_positional_adoption()
    {
        // Wholesale replacement AND changed hours: the rule must be updated, not
        // delete+recreated (deletion cascades the open excursion and drops channel edits).
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid originalRuleId;
        await using (var db = Db())
        {
            originalRuleId = (await db.AlertRules.SingleAsync()).Id;
            var old = await db.TrackerNotificationThresholds.SingleAsync();
            db.TrackerNotificationThresholds.Remove(old);
            db.TrackerNotificationThresholds.Add(new TrackerNotificationThresholdEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                TrackerDefinitionId = definition.Id,
                Hours = 36,
                Urgency = NotificationUrgency.Warn,
            });
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.SingleAsync();
            rule.Id.Should().Be(originalRuleId);
            Params(rule).GetProperty("minutes").GetInt32().Should().Be(36 * 60);
        }
    }

    private async Task HoldRearmAsync(Guid ruleId)
    {
        await using var db = Db();
        db.AlertTrackerState.Add(new AlertTrackerStateEntity
        {
            AlertRuleId = ruleId, TenantId = _tenantId, State = "idle", AwaitingRearm = true,
        });
        await db.SaveChangesAsync();
    }

    private async Task<bool> AwaitingRearmAsync(Guid ruleId)
    {
        await using var db = Db();
        return (await db.AlertTrackerState.SingleAsync(s => s.AlertRuleId == ruleId)).AwaitingRearm;
    }

    [Fact]
    public async Task Resync_drops_the_rearm_hold_only_of_a_rule_whose_condition_changed()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid ruleId;
        await using (var db = Db())
            ruleId = (await db.AlertRules.SingleAsync()).Id;
        await HoldRearmAsync(ruleId);

        await _sut.SyncDefinitionAsync(definition.Id);
        (await AwaitingRearmAsync(ruleId)).Should().BeTrue("the condition is unchanged");

        await using (var db = Db())
        {
            (await db.TrackerNotificationThresholds.SingleAsync()).Hours = 48;
            await db.SaveChangesAsync();
        }
        await _sut.SyncDefinitionAsync(definition.Id);
        (await AwaitingRearmAsync(ruleId)).Should().BeFalse();
    }

    [Fact]
    public async Task Resync_drops_the_rearm_hold_of_a_reservoir_rule_only_when_its_units_changed()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir, lowReservoirUnits: 20, thresholds: [Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid level;
        Guid age;
        await using (var db = Db())
        {
            level = (await db.AlertRules.SingleAsync(r => r.ConditionType == AlertConditionType.Reservoir)).Id;
            age = (await db.AlertRules.SingleAsync(r => r.ConditionType == AlertConditionType.TrackerAge)).Id;
        }
        await HoldRearmAsync(level);
        await HoldRearmAsync(age);

        await using (var db = Db())
        {
            (await db.TrackerDefinitions.SingleAsync()).Name = "Renamed";
            await db.SaveChangesAsync();
        }
        await _sut.SyncDefinitionAsync(definition.Id);
        (await AwaitingRearmAsync(level)).Should().BeTrue("a rename leaves the condition as it was");

        await using (var db = Db())
        {
            (await db.TrackerDefinitions.SingleAsync()).LowReservoirUnits = 15;
            await db.SaveChangesAsync();
        }
        await _sut.SyncDefinitionAsync(definition.Id);
        (await AwaitingRearmAsync(level)).Should().BeFalse();
        (await AwaitingRearmAsync(age)).Should().BeTrue("the age rule's condition never changed");
    }

    /// <summary>A reservoir already below the level alerts when the rule is made, not at the next upload.</summary>
    [Fact]
    public async Task Sync_has_every_rule_it_creates_evaluated()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir, lowReservoirUnits: 20, thresholds: [Threshold(48)]);
        var evaluated = new List<Guid>();
        var evaluator = new Mock<ICanonicalAlertEvaluator>();
        evaluator
            .Setup(e => e.EvaluateAsync(It.IsAny<MovedFacts>(), It.IsAny<ReadingReport>(), It.IsAny<CancellationToken>()))
            .Callback((MovedFacts moved, ReadingReport _, CancellationToken _) => evaluated.AddRange(moved.Rules))
            .ReturnsAsync(true);
        await using var services = new ServiceCollection()
            .AddScoped<ITenantAccessor, HttpContextTenantAccessor>()
            .AddScoped(_ => evaluator.Object)
            .BuildServiceProvider();
        using var scheduler = new AlertFactEvaluationScheduler(
            services.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<AlertFactEvaluationScheduler>.Instance);
        var tenant = new HttpContextTenantAccessor();
        tenant.SetTenant(new TenantContext(_tenantId, "tracker", "Tracker", IsActive: true, IsDemo: false));

        await Sync(new AlertRuleRearm(new AlertRuleEvaluationGate(), scheduler, tenant)).SyncDefinitionAsync(definition.Id);
        await scheduler.StoppedAsync(CancellationToken.None).WaitAsync(Eventually.DefaultPatience);

        await using var db = Db();
        var created = await db.AlertRules.Select(r => r.Id).ToListAsync();
        created.Should().HaveCount(2);
        evaluated.Should().BeEquivalentTo(created);
    }

    [Fact]
    public async Task Disabling_a_referenced_orphan_drops_its_rearm_hold()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid ruleId;
        await using (var db = Db())
            ruleId = (await db.AlertRules.SingleAsync()).Id;
        await HoldRearmAsync(ruleId);
        _referenceService
            .Setup(r => r.FindReferencingRulesAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Guid.NewGuid()]);

        await _sut.DeleteRulesForDefinitionAsync(definition.Id);

        (await AwaitingRearmAsync(ruleId)).Should().BeFalse();
    }

    [Fact]
    public async Task Resync_disabling_a_referenced_orphan_closes_its_excursion_while_the_rule_is_off()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid ruleId;
        await using (var db = Db())
        {
            ruleId = (await db.AlertRules.SingleAsync()).Id;
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            await db.SaveChangesAsync();
        }
        _referenceService
            .Setup(r => r.FindReferencingRulesAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Guid.NewGuid()]);
        var closed = new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, Guid.NewGuid(), ExcursionCloseReason.RuleDisabled);
        _excursionTracker
            .Setup(t => t.CloseDisabledAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(closed);

        await _sut.SyncDefinitionAsync(definition.Id);

        _excursionTracker.Verify(
            t => t.CloseDisabledAsync(ruleId, It.IsAny<CancellationToken>()),
            Times.Once);
        _resolutionHandler.Verify(
            h => h.HandleClosedAsync(closed, _tenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Resync_deleting_an_orphaned_rule_closes_its_excursion_before_removal()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        Guid ruleId;
        await using (var db = Db())
        {
            ruleId = (await db.AlertRules.SingleAsync()).Id;
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            await db.SaveChangesAsync();
        }

        var closed = new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, Guid.NewGuid(), ExcursionCloseReason.RuleDisabled);
        var ruleExistedAtClose = false;
        _excursionTracker
            .Setup(t => t.ForceCloseAsync(ruleId, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                using var probe = new NocturneDbContext(_options) { TenantId = _tenantId };
                ruleExistedAtClose = probe.AlertRules.AsNoTracking().Any(r => r.Id == ruleId);
            })
            .ReturnsAsync(closed);

        await _sut.SyncDefinitionAsync(definition.Id);

        _excursionTracker.Verify(
            t => t.ForceCloseAsync(ruleId, ExcursionCloseReason.RuleDisabled, It.IsAny<CancellationToken>()),
            Times.Once);
        _resolutionHandler.Verify(
            h => h.HandleClosedAsync(closed, _tenantId, It.IsAny<CancellationToken>()), Times.Once);
        ruleExistedAtClose.Should().BeTrue("the close must run while the rule still exists");
        await using (var db = Db())
            (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Resync_deleting_a_disabled_orphan_closes_nothing()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);
        await using (var db = Db())
        {
            (await db.AlertRules.SingleAsync()).IsEnabled = false;
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        _excursionTracker.Verify(
            t => t.ForceCloseAsync(
                It.IsAny<Guid>(), It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _excursionTracker.Verify(
            t => t.CloseDisabledAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _resolutionHandler.Verify(
            h => h.HandleClosedAsync(
                It.IsAny<ExcursionTransition>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
        await using (var db = Db())
            (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Resync_keeping_a_rule_enabled_closes_nothing()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        await _sut.SyncDefinitionAsync(definition.Id);

        _excursionTracker.Verify(
            t => t.ForceCloseAsync(
                It.IsAny<Guid>(), It.IsAny<ExcursionCloseReason>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _excursionTracker.Verify(
            t => t.CloseDisabledAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _resolutionHandler.Verify(
            h => h.HandleClosedAsync(
                It.IsAny<ExcursionTransition>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Orphan_referenced_by_alert_state_rule_is_disabled_not_deleted()
    {
        var definition = await SeedDefinitionAsync(thresholds: [Threshold(24)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid ruleId;
        await using (var db = Db())
        {
            ruleId = (await db.AlertRules.SingleAsync()).Id;
            db.TrackerNotificationThresholds.RemoveRange(await db.TrackerNotificationThresholds.ToListAsync());
            await db.SaveChangesAsync();
        }

        _referenceService
            .Setup(r => r.FindReferencingRulesAsync(ruleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Guid.NewGuid()]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.SingleAsync();
            rule.Id.Should().Be(ruleId);
            rule.IsEnabled.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Sync_routes_a_definition_owned_by_the_device_account_to_the_tenants_owner()
    {
        var devices = Guid.NewGuid();
        var owner = Guid.NewGuid();
        await AddMemberAsync(devices, isSystemSubject: true);
        await AddMemberAsync(owner, isOwner: true);
        var definition = await SeedDefinitionAsync(userId: devices.ToString(), thresholds: [Threshold(1)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rule = await db.AlertRules.Include(r => r.Channels).SingleAsync();
        rule.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(owner.ToString());
    }

    [Fact]
    public async Task Sync_reservoir_definition_with_units_creates_level_rule_alongside_age_rules()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 20,
            lowReservoirUrgency: NotificationUrgency.Urgent,
            thresholds: [Threshold(48)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        var rules = await db.AlertRules.Include(r => r.Channels).ToListAsync();
        rules.Should().HaveCount(2);
        rules.Should().OnlyContain(r => r.ManagedBy == $"tracker:{definition.Id}" && r.IsEnabled);

        var level = rules.Single(r => r.ConditionType == AlertConditionType.Reservoir);
        var p = Params(level);
        p.GetProperty("operator").GetString().Should().Be("<");
        p.GetProperty("value").GetDouble().Should().Be(20);
        level.Severity.Should().Be(AlertRuleSeverity.Critical);
        level.Channels.Should().ContainSingle()
            .Which.Should().Match<AlertRuleChannelEntity>(c =>
                c.ChannelType == ChannelType.InApp && c.Destination == definition.CreatedBy);

        rules.Should().ContainSingle(r => r.ConditionType == AlertConditionType.TrackerAge);
    }

    [Fact]
    public async Task Resync_edited_units_updates_level_rule_in_place()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 20);
        await _sut.SyncDefinitionAsync(definition.Id);

        Guid ruleId;
        await using (var db = Db())
        {
            var rule = await db.AlertRules.SingleAsync();
            ruleId = rule.Id;
            rule.IsEnabled = false;

            var def = await db.TrackerDefinitions.SingleAsync();
            def.LowReservoirUnits = 15.5;
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.SingleAsync();
            rule.Id.Should().Be(ruleId);
            Params(rule).GetProperty("value").GetDouble().Should().Be(15.5);
            // User-edited enabled state survives the resync.
            rule.IsEnabled.Should().BeFalse();
        }
    }

    [Fact]
    public async Task Resync_cleared_units_removes_level_rule_but_keeps_age_rules()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 20,
            thresholds: [Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            (await db.TrackerDefinitions.SingleAsync()).LowReservoirUnits = null;
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db2 = Db())
        {
            var rules = await db2.AlertRules.ToListAsync();
            rules.Should().ContainSingle().Which.ConditionType.Should().Be(AlertConditionType.TrackerAge);
        }
    }

    [Fact]
    public async Task Sync_non_reservoir_category_ignores_units()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Sensor,
            lowReservoirUnits: 20);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Sync_adopts_preexisting_managed_reservoir_rule()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 10);

        Guid preexistingId;
        await using (var db = Db())
        {
            var rule = new AlertRuleEntity
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                Name = "old name",
                ConditionType = AlertConditionType.Reservoir,
                ConditionParams = """{"schema_version":2,"operator":"<","value":25}""",
                Severity = AlertRuleSeverity.Info,
                ManagedBy = $"tracker:{definition.Id}",
                IsEnabled = true,
            };
            preexistingId = rule.Id;
            db.AlertRules.Add(rule);
            await db.SaveChangesAsync();
        }

        await _sut.SyncDefinitionAsync(definition.Id);

        await using (var db = Db())
        {
            var rule = await db.AlertRules.SingleAsync();
            rule.Id.Should().Be(preexistingId);
            Params(rule).GetProperty("value").GetDouble().Should().Be(10);
            rule.Severity.Should().Be(AlertRuleSeverity.Warning);
        }
    }

    [Fact]
    public async Task DeleteRulesForDefinition_removes_level_rule_too()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 20,
            thresholds: [Threshold(48)]);
        await _sut.SyncDefinitionAsync(definition.Id);

        await _sut.DeleteRulesForDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_threshold_rule_name_cut_to_the_column_never_ends_on_half_a_surrogate_pair()
    {
        var definition = await SeedDefinitionAsync(
            name: new string('a', ColumnLengths.AlertRule.Name - 1) + "\U0001F600",
            thresholds: [Threshold(12)]);

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.SingleAsync()).Name.Should().Be(new string('a', ColumnLengths.AlertRule.Name - 1));
    }

    [Fact]
    public async Task A_low_reservoir_rule_name_cut_to_the_column_never_ends_on_half_a_surrogate_pair()
    {
        var definition = await SeedDefinitionAsync(
            category: TrackerCategory.Reservoir,
            lowReservoirUnits: 20,
            name: new string('a', ColumnLengths.AlertRule.Name - 1) + "\U0001F600");

        await _sut.SyncDefinitionAsync(definition.Id);

        await using var db = Db();
        (await db.AlertRules.SingleAsync(r => r.ConditionType == AlertConditionType.Reservoir)).Name
            .Should().Be(new string('a', ColumnLengths.AlertRule.Name - 1));
    }
}
