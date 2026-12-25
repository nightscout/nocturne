using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Middleware;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

/// <summary>
/// Whether the alert setup says of a saved channel what its rules do with it, and that a channel that
/// stopped starts again only when it is kept, on PostgreSQL under the runtime role.
/// </summary>
[Trait("Category", "Integration")]
public class AlertSetupServiceChannelStatePostgresTests(AlertSetupServiceChannelStatePostgresTests.Database database)
    : IClassFixture<AlertSetupServiceChannelStatePostgresTests.Database>
{
    private const string DiscordChannelId = "1234567890123456789";
    private const string OwnerTelegramId = "864203571";
    private const string PartnerTelegramId = "864203572";

    public sealed class Database() : MigratedDatabase("alert_setup_channel_state");

    private sealed record Setup(AlertSetupService Service, Guid Tenant, Guid Owner);

    private NocturneDbContext Context(Guid tenant) => TestContexts.Context(database.AppConnectionString, tenant);

    private AlertRuleRepository Rules(Guid tenant) =>
        new(new SuppliedContextFactory(() => Context(tenant)), TimeProvider.System);

    private static SaveAlertSetupRequest Request(ChannelType type, string? destination) => new()
    {
        Rules =
        [
            new StarterAlertRuleRequest { Kind = StarterAlertKind.UrgentLow, IsEnabled = true, Threshold = 54 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.Low, IsEnabled = true, Threshold = 70 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.High, IsEnabled = true, Threshold = 250 },
            new StarterAlertRuleRequest { Kind = StarterAlertKind.NoReadings, IsEnabled = true },
        ],
        Channels = [new CreateAlertRuleChannelRequest { ChannelType = type, Destination = destination }],
    };

    private static readonly SaveAlertSetupRequest Discord = Request(ChannelType.DiscordChannel, DiscordChannelId);

    private async Task<Setup> CreateAsync(TestRelayGate? relay = null)
    {
        var tenant = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"state-{tenant:N}", "alert-setup-state");
        }

        var contexts = new SuppliedContextFactory(() => Context(tenant));
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier
            .Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>()))
            .Returns(RuleScopeClass.Undirected);
        var service = new AlertSetupService(
            contexts,
            new TenantRepository(contexts),
            Mock.Of<ITenantGlucoseUnits>(u => u.ResolveAsync(It.IsAny<CancellationToken>()) == Task.FromResult("mg/dl")),
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRuleRepository(contexts, TimeProvider.System),
            classifier.Object,
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<IAlertDeliveryService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            TimeProvider.System,
            relay ?? TestRelayGate.Off,
            AlertDeliveryChecks.Over(contexts, relay));
        return new Setup(service, tenant, await MemberAsync(tenant, "Owner"));
    }

    private async Task<Guid> MemberAsync(Guid tenant, string name)
    {
        await using var db = Context(tenant);
        return await TestDatabaseSeeder.SeedMemberAsync(db, tenant, name: name);
    }

    private async Task LinkTelegramAsync(Guid tenant, Guid member, string telegramId)
    {
        await using var db = Context(tenant);
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(),
            Platform = "telegram",
            PlatformUserId = telegramId,
            TenantId = tenant,
            NocturneUserId = member,
            // Unique for each account across tenants, and the tests share one database.
            Label = tenant.ToString("N"),
        });
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<StarterAlertKind, AlertRuleChannelSnapshot>> StoredAsync(Guid tenant) =>
        (await Rules(tenant).GetStarterRulesAsync(CancellationToken.None))
            .ToDictionary(r => r.Key, r => r.Value.Channels.Single());

    private static DateTime Yesterday => DateTime.UtcNow.AddDays(-1);

    /// <summary>Sends the starter rules to a Discord channel that <paramref name="adder"/> typed in and that has stopped.</summary>
    private static Task<AlertSetupStatus> SaveStoppedAsync(Setup setup, Guid adder) =>
        setup.Service.SaveAsync(adder, Yesterday, Discord, CancellationToken.None);

    private async Task StopAsync(Setup setup, StarterAlertKind kind)
    {
        var channel = (await StoredAsync(setup.Tenant))[kind];
        await Rules(setup.Tenant).RestampChannelAsync(channel.AlertRuleId, channel.Id, setup.Owner, Yesterday, CancellationToken.None);
    }

    private static async Task<AlertRuleChannelResponse> ShownAsync(Setup setup) =>
        (await setup.Service.GetAsync(setup.Owner, CancellationToken.None)).Channels.Should().ContainSingle().Subject;

    [Fact]
    public async Task A_channel_that_delivers_is_shown_as_active()
    {
        var setup = await CreateAsync();

        var saved = await setup.Service.SaveAsync(setup.Owner, null, Discord, CancellationToken.None);

        var channel = saved.Channels.Should().ContainSingle().Subject;
        channel.State.Should().Be(AlertChannelState.Active);
        channel.TypedIn.Should().BeTrue();
        channel.StopsAt.Should().BeNull();
        saved.DeliversWhileClosed.Should().BeTrue();
    }

    [Fact]
    public async Task A_stopped_channel_is_shown_as_stopped_with_who_added_it_and_when()
    {
        var setup = await CreateAsync();
        await SaveStoppedAsync(setup, await MemberAsync(setup.Tenant, "Sitter"));

        var status = await setup.Service.GetAsync(setup.Owner, CancellationToken.None);

        var channel = status.Channels.Should().ContainSingle().Subject;
        channel.State.Should().Be(AlertChannelState.Stopped);
        channel.AddedByName.Should().Be("Sitter");
        channel.StopsAt.Should().NotBeNull().And.BeBefore(DateTime.UtcNow);
        status.DeliversWhileClosed.Should().BeFalse("nothing is sent to it, whether Nocturne is open or closed");
    }

    [Fact]
    public async Task A_direct_message_whose_account_is_no_longer_linked_has_no_recipient_though_another_member_has_one()
    {
        var setup = await CreateAsync();
        await LinkTelegramAsync(setup.Tenant, setup.Owner, OwnerTelegramId);
        await LinkTelegramAsync(setup.Tenant, await MemberAsync(setup.Tenant, "Partner"), PartnerTelegramId);
        await setup.Service.SaveAsync(setup.Owner, null, Request(ChannelType.TelegramDm, null), CancellationToken.None);
        (await ShownAsync(setup)).State.Should().Be(AlertChannelState.Active);

        await using (var db = Context(setup.Tenant))
            await db.ChatIdentityDirectory
                .Where(d => d.TenantId == setup.Tenant && d.PlatformUserId == OwnerTelegramId)
                .ExecuteDeleteAsync();

        var channel = await ShownAsync(setup);
        channel.State.Should().Be(AlertChannelState.NoRecipient);
        channel.MemberName.Should().Be("Owner");
    }

    [Fact]
    public async Task A_channel_on_a_relay_that_does_not_send_is_shown_so_and_the_relay_is_not_read_for_each_rule()
    {
        var relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);
        var setup = await CreateAsync(relay);
        await setup.Service.SaveAsync(setup.Owner, null, Discord, CancellationToken.None);
        relay.Health = TestRelayGate.PlanEnded;
        var readsBefore = relay.HealthReads;

        (await ShownAsync(setup)).State.Should().Be(AlertChannelState.RelayUnavailable);

        (relay.HealthReads - readsBefore).Should().Be(2, "the channels shown are judged once, and the rules that are on once");
    }

    [Fact]
    public async Task A_channel_that_stopped_on_one_rule_only_is_shown_as_stopped()
    {
        var setup = await CreateAsync();
        await setup.Service.SaveAsync(setup.Owner, null, Discord, CancellationToken.None);
        await StopAsync(setup, StarterAlertKind.High);

        var channel = await ShownAsync(setup);

        channel.State.Should().Be(AlertChannelState.Stopped, "high alerts reach no one there");
        channel.Id.Should().Be((await StoredAsync(setup.Tenant))[StarterAlertKind.UrgentLow].Id);
    }

    [Fact]
    public async Task Saving_the_setup_neither_starts_nor_drops_a_stopped_channel_also_on_a_rule_the_save_makes_again()
    {
        var setup = await CreateAsync();
        var sitter = await MemberAsync(setup.Tenant, "Sitter");
        await SaveStoppedAsync(setup, sitter);
        await Rules(setup.Tenant).DeleteAsync(
            (await StoredAsync(setup.Tenant))[StarterAlertKind.High].AlertRuleId, CancellationToken.None);

        var saved = await setup.Service.SaveAsync(setup.Owner, null, Discord, CancellationToken.None);

        saved.Channels.Should().ContainSingle().Which.State.Should().Be(AlertChannelState.Stopped);
        var stored = await StoredAsync(setup.Tenant);
        stored.Should().HaveCount(4);
        stored.Values.Should().AllSatisfy(c =>
        {
            c.AddedBySubjectId.Should().Be(sitter);
            c.StopsAt.Should().NotBeNull().And.BeBefore(DateTime.UtcNow);
        });
    }

    [Fact]
    public async Task Saving_a_stopped_channel_twice_in_one_list_does_not_start_it()
    {
        var setup = await CreateAsync();
        var sitter = await MemberAsync(setup.Tenant, "Sitter");
        await SaveStoppedAsync(setup, sitter);
        var twice = Request(ChannelType.DiscordChannel, DiscordChannelId);
        twice.Channels!.Add(new CreateAlertRuleChannelRequest { ChannelType = ChannelType.DiscordChannel, Destination = DiscordChannelId });

        var saved = await setup.Service.SaveAsync(setup.Owner, null, twice, CancellationToken.None);

        saved.Channels.Should().NotBeEmpty().And.OnlyContain(c => c.State == AlertChannelState.Stopped);
        var stored = (await Rules(setup.Tenant).GetStarterRulesAsync(CancellationToken.None)).Values.SelectMany(r => r.Channels);
        stored.Should().NotBeEmpty().And.OnlyContain(c => c.AddedBySubjectId == sitter && c.StopsAt < DateTime.UtcNow);
    }

    [Fact]
    public async Task Saving_a_channel_twice_in_one_list_does_not_stop_it_on_a_rule_where_it_sends()
    {
        var setup = await CreateAsync();
        await setup.Service.SaveAsync(setup.Owner, null, Discord, CancellationToken.None);
        await StopAsync(setup, StarterAlertKind.High);
        var twice = Request(ChannelType.DiscordChannel, DiscordChannelId);
        twice.Channels!.Add(new CreateAlertRuleChannelRequest { ChannelType = ChannelType.DiscordChannel, Destination = DiscordChannelId });

        await setup.Service.SaveAsync(setup.Owner, null, twice, CancellationToken.None);

        var stored = await Rules(setup.Tenant).GetStarterRulesAsync(CancellationToken.None);
        stored[StarterAlertKind.UrgentLow].Channels.Should().NotBeEmpty().And.OnlyContain(c => c.StopsAt == null);
        stored[StarterAlertKind.High].Channels.Should().NotBeEmpty().And.OnlyContain(c => c.StopsAt < DateTime.UtcNow);
    }

    [Fact]
    public async Task A_channel_that_stopped_only_on_a_rule_that_is_off_is_shown_as_stopped_until_it_is_kept()
    {
        var setup = await CreateAsync();
        var request = Request(ChannelType.DiscordChannel, DiscordChannelId);
        request = request with { Rules = request.Rules.ConvertAll(r => r.Kind == StarterAlertKind.High ? r with { IsEnabled = false } : r) };
        await setup.Service.SaveAsync(setup.Owner, null, request, CancellationToken.None);
        await StopAsync(setup, StarterAlertKind.High);

        var shown = await ShownAsync(setup);
        shown.State.Should().Be(AlertChannelState.Stopped);

        var kept = await setup.Service.KeepChannelAsync(setup.Owner, null, shown.Id, CancellationToken.None);
        kept.Channels.Should().ContainSingle().Which.State.Should().Be(AlertChannelState.Active);
    }

    [Fact]
    public async Task Keeping_a_channel_starts_it_on_every_rule_where_it_stopped_and_leaves_the_others()
    {
        var setup = await CreateAsync();
        var sitter = await MemberAsync(setup.Tenant, "Sitter");
        await setup.Service.SaveAsync(sitter, null, Discord, CancellationToken.None);
        await StopAsync(setup, StarterAlertKind.Low);
        await StopAsync(setup, StarterAlertKind.High);
        var ends = DateTime.UtcNow.AddDays(2);

        var kept = await setup.Service.KeepChannelAsync(
            setup.Owner, ends, (await ShownAsync(setup)).Id, CancellationToken.None);

        kept.Channels.Should().ContainSingle().Which.State.Should().Be(AlertChannelState.Active);
        var stored = await StoredAsync(setup.Tenant);
        foreach (var kind in new[] { StarterAlertKind.Low, StarterAlertKind.High })
        {
            stored[kind].AddedBySubjectId.Should().Be(setup.Owner);
            stored[kind].StopsAt.Should().BeCloseTo(ends, TimeSpan.FromMilliseconds(1));
        }
        foreach (var kind in new[] { StarterAlertKind.UrgentLow, StarterAlertKind.NoReadings })
        {
            stored[kind].AddedBySubjectId.Should().Be(sitter);
            stored[kind].StopsAt.Should().BeNull();
        }
    }

    [Fact]
    public async Task A_channel_that_goes_to_a_member_cannot_be_kept()
    {
        var setup = await CreateAsync();
        await LinkTelegramAsync(setup.Tenant, setup.Owner, OwnerTelegramId);
        await setup.Service.SaveAsync(setup.Owner, null, Request(ChannelType.TelegramDm, null), CancellationToken.None);
        var channel = await ShownAsync(setup);

        var keep = () => setup.Service.KeepChannelAsync(setup.Owner, null, channel.Id, CancellationToken.None);

        await keep.Should().ThrowAsync<InputRefusedException>().WithMessage("Only a channel with a typed-in destination can be kept.*");
    }

    [Fact]
    public async Task A_channel_no_starter_rule_has_is_not_found()
    {
        var setup = await CreateAsync();
        await SaveStoppedAsync(setup, setup.Owner);

        var keep = () => setup.Service.KeepChannelAsync(setup.Owner, null, Guid.NewGuid(), CancellationToken.None);

        await keep.Should().ThrowAsync<KeyNotFoundException>();
        (await ShownAsync(setup)).State.Should().Be(AlertChannelState.Stopped);
    }

    [Fact]
    public async Task A_helper_keeps_no_channel()
    {
        var setup = await CreateAsync();
        await SaveStoppedAsync(setup, setup.Owner);
        var channel = await ShownAsync(setup);
        await using (var db = Context(setup.Tenant))
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE tenants SET patient_relationship = 'Helper' WHERE id = {0}", setup.Tenant);

        var keep = () => setup.Service.KeepChannelAsync(setup.Owner, null, channel.Id, CancellationToken.None);

        await keep.Should().ThrowAsync<ConflictRefusedException>();
    }

    /// <summary>The endpoints, called by the owner through a membership that ends at <paramref name="accessEndsAt"/>.</summary>
    private static SetupAlertsController Controller(Setup setup, DateTime? accessEndsAt)
    {
        var scopes = new HashSet<string> { Scope.FullAccess };
        var access = new TenantMemberAccess(scopes, false, accessEndsAt);
        var http = new DefaultHttpContext
        {
            Items = { ["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = setup.Owner, TenantId = setup.Tenant } },
        };
        new RequestMembership(setup.Owner, setup.Tenant, new MembershipFacts(Guid.CreateVersion7(), access, access, null)).StoreOn(http);
        return new SetupAlertsController(setup.Service) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    [Fact]
    public async Task A_channel_kept_through_the_endpoint_stops_when_the_access_of_the_caller_ends()
    {
        var setup = await CreateAsync();
        await SaveStoppedAsync(setup, await MemberAsync(setup.Tenant, "Sitter"));
        var ends = DateTime.UtcNow.AddDays(2);

        var answer = await Controller(setup, ends).KeepSetupChannel((await ShownAsync(setup)).Id, CancellationToken.None);

        answer.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertSetupStatus>()
            .Which.Channels.Should().ContainSingle().Which.State.Should().Be(AlertChannelState.Active);
        (await StoredAsync(setup.Tenant)).Values.Should().HaveCount(4).And.AllSatisfy(c =>
        {
            c.AddedBySubjectId.Should().Be(setup.Owner);
            c.StopsAt.Should().BeCloseTo(ends, TimeSpan.FromMilliseconds(1));
        });
    }

    [Fact]
    public async Task Keeping_a_channel_no_starter_rule_has_answers_404()
    {
        var setup = await CreateAsync();

        var answer = await Controller(setup, null).KeepSetupChannel(Guid.NewGuid(), CancellationToken.None);

        answer.Result.Should().BeOfType<NotFoundResult>();
    }

    [Theory]
    [InlineData(DiscordChannelId, true)]
    [InlineData("9876543210987654321", false)]
    public async Task Keeping_a_channel_waits_for_a_save_in_progress_and_finds_the_channel_only_if_the_save_left_its_destination(
        string savedDestination, bool found)
    {
        var setup = await CreateAsync();
        await SaveStoppedAsync(setup, setup.Owner);
        var shown = await ShownAsync(setup);

        Task<AlertSetupStatus> keep;
        await using (var unit = await DbUnitOfWork.OpenAsync(new SuppliedContextFactory(() => Context(setup.Tenant))))
        {
            await using var saving = await unit.Context.Database.BeginTransactionAsync();
            var writer = new AlertRuleRepository(unit, TimeProvider.System);
            await writer.LockRelationsAsync(CancellationToken.None);
            foreach (var rule in (await writer.GetStarterRulesAsync(CancellationToken.None)).Values)
                await writer.ReplaceChannelsAsync(
                    rule.Rule.Id,
                    [new AlertRuleChannelWrite(ChannelType.DiscordChannel, savedDestination, setup.Owner, Yesterday, null)],
                    kept: null, CancellationToken.None);
            await unit.Context.SaveChangesAsync();

            keep = setup.Service.KeepChannelAsync(setup.Owner, null, shown.Id, CancellationToken.None);
            await PostgresLockWaits.UntilBlockedAsync(database.AppConnectionString, keep);
            await saving.CommitAsync();
        }

        if (found)
            await keep;
        else
            await ((Func<Task>)(() => keep)).Should().ThrowAsync<KeyNotFoundException>();
        (await ShownAsync(setup)).State.Should().Be(found ? AlertChannelState.Active : AlertChannelState.Stopped);
    }
}
