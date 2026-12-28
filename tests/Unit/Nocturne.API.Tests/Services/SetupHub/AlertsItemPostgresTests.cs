using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Relay;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Services.SetupHub.Items;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

/// <summary>
/// When the setup hub's Alerts item is done, when it is shown open again and what it says then, on
/// PostgreSQL under the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class AlertsItemPostgresTests(AlertsItemPostgresTests.Database database) : IClassFixture<AlertsItemPostgresTests.Database>
{
    private const string TelegramId = "864203571";

    public sealed class Database() : MigratedDatabase("alerts_item");

    private static readonly (ChannelType Type, string Destination) Discord = (ChannelType.DiscordChannel, "1234567890123456789");
    private static readonly (ChannelType Type, string Destination) Webhook = (ChannelType.Webhook, "https://example.invalid/alerts");
    private static readonly (ChannelType Type, string Destination) Telegram = (ChannelType.TelegramDm, TelegramId);

    private static DateTime Yesterday => DateTime.UtcNow.AddDays(-1);

    private static AlertsProblem NotSent(AlertsProblemCause cause, string? rule) => new(cause, NotSent: true, rule);

    private sealed class Site(AlertsItemPostgresTests tests, Guid tenant, Guid owner, TestRelayGate relay)
    {
        public Guid Tenant => tenant;
        public (ChannelType Type, string Destination) ThisDevice => (ChannelType.InApp, owner.ToString());
        public TestRelayGate Relay => relay;

        /// <summary>The membership store the check reads; the hub's own reads keep the real one.</summary>
        public ITenantMembershipRepository? CheckMembers { get; set; }

        public Mock<IAlertDeliveryService> Delivery { get; } = new();

        private SuppliedContextFactory Contexts => new(Context);

        public NocturneDbContext Context() => TestContexts.Context(tests.ConnectionString, tenant);

        public SetupHubService Hub => new(
            Contexts, new TenantRepository(Contexts), new TenantMembershipRepository(Contexts, AccountLinkRoutes.Off),
            [new AlertsItem(AlertDeliveryChecks.Over(Contexts, relay, CheckMembers))], SetupHubServiceTests.NoGaps());

        public AlertSetupService Setup => new(
            Contexts, new TenantRepository(Contexts),
            Mock.Of<ITenantGlucoseUnits>(u => u.ResolveAsync(It.IsAny<CancellationToken>()) == Task.FromResult("mg/dl")),
            new TenantMembershipRepository(Contexts, AccountLinkRoutes.Off),
            new SubjectRepository(Contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRuleRepository(Contexts, TimeProvider.System),
            Mock.Of<IRuleScopeClassifier>(), Mock.Of<ISecretEncryptionService>(), Delivery.Object,
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System, relay, AlertDeliveryChecks.Over(Contexts, relay, CheckMembers));

        public Task<SetupHubStatus> ReadAsync() => Hub.GetAsync(owner, CancellationToken.None);

        public async Task<SetupHubItem> ItemAsync() => (await ReadAsync()).Items.Single(i => i.Key == SetupHubItemKey.Alerts);

        public async Task<SetupHubItemState> StoredAsync()
        {
            await using var db = Context();
            return (await db.SetupHubItems.AsNoTracking().SingleAsync(i => i.ItemKey == SetupHubItemKey.Alerts)).State;
        }

        public async Task<Guid> RuleAsync(
            string name, StarterAlertKind? starter, (ChannelType Type, string Destination)[] channels,
            bool enabled = true, string? managedBy = null)
        {
            await using var db = Context();
            var rule = new AlertRuleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                Name = name,
                StarterKind = starter,
                IsEnabled = enabled,
                ManagedBy = managedBy,
                SortOrder = starter is { } kind ? (int)kind : 10,
                ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
            };
            db.AlertRules.Add(rule);
            await db.SaveChangesAsync();
            await ChannelsAsync(rule.Id, channels);
            return rule.Id;
        }

        /// <summary>Replaces the channels of the rule, as an edit that sends it elsewhere does.</summary>
        public async Task ChannelsAsync(Guid rule, params (ChannelType Type, string Destination)[] channels)
        {
            await using var db = Context();
            await db.AlertRuleChannels.Where(c => c.AlertRuleId == rule).ExecuteDeleteAsync();
            db.AlertRuleChannels.AddRange(channels.Select((c, i) => new AlertRuleChannelEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                AlertRuleId = rule,
                ChannelType = c.Type,
                Destination = c.Destination,
                SortOrder = i,
            }));
            await db.SaveChangesAsync();
        }

        /// <summary>The four starter rules, all on, each sending to <paramref name="channels"/>.</summary>
        public async Task<Dictionary<StarterAlertKind, Guid>> StartersAsync(params (ChannelType Type, string Destination)[] channels)
        {
            var ids = new Dictionary<StarterAlertKind, Guid>();
            foreach (var kind in Enum.GetValues<StarterAlertKind>())
                ids[kind] = await RuleAsync(kind.ToString(), kind, channels);
            return ids;
        }

        public async Task StopAsync((ChannelType Type, string Destination) channel, Guid? rule = null, DateTime? at = null)
        {
            await using var db = Context();
            await db.AlertRuleChannels
                .Where(c => c.ChannelType == channel.Type && c.Destination == channel.Destination && (rule == null || c.AlertRuleId == rule))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.StopsAt, at ?? Yesterday));
        }

        public async Task EnableAsync(bool on, params Guid[] rules)
        {
            await using var db = Context();
            await db.AlertRules.Where(r => rules.Contains(r.Id)).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsEnabled, on));
        }

        /// <summary>A test alert of <paramref name="rule"/> sent to <paramref name="channels"/>, and its deliveries in that order.</summary>
        public async Task<(Guid Instance, Guid[] Deliveries)> SendTestAsync(
            Guid rule, params (ChannelType Type, string Destination)[] channels)
        {
            await using var db = Context();
            var excursion = new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                AlertRuleId = rule,
                StartedAt = DateTime.UtcNow,
                EndedAt = DateTime.UtcNow,
            };
            var instance = new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                AlertExcursionId = excursion.Id,
                Status = "test",
                TriggeredAt = DateTime.UtcNow,
                IsTest = true,
            };
            var deliveries = channels.Select(c => new AlertDeliveryEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                AlertInstanceId = instance.Id,
                ChannelType = c.Type,
                Destination = c.Destination,
                Status = "delivered",
                IsTest = true,
            }).ToList();
            db.AlertExcursions.Add(excursion);
            db.AlertInstances.Add(instance);
            db.AlertDeliveries.AddRange(deliveries);
            await db.SaveChangesAsync();
            return (instance.Id, [.. deliveries.Select(d => d.Id)]);
        }

        public Task<AlertSetupStatus> ConfirmAsync(Guid instance, params Guid[]? arrived) =>
            Setup.ConfirmReceivedAsync(owner, instance, arrived, acknowledgedOpenPageOnly: true, CancellationToken.None);

        public async Task TestedAsync(Guid rule, params (ChannelType Type, string Destination)[] channels) =>
            await ConfirmAsync((await SendTestAsync(rule, channels)).Instance, null);

        public async Task LinkTelegramAsync()
        {
            await using var db = Context();
            db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
            {
                Id = Guid.CreateVersion7(),
                Platform = "telegram",
                PlatformUserId = TelegramId,
                TenantId = tenant,
                NocturneUserId = owner,
                Label = tenant.ToString("N"),
            });
            await db.SaveChangesAsync();
        }

        public async Task UnlinkTelegramAsync()
        {
            await using var db = Context();
            await db.ChatIdentityDirectory.Where(d => d.TenantId == tenant).ExecuteDeleteAsync();
        }

        public async Task SqlAsync(string set)
        {
            await using var db = Context();
#pragma warning disable EF1002 // The text is a constant of the test.
            await db.Database.ExecuteSqlRawAsync($"UPDATE tenants SET {set} WHERE id = {{0}}", tenant);
#pragma warning restore EF1002
        }

        public Task CaregiverAsync() => SqlAsync("patient_relationship = 'Caregiver'");

        public Task EnrolAsync() => SqlAsync("setup_hub_enrolled_at = now()");

        public async Task ShouldBeDoneAsync(string because = "")
        {
            var item = await ItemAsync();
            item.State.Should().Be(SetupHubItemState.Done, because);
            item.AlertsProblem.Should().BeNull();
            item.CanSetAside.Should().BeTrue();
        }

        /// <summary>Shown open for <paramref name="problem"/>, while what is stored stays done.</summary>
        public async Task ShouldHaveLapsedAsync(AlertsProblem problem, string because = "")
        {
            var item = await ItemAsync();
            item.State.Should().Be(SetupHubItemState.Open, because);
            item.AlertsProblem.Should().Be(problem);
            item.CanSetAside.Should().BeFalse("an item stored as done cannot be set aside");
            (await StoredAsync()).Should().Be(SetupHubItemState.Done);
        }
    }

    private string ConnectionString => database.AppConnectionString;

    private async Task<Site> CreateAsync(TestRelayGate? relay = null)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"alerts-{tenant:N}", "alerts-item");
        }
        await using var db = TestContexts.Context(ConnectionString, tenant);
        var owner = await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: "Owner");
        return new Site(this, tenant, owner, relay ?? TestRelayGate.Off);
    }

    /// <summary>A site whose starter rules send to <paramref name="channels"/> and whose test arrived, so the item is done.</summary>
    private async Task<(Site Site, Dictionary<StarterAlertKind, Guid> Rules)> DoneAsync(
        TestRelayGate? relay, params (ChannelType Type, string Destination)[] channels)
    {
        var site = await CreateAsync(relay);
        var rules = await site.StartersAsync(channels);
        await site.TestedAsync(rules[StarterAlertKind.UrgentLow], channels);
        await site.ShouldBeDoneAsync();
        return (site, rules);
    }

    private static RelayHealth Held(RelayHold hold) => hold switch
    {
        RelayHold.None => TestRelayGate.Up,
        RelayHold.TransportFailing => new(RelayHealthState.Degraded, RelayHold.None, null, new Dictionary<string, RelayTransportStatus>
        {
            ["discord"] = new() { Name = "discord", Ok = false },
        }),
        _ => new(RelayHealthState.Down, hold, null, new Dictionary<string, RelayTransportStatus>()),
    };

    public static TheoryData<RelayHold> EveryHold => new(Enum.GetValues<RelayHold>());

    [Theory]
    [MemberData(nameof(EveryHold))]
    public async Task A_relay_that_is_down_for_now_leaves_the_item_done_and_one_a_person_must_fix_does_not(RelayHold hold)
    {
        var (site, _) = await DoneAsync(TestRelayGate.Carrying(ChannelType.DiscordChannel), Discord);
        AlertsProblemCause? cause = hold switch
        {
            RelayHold.None or RelayHold.NotReachable or RelayHold.SendsFailing or RelayHold.TransportFailing => null,
            RelayHold.NotConnected => AlertsProblemCause.RelayNotConnected,
            RelayHold.KeyRefused => AlertsProblemCause.RelayKeyRefused,
            RelayHold.NoPlanToken => AlertsProblemCause.RelayNoPlanToken,
            RelayHold.PlanEnded => AlertsProblemCause.RelayPlanEnded,
            _ => throw new ArgumentOutOfRangeException(nameof(hold), hold, "Say whether the item stays done."),
        };

        site.Relay.Health = Held(hold);

        if (cause is { } expected)
            await site.ShouldHaveLapsedAsync(NotSent(expected, "UrgentLow"));
        else
            await site.ShouldBeDoneAsync();
        site.Relay.Health = TestRelayGate.Up;
        await site.ShouldBeDoneAsync("the relay sends again, and the confirmed test still stands");
    }

    [Fact]
    public async Task A_stopped_channel_opens_the_item_until_it_is_kept_and_no_new_test_is_needed()
    {
        var (site, _) = await DoneAsync(null, Discord);

        await site.StopAsync(Discord);
        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.Stopped, "UrgentLow"));

        await site.StopAsync(Discord, at: DateTime.UtcNow.AddDays(1));
        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task An_unlinked_account_opens_the_item_until_it_is_linked_again()
    {
        var site = await CreateAsync();
        await site.LinkTelegramAsync();
        var rules = await site.StartersAsync(Telegram);
        await site.TestedAsync(rules[StarterAlertKind.UrgentLow], Telegram);
        await site.ShouldBeDoneAsync();

        await site.UnlinkTelegramAsync();
        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.NoRecipient, "UrgentLow"));

        await site.LinkTelegramAsync();
        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task Members_that_cannot_be_read_do_not_open_the_item()
    {
        var site = await CreateAsync();
        await site.LinkTelegramAsync();
        var rules = await site.StartersAsync(Telegram);
        await site.TestedAsync(rules[StarterAlertKind.UrgentLow], Telegram);
        await site.ShouldBeDoneAsync();
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection lost"));

        site.CheckMembers = members.Object;

        await site.ShouldBeDoneAsync();
        members.Verify(m => m.ListLivePeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task A_stopped_channel_beside_a_tested_one_that_sends_leaves_the_item_done()
    {
        var (site, _) = await DoneAsync(null, Discord, Webhook);

        await site.StopAsync(Discord);

        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task One_starter_alert_that_reaches_no_one_opens_the_item_and_is_named_until_it_is_turned_off()
    {
        var (site, rules) = await DoneAsync(null, Discord);

        await site.StopAsync(Discord, rules[StarterAlertKind.High]);
        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.Stopped, "High"));

        await site.EnableAsync(false, rules[StarterAlertKind.High]);
        await site.ShouldBeDoneAsync("an alert that is off sends nothing anywhere");
    }

    [Fact]
    public async Task A_starter_alert_with_no_channel_opens_the_item()
    {
        var (site, rules) = await DoneAsync(null, Discord);

        await site.ChannelsAsync(rules[StarterAlertKind.Low]);

        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.NoChannel, "Low"));

        await site.ChannelsAsync(rules[StarterAlertKind.Low], (ChannelType.DeviceAction, DeviceKinds.Tv));
        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.NoChannel, "Low"), "a TV reaches no one");
    }

    [Fact]
    public async Task A_caregiver_needs_a_channel_that_sends_while_nocturne_is_closed_on_each_starter_alert()
    {
        var site = await CreateAsync();
        await site.CaregiverAsync();
        var rules = await site.StartersAsync(site.ThisDevice, Discord);
        await site.TestedAsync(rules[StarterAlertKind.UrgentLow], site.ThisDevice, Discord);
        await site.ShouldBeDoneAsync();

        await site.StopAsync(Discord);
        await site.ShouldHaveLapsedAsync(
            NotSent(AlertsProblemCause.Stopped, "UrgentLow"), "this device still shows the alert, but wakes no one");

        await site.StopAsync(Discord, at: DateTime.UtcNow.AddDays(1));
        await site.ChannelsAsync(rules[StarterAlertKind.NoReadings], site.ThisDevice);
        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.OnlyWhileOpen, NotSent: false, "NoReadings"));
    }

    [Fact]
    public async Task A_caregiver_is_told_that_the_channel_for_the_night_stopped_also_before_any_test()
    {
        var site = await CreateAsync();
        await site.CaregiverAsync();
        await site.StartersAsync(site.ThisDevice, Discord);
        await site.StopAsync(Discord);

        (await site.ItemAsync()).AlertsProblem.Should().Be(NotSent(AlertsProblemCause.Stopped, "UrgentLow"));
    }

    [Fact]
    public async Task A_test_goes_once_to_every_place_an_alert_that_is_on_sends_by_the_copy_that_still_sends()
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(Discord);
        await site.ChannelsAsync(rules[StarterAlertKind.High], Webhook, Discord);
        await site.ChannelsAsync(rules[StarterAlertKind.NoReadings], Telegram);
        await site.EnableAsync(false, rules[StarterAlertKind.NoReadings]);
        await site.StopAsync(Discord, rules[StarterAlertKind.UrgentLow]);
        IReadOnlyList<AlertRuleChannelSnapshot> sent = [];
        site.Delivery.Setup(d => d.TestFireAsync(rules[StarterAlertKind.UrgentLow], It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, IReadOnlyList<AlertRuleChannelSnapshot> channels, AlertPayload _, CancellationToken _) => sent = channels)
            .Returns(async () => new AlertTestFire((await site.SendTestAsync(rules[StarterAlertKind.UrgentLow])).Instance, []));

        await site.Setup.SendTestAsync(Guid.NewGuid(), CancellationToken.None);

        sent.Select(c => (c.ChannelType, c.Destination)).Should().BeEquivalentTo([Discord, Webhook]);
        sent.Should().OnlyContain(c => c.StopsAt == null, "Low still sends there although the copy of Urgent low stopped");
    }

    [Fact]
    public async Task A_test_that_would_go_nowhere_is_refused()
    {
        var site = await CreateAsync();
        await site.StartersAsync(site.ThisDevice);

        await FluentActions.Awaiting(() => site.Setup.SendTestAsync(Guid.NewGuid(), CancellationToken.None))
            .Should().ThrowAsync<ConflictRefusedException>("the alerts go only to another owner's account");
    }

    [Fact]
    public async Task Anyone_but_a_caregiver_is_done_with_this_device_alone()
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(site.ThisDevice);
        await site.TestedAsync(rules[StarterAlertKind.UrgentLow], site.ThisDevice);

        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task A_rule_of_the_owners_own_needs_a_channel_that_sends_but_no_test_of_it()
    {
        var (site, _) = await DoneAsync(null, Discord);
        await site.RuleAsync("No channels", null, []);
        await site.RuleAsync("Off", null, [Webhook], enabled: false);
        await site.RuleAsync("Sensor", null, [Webhook], managedBy: "tracker:x");
        await site.StopAsync(Webhook);
        await site.ShouldBeDoneAsync("a rule with no channels, one that is off and one a feature manages do not count");

        var own = await site.RuleAsync("Night low", null, [Webhook]);
        await site.ShouldBeDoneAsync();

        await site.StopAsync(Webhook, own);
        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.Stopped, "Night low") with { OwnRuleId = own });
    }

    [Fact]
    public async Task With_no_starter_alert_on_a_rule_of_the_owners_own_keeps_the_item_done_and_no_rule_on_does_not()
    {
        var (site, rules) = await DoneAsync(null, Discord);
        await site.EnableAsync(false, [.. rules.Values]);
        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.NoAlertOn, NotSent: false));

        await site.RuleAsync("Night low", null, [Webhook]);
        await site.ShouldBeDoneAsync();
        await using (var db = site.Context())
            await db.AlertRules.Where(r => rules.Values.Contains(r.Id)).ExecuteDeleteAsync();
        await site.ShouldBeDoneAsync("the confirmed test went with its rule, and there is no starter to send another through");
    }

    [Fact]
    public async Task A_rule_of_the_owners_own_does_not_make_the_item_done_before_a_test_arrived_somewhere()
    {
        var site = await CreateAsync();
        await site.RuleAsync("Night low", null, [Webhook]);
        var item = await site.ItemAsync();
        item.State.Should().Be(SetupHubItemState.Open);
        item.AlertsProblem.Should().BeNull();
        item.CanSetAside.Should().BeTrue();
        var starter = await site.RuleAsync("Low", StarterAlertKind.Low, [Discord]);
        var test = await site.SendTestAsync(starter, Discord);
        await site.ConfirmAsync(test.Instance, test.Deliveries);
        await site.EnableAsync(false, starter);

        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task A_caregivers_own_rules_need_one_channel_that_sends_while_nocturne_is_closed()
    {
        var (site, rules) = await DoneAsync(null, Discord);
        await site.CaregiverAsync();
        await site.EnableAsync(false, [.. rules.Values]);
        var reminder = await site.RuleAsync("Reminder", null, [site.ThisDevice]);
        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.OnlyWhileOpen, NotSent: false, "Reminder", reminder));

        await site.RuleAsync("Night low", null, [Webhook]);
        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task Deleting_the_rule_a_test_was_sent_through_asks_for_another_test()
    {
        var (site, rules) = await DoneAsync(null, Discord);
        await using (var db = site.Context())
            await db.AlertRules.Where(r => r.Id == rules[StarterAlertKind.UrgentLow]).ExecuteDeleteAsync();

        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false, "Low"));
    }

    [Fact]
    public async Task A_tested_channel_that_stopped_is_named_though_an_untested_one_beside_it_sends()
    {
        var (site, rules) = await DoneAsync(null, Discord);
        await site.ChannelsAsync(rules[StarterAlertKind.UrgentLow], Webhook, Discord);
        await site.ShouldBeDoneAsync();

        await site.StopAsync(Discord, rules[StarterAlertKind.UrgentLow]);

        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.Stopped, "UrgentLow"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_delivery_failed_for_lack_of_a_report_still_counts_when_the_owner_said_that_it_arrived(bool asked)
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(Discord);
        var test = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], Discord);
        await site.ConfirmAsync(test.Instance, asked ? test.Deliveries : null);
        await site.ShouldBeDoneAsync();

        await using (var db = site.Context())
            await db.AlertDeliveries.Where(d => d.AlertInstanceId == test.Instance).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "failed"));

        (await site.ItemAsync()).State.Should().Be(asked ? SetupHubItemState.Done : SetupHubItemState.Open);
    }

    [Fact]
    public async Task A_channel_added_beside_the_tested_one_does_no_harm_and_one_put_in_its_place_needs_a_test()
    {
        var (site, rules) = await DoneAsync(null, Discord);

        await site.ChannelsAsync(rules[StarterAlertKind.Low], Webhook, Discord);
        await site.ShouldBeDoneAsync();

        await site.ChannelsAsync(rules[StarterAlertKind.Low], Webhook);
        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false, "Low"));

        await site.ChannelsAsync(rules[StarterAlertKind.Low], Discord);
        await site.ShouldBeDoneAsync("the tested channel is back, in a new row");
    }

    [Fact]
    public async Task A_member_added_after_the_test_or_taken_off_again_does_not_undo_it()
    {
        var (site, rules) = await DoneAsync(null, Discord);

        await site.ChannelsAsync(rules[StarterAlertKind.UrgentLow], (ChannelType.InApp, Guid.NewGuid().ToString()), Discord);
        await site.ShouldBeDoneAsync("a test never goes to a member added for urgent lows");

        await site.ChannelsAsync(rules[StarterAlertKind.UrgentLow], Discord);
        await site.ShouldBeDoneAsync();
    }

    [Fact]
    public async Task A_problem_that_sends_nothing_is_named_before_one_that_is_only_not_tested()
    {
        var (site, rules) = await DoneAsync(null, Discord);

        await site.ChannelsAsync(rules[StarterAlertKind.UrgentLow], Webhook);
        await site.StopAsync(Discord, rules[StarterAlertKind.High]);

        await site.ShouldHaveLapsedAsync(NotSent(AlertsProblemCause.Stopped, "High"));
    }

    [Fact]
    public async Task Only_the_channels_the_test_arrived_on_count_and_the_last_answer_for_a_channel_decides()
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(Discord, Webhook);
        var first = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], Discord, Webhook);
        (await site.ConfirmAsync(first.Instance, first.Deliveries[1])).Verified.Should().BeTrue();
        await site.ShouldBeDoneAsync();

        foreach (var rule in rules.Values)
            await site.ChannelsAsync(rule, Discord);
        await site.ShouldHaveLapsedAsync(
            new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false, "UrgentLow"), "the test did not arrive there");

        var second = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], Discord);
        await site.ConfirmAsync(second.Instance, second.Deliveries);
        await site.ShouldBeDoneAsync();

        foreach (var rule in rules.Values)
            await site.ChannelsAsync(rule, Discord, Webhook);
        var third = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], Discord, Webhook);
        await site.ConfirmAsync(third.Instance, third.Deliveries[1]);
        foreach (var rule in rules.Values)
            await site.ChannelsAsync(rule, Discord);
        await site.ShouldHaveLapsedAsync(new AlertsProblem(AlertsProblemCause.NotTested, NotSent: false, "UrgentLow"));
    }

    [Fact]
    public async Task A_test_that_arrived_nowhere_or_where_it_was_not_sent_cannot_be_confirmed()
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(Discord, Webhook);
        var test = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], Discord, Webhook);
        await using (var db = site.Context())
            await db.AlertDeliveries.Where(d => d.Id == test.Deliveries[0]).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, "failed"));

        (await FluentActions.Awaiting(() => site.ConfirmAsync(test.Instance, [])).Should().ThrowAsync<ConflictRefusedException>())
            .WithMessage("This test did not reach a place where alerts now go. Send another.");
        (await FluentActions.Awaiting(() => site.ConfirmAsync(test.Instance, test.Deliveries)).Should().ThrowAsync<ConflictRefusedException>())
            .WithMessage("Nocturne did not send this test to every channel you chose. Send another.");
        await site.EnableAsync(false, [.. rules.Values]);
        await FluentActions.Awaiting(() => site.ConfirmAsync(test.Instance, test.Deliveries[1]))
            .Should().ThrowAsync<ConflictRefusedException>("no alert that is on goes there");

        (await site.ItemAsync()).State.Should().Be(SetupHubItemState.Open);
    }

    [Fact]
    public async Task A_test_that_arrived_only_on_a_TV_cannot_be_confirmed_and_one_that_also_did_vouches_only_for_the_other()
    {
        var site = await CreateAsync();
        (ChannelType, string) tv = (ChannelType.DeviceAction, DeviceKinds.Tv);
        var rules = await site.StartersAsync(tv, Discord);
        var test = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], tv, Discord);

        await FluentActions.Awaiting(() => site.ConfirmAsync(test.Instance, test.Deliveries[0]))
            .Should().ThrowAsync<ConflictRefusedException>();

        await site.ConfirmAsync(test.Instance, test.Deliveries);
        await site.ShouldBeDoneAsync();
        foreach (var rule in rules.Values)
            await site.ChannelsAsync(rule, tv, Webhook);
        (await site.ItemAsync()).AlertsProblem!.Cause.Should().Be(AlertsProblemCause.NotTested);
    }

    [Fact]
    public async Task A_caregivers_test_that_arrived_only_on_this_device_cannot_be_confirmed()
    {
        var site = await CreateAsync();
        await site.CaregiverAsync();
        var rules = await site.StartersAsync(site.ThisDevice, Discord);
        var test = await site.SendTestAsync(rules[StarterAlertKind.UrgentLow], site.ThisDevice, Discord);

        await FluentActions.Awaiting(() => site.ConfirmAsync(test.Instance, test.Deliveries[0]))
            .Should().ThrowAsync<ConflictRefusedException>();

        (await site.ConfirmAsync(test.Instance, test.Deliveries[1])).Verified.Should().BeTrue();
    }

    [Fact]
    public async Task A_site_that_never_enrolled_is_told_that_alerts_are_not_sent_also_after_it_dismissed_the_strip()
    {
        var site = await CreateAsync();
        var rules = await site.StartersAsync(Discord);
        var before = await site.ReadAsync();
        before.ShowStrip.Should().BeFalse("the alerts are sent, and the site was never offered the hub");
        before.Items.Should().ContainSingle().Which.AlertsProblem.Should().BeNull("a test that was never sent is what is left to do, not a problem");

        await site.StopAsync(Discord, rules[StarterAlertKind.Low]);
        var hub = await site.ReadAsync();
        var item = hub.Items.Should().ContainSingle().Subject;
        item.AlertsProblem.Should().Be(NotSent(AlertsProblemCause.Stopped, "Low"));
        item.State.Should().Be(SetupHubItemState.Open);
        item.CanSetAside.Should().BeTrue("it was never done");
        hub.ShowStrip.Should().BeTrue();
        hub.Revision.Should().NotBe(before.Revision);

        (await site.Hub.DismissStripAsync(null, hub.Revision, CancellationToken.None)).ShowStrip.Should().BeTrue();
    }

    [Fact]
    public async Task An_item_set_aside_says_nothing_of_alerts_that_are_not_sent()
    {
        var site = await CreateAsync();
        await site.StartersAsync(Discord);
        await site.StopAsync(Discord);
        await site.ReadAsync();

        var hub = await site.Hub.SetStateAsync(null, SetupHubItemKey.Alerts, SetupHubItemState.NotForMe, CancellationToken.None);

        var item = hub.Items.Should().ContainSingle().Subject;
        item.State.Should().Be(SetupHubItemState.NotForMe);
        item.AlertsProblem.Should().BeNull();
        hub.ShowStrip.Should().BeFalse();
    }

    [Fact]
    public async Task An_item_that_was_done_and_lacks_a_test_offers_the_strip_as_any_open_item_does()
    {
        var (site, rules) = await DoneAsync(null, Discord);
        await site.ChannelsAsync(rules[StarterAlertKind.Low], Webhook);
        (await site.ReadAsync()).ShowStrip.Should().BeFalse("alerts are sent, and the site was never offered the hub");

        await site.EnrolAsync();
        var hub = await site.ReadAsync();
        hub.ShowStrip.Should().BeTrue();
        hub.OpenCount.Should().Be(1);
        (await site.Hub.DismissStripAsync(null, hub.Revision, CancellationToken.None)).ShowStrip.Should().BeFalse();

        await FluentActions.Awaiting(() => site.Hub.SetStateAsync(null, SetupHubItemKey.Alerts, SetupHubItemState.NotForMe, CancellationToken.None))
            .Should().ThrowAsync<ConflictRefusedException>();
    }

    [Fact]
    public async Task A_visit_to_the_hub_reads_the_relay_once_for_every_rule()
    {
        var (site, _) = await DoneAsync(TestRelayGate.Carrying(ChannelType.DiscordChannel), Discord);
        var before = site.Relay.HealthReads;

        await site.ReadAsync();

        (site.Relay.HealthReads - before).Should().Be(1);
    }
}
