using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Covers destination validation on <see cref="AlertRulesController"/>, and who a channel is
/// stamped with and whether it delivers. Delivery never checks a destination's shape, since the
/// bot service hands it straight to the platform adapter, so a destination in the wrong shape
/// saves cleanly and then never delivers.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerChannelDestinationTests
{
    private static readonly Guid Tenant = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid Subject = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private const string ChannelSnowflake = "1234567890123456789";
    private const string DiscordUserSnowflake = "9876543210987654321";
    private const string SlackMemberId = "U00FAKEUSER1";
    private const string TelegramUserId = "864203571";
    private const string WhatsAppWaId = "61412345678";
    private const string WhatsAppBusinessScopedId = "US.13491208655302741918";

    private static (AlertRulesController Controller, NocturneDbContext Db) CreateController(
        IAlertDeliveryService? deliveryService = null, string grantedScope = Scope.AlertsReadWrite)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var ctx = new NocturneDbContext(options) { TenantId = Tenant };

        var controller = new AlertRulesController(
            TestRelayGate.Off,
            new TestNocturneDbContextFactory(ctx),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(new TestNocturneDbContextFactory(ctx)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            new DndWindowRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            SettableTenantAccessor.Resolved(ctx.TenantId),
            Mock.Of<IAlertReferenceService>(),
            deliveryService ?? Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();

        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Subject,
            TenantId = Tenant,
        };
        http.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { grantedScope, Scope.GlucoseRead };
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        return (controller, ctx);
    }

    private static CreateAlertRuleRequest RuleWith(ChannelType type, string? destination) => new()
    {
        Name = "Low",
        ConditionType = AlertConditionType.Threshold,
        Channels = [new CreateAlertRuleChannelRequest { ChannelType = type, Destination = destination }],
    };

    [Fact]
    public async Task CreateRule_rejects_discord_channel_destination_that_is_a_webhook_url()
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.DiscordChannel, "https://discord.com/api/webhooks/123/abc"),
            CancellationToken.None);

        var bad = result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        bad.Detail.Should().Contain("discord_channel");
    }

    [Fact]
    public async Task CreateRule_accepts_discord_channel_snowflake_destination()
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.DiscordChannel, ChannelSnowflake),
            CancellationToken.None);

        var created = result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        created.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(ChannelSnowflake);
    }

    [Theory]
    [InlineData("1234567890123456")]      // 16 digits — one short
    [InlineData("123456789012345678901")] // 21 digits — one long
    public async Task CreateRule_rejects_discord_channel_destination_outside_snowflake_length(string destination)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.DiscordChannel, destination),
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task CreateRule_rejects_webhook_channel_with_empty_destination()
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.Webhook, "   "),
            CancellationToken.None);

        var bad = result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        bad.Detail.Should().Contain("webhook");
    }

    [Fact]
    public async Task CreateRule_rejects_discord_dm_when_the_caller_has_no_linked_discord_account()
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.DiscordDm, null),
            CancellationToken.None);

        var bad = result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        bad.Detail.Should().Contain("Discord");
    }

    private static async Task LinkIdentityAsync(
        NocturneDbContext db, string platform, string platformUserId)
    {
        if (!await db.Subjects.AnyAsync(s => s.Id == Subject))
            db.Subjects.Add(new SubjectEntity { Id = Subject, Name = "Subject" });

        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(),
            Platform = platform,
            PlatformUserId = platformUserId,
            TenantId = Tenant,
            NocturneUserId = Subject,
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(ChannelType.DiscordDm, "discord", DiscordUserSnowflake)]
    [InlineData(ChannelType.SlackDm, "slack", SlackMemberId)]
    [InlineData(ChannelType.TelegramDm, "telegram", TelegramUserId)]
    [InlineData(ChannelType.WhatsAppDm, "whatsapp", WhatsAppWaId)]
    [InlineData(ChannelType.WhatsAppDm, "whatsapp", WhatsAppBusinessScopedId)]
    public async Task CreateRule_resolves_a_dm_destination_from_the_linked_identity(
        ChannelType channelType, string platform, string platformUserId)
    {
        var (controller, db) = CreateController();
        await LinkIdentityAsync(db, platform, platformUserId);

        var result = await controller.CreateRule(
            RuleWith(channelType, null),
            CancellationToken.None);

        var created = result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        created.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(platformUserId);
    }

    [Theory]
    [InlineData(ChannelType.SlackDm, "Slack")]
    [InlineData(ChannelType.TelegramDm, "Telegram")]
    [InlineData(ChannelType.WhatsAppDm, "WhatsApp")]
    public async Task CreateRule_rejects_a_dm_channel_when_the_caller_has_no_link_on_that_platform(
        ChannelType channelType, string platform)
    {
        var (controller, db) = CreateController();
        await LinkIdentityAsync(db, "discord", DiscordUserSnowflake);

        var result = await controller.CreateRule(
            RuleWith(channelType, null),
            CancellationToken.None);

        var bad = result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        bad.Detail.Should().Contain(platform);
    }

    [Theory]
    [InlineData(ChannelType.SlackChannel, "C0123456789")]
    [InlineData(ChannelType.SlackChannel, "G0123456789")]
    [InlineData(ChannelType.TelegramGroup, "-1001234567890")]
    [InlineData(ChannelType.TelegramGroup, "@nocturne_family")]
    public async Task CreateRule_accepts_a_group_destination_the_adapter_can_address(
        ChannelType channelType, string destination)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(channelType, destination),
            CancellationToken.None);

        var created = result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        created.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(destination);
    }

    [Theory]
    [InlineData(ChannelType.SlackChannel, null)]
    [InlineData(ChannelType.SlackChannel, "  ")]
    [InlineData(ChannelType.SlackChannel, "#general")]
    [InlineData(ChannelType.SlackChannel, "U00FAKEUSER1")]
    [InlineData(ChannelType.TelegramGroup, null)]
    [InlineData(ChannelType.TelegramGroup, "  ")]
    [InlineData(ChannelType.TelegramGroup, "1001234567890")]
    [InlineData(ChannelType.TelegramGroup, "https://t.me/nocturne")]
    [InlineData(ChannelType.SlackDm, "not-a-member-id")]
    [InlineData(ChannelType.TelegramDm, "-1001234567890")]
    public async Task CreateRule_rejects_a_destination_the_adapter_cannot_address(
        ChannelType channelType, string? destination)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(channelType, destination),
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData("+15551234567")]
    [InlineData("+61412345678")]
    [InlineData("+441632960001")]
    [InlineData("+1234567")]         // 7 digits — the E.164 minimum
    [InlineData("+123456789012345")] // 15 digits — the E.164 maximum
    [InlineData("15551234567")]      // a wa_id: the bot sends it with a +
    [InlineData("US.13491208655302741918")]     // a business-scoped user ID
    [InlineData("US.ENT.13491208655302741918")] // an enterprise one
    public async Task CreateRule_accepts_a_whatsapp_destination_the_adapter_can_address(string destination)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.WhatsAppDm, destination),
            CancellationToken.None);

        var created = result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        created.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(destination);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("+1 (555) 123-4567")]  // separators the Cloud API tolerates, we do not store
    [InlineData("+0155512345")]        // no country calling code starts with 0
    [InlineData("+123456")]            // 6 digits — one short
    [InlineData("+1234567890123456")]  // 16 digits — one past the E.164 maximum
    [InlineData("whatsapp:+15551234567")]
    [InlineData("us.13491208655302741918")]  // a business-scoped ID's country is upper case
    public async Task CreateRule_rejects_a_whatsapp_destination_the_adapter_cannot_address(string? destination)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.WhatsAppDm, destination),
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData(ChannelType.Telegram, "telegram_dm")]
    [InlineData(ChannelType.WhatsApp, "whatsapp_dm")]
    [InlineData(ChannelType.WebPush, "in_app")]
    public async Task CreateRule_rejects_a_channel_type_with_no_delivery_path(
        ChannelType channelType, string replacement)
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(
            RuleWith(channelType, "anything"),
            CancellationToken.None);

        var bad = result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
        bad.Detail.Should().Contain(replacement);
    }

    [Fact]
    public async Task TestFireDryRun_rejects_a_destination_the_adapter_cannot_address()
    {
        var (controller, _) = CreateController();

        var result = await controller.TestFireDryRun(
            new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning,
            [
                new CreateAlertRuleChannelRequest
                {
                    ChannelType = ChannelType.SlackChannel,
                    Destination = "#general",
                },
            ]),
            CancellationToken.None);

        result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task TestFireDryRun_fires_a_dm_channel_at_the_linked_identity()
    {
        var (controller, db) = CreateController();
        await LinkIdentityAsync(db, "slack", SlackMemberId);

        var result = await controller.TestFireDryRun(
            new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning,
            [
                new CreateAlertRuleChannelRequest { ChannelType = ChannelType.SlackDm },
            ]),
            CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
    }

    [Fact]
    public async Task CreateRule_ignores_a_discord_link_belonging_to_another_subject()
    {
        var (controller, db) = CreateController();
        var other = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = other, Name = "Other member" });
        db.ChatIdentityDirectory.Add(new ChatIdentityDirectoryEntry
        {
            Id = Guid.CreateVersion7(),
            Platform = "discord",
            PlatformUserId = DiscordUserSnowflake,
            TenantId = Tenant,
            NocturneUserId = other,
        });
        await db.SaveChangesAsync();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.DiscordDm, null),
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task CreateRule_by_a_caller_with_no_account_asks_for_a_dm_destination()
    {
        var (controller, _) = CreateController();
        controller.HttpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, TenantId = Tenant };

        var result = await controller.CreateRule(RuleWith(ChannelType.DiscordDm, null), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task AddMemberAsync(
        NocturneDbContext db, Guid subjectId, bool isSystemSubject = false, bool denied = false)
    {
        db.Subjects.Add(new SubjectEntity
        {
            Id = subjectId,
            Name = subjectId.ToString(),
            IsSystemSubject = isSystemSubject,
        });
        var membership = new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            SubjectId = subjectId,
            DirectPermissions = denied ? [] : ["*"],
        };
        db.TenantMembers.Add(membership);
        if (denied)
        {
            var role = new TenantRoleEntity
            {
                Id = Guid.CreateVersion7(), TenantId = Tenant, Name = "Denied", Slug = RoleSeeds.Denied,
            };
            db.TenantRoles.Add(role);
            db.TenantMemberRoles.Add(new TenantMemberRoleEntity
            {
                Id = Guid.CreateVersion7(), TenantMemberId = membership.Id, TenantRoleId = role.Id,
            });
        }
        await db.SaveChangesAsync();
    }

    private static AlertRuleChannelResponse SingleChannel(ActionResult<AlertRuleResponse> result) =>
        result.Result.Should().BeOfType<CreatedAtActionResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>()
            .Subject.Channels.Should().ContainSingle().Subject;

    [Fact]
    public async Task CreateRule_routes_an_in_app_channel_to_the_caller()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);

        var result = await controller.CreateRule(RuleWith(ChannelType.InApp, null), CancellationToken.None);

        var channel = SingleChannel(result);
        channel.ChannelType.Should().Be(ChannelType.InApp);
        channel.Destination.Should().Be(Subject.ToString());
    }

    [Fact]
    public async Task CreateRule_keeps_an_in_app_channel_routed_to_another_member()
    {
        var (controller, db) = CreateController();
        var caregiver = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, caregiver);

        var result = await controller.CreateRule(
            RuleWith(ChannelType.InApp, caregiver.ToString()), CancellationToken.None);

        SingleChannel(result).Destination.Should().Be(caregiver.ToString());
    }

    [Fact]
    public async Task CreateRule_rejects_an_in_app_channel_routed_to_someone_outside_the_tenant()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var outsider = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = outsider, Name = "Outsider" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.CreateVersion7(),
            SubjectId = outsider,
            DirectPermissions = ["*"],
        });
        await db.SaveChangesAsync();

        var result = await controller.CreateRule(
            RuleWith(ChannelType.InApp, outsider.ToString()), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData("user-1")]
    [InlineData("default")]
    public async Task CreateRule_rejects_an_in_app_destination_that_is_not_a_subject_id(string destination)
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);

        var result = await controller.CreateRule(RuleWith(ChannelType.InApp, destination), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task CreateRule_rejects_an_in_app_channel_routed_to_a_system_subject()
    {
        var (controller, db) = CreateController();
        var devices = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, devices, isSystemSubject: true);

        var result = await controller.CreateRule(
            RuleWith(ChannelType.InApp, devices.ToString()), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task CreateRule_rejects_an_in_app_channel_when_the_caller_is_not_a_member()
    {
        var (controller, _) = CreateController();

        var result = await controller.CreateRule(RuleWith(ChannelType.InApp, null), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task TestFireDryRun_fires_an_in_app_channel_at_the_caller()
    {
        var delivery = new Mock<IAlertDeliveryService>();
        IReadOnlyList<AlertRuleChannelSnapshot>? fired = null;
        delivery
            .Setup(d => d.TestFireDryRunAsync(
                It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<AlertRuleChannelSnapshot>, AlertPayload, CancellationToken>(
                (channels, _, _) => fired = channels)
            .ReturnsAsync([]);
        var (controller, db) = CreateController(delivery.Object);
        await AddMemberAsync(db, Subject);

        var result = await controller.TestFireDryRun(
            new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning,
            [
                new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp },
            ]),
            CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        fired.Should().ContainSingle().Which.Destination.Should().Be(Subject.ToString());
    }

    private static async Task<AlertRuleEntity> SeedInAppRuleAsync(NocturneDbContext db, Guid recipient)
    {
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
        };
        rule.Channels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertRuleId = rule.Id,
            ChannelType = ChannelType.InApp,
            Destination = recipient.ToString(),
        });
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return rule;
    }

    private static UpdateAlertRuleRequest RenameWithInApp(string name, string destination) => new()
    {
        Name = name,
        ConditionType = AlertConditionType.Threshold,
        Channels = [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp, Destination = destination }],
    };

    [Fact]
    public async Task UpdateRule_sends_a_departed_recipients_channel_to_the_member_saving_it()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var departed = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = departed, Name = "Departed" });
        var rule = await SeedInAppRuleAsync(db, departed);

        var result = await controller.UpdateRule(
            rule.Id, RenameWithInApp("Renamed", departed.ToString()), CancellationToken.None);

        var updated = result.Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        updated.Name.Should().Be("Renamed");
        updated.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(Subject.ToString(), "a stored recipient who left must not make the rule uneditable");
    }

    [Fact]
    public async Task UpdateRule_still_rejects_a_non_member_the_rule_never_named()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var rule = await SeedInAppRuleAsync(db, Subject);

        var result = await controller.UpdateRule(
            rule.Id, RenameWithInApp("Low", Guid.CreateVersion7().ToString()), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task UpdateRule_keeps_a_stored_recipient_who_is_still_a_member_when_another_member_saves()
    {
        var (controller, db) = CreateController();
        var caregiver = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, caregiver);
        var rule = await SeedInAppRuleAsync(db, caregiver);

        var result = await controller.UpdateRule(
            rule.Id, RenameWithInApp("Renamed", caregiver.ToString()), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>()
            .Subject.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(caregiver.ToString());
    }

    [Fact]
    public async Task UpdateRule_treats_a_stored_denied_recipient_like_a_departed_one()
    {
        var (controller, db) = CreateController();
        var denied = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, denied, denied: true);
        var rule = await SeedInAppRuleAsync(db, denied);

        var result = await controller.UpdateRule(
            rule.Id, RenameWithInApp("Renamed", denied.ToString()), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>()
            .Subject.Channels.Should().ContainSingle()
            .Which.Destination.Should().Be(Subject.ToString());
    }

    [Fact]
    public async Task CreateRule_rejects_an_in_app_channel_routed_to_a_denied_member()
    {
        var (controller, db) = CreateController();
        var denied = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, denied, denied: true);

        var result = await controller.CreateRule(
            RuleWith(ChannelType.InApp, denied.ToString()), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task TestFireDryRun_fires_a_departed_stored_recipients_channel_at_the_caller()
    {
        var delivery = new Mock<IAlertDeliveryService>();
        IReadOnlyList<AlertRuleChannelSnapshot>? fired = null;
        delivery
            .Setup(d => d.TestFireDryRunAsync(
                It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(),
                It.IsAny<AlertPayload>(),
                It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<AlertRuleChannelSnapshot>, AlertPayload, CancellationToken>(
                (channels, _, _) => fired = channels)
            .ReturnsAsync([]);
        var (controller, db) = CreateController(delivery.Object);
        await AddMemberAsync(db, Subject);
        var departed = Guid.CreateVersion7();
        await SeedInAppRuleAsync(db, departed);

        var result = await controller.TestFireDryRun(
            new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning,
            [
                new CreateAlertRuleChannelRequest { ChannelType = ChannelType.InApp, Destination = departed.ToString() },
            ]),
            CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>();
        fired.Should().ContainSingle().Which.Destination.Should().Be(Subject.ToString());
    }

    private static InAppRecipientResponse? RecipientOf(ActionResult<AlertRuleResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeOfType<AlertRuleResponse>()
            .Subject.Channels.Should().ContainSingle().Subject.Recipient;

    [Fact]
    public async Task GetRule_names_the_in_app_recipient_for_a_caller_who_may_edit()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var rule = await SeedInAppRuleAsync(db, Subject);

        var recipient = RecipientOf(await controller.GetRule(rule.Id, CancellationToken.None));

        recipient.Should().BeEquivalentTo(new InAppRecipientResponse
        {
            SubjectId = Subject,
            Name = Subject.ToString(),
            CanReceive = true,
        });
    }

    [Fact]
    public async Task GetRule_describes_no_recipient_to_a_read_only_caller()
    {
        var (controller, db) = CreateController(grantedScope: Scope.AlertsRead);
        await AddMemberAsync(db, Subject);
        var rule = await SeedInAppRuleAsync(db, Subject);

        RecipientOf(await controller.GetRule(rule.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetRule_marks_a_recipient_who_cannot_receive()
    {
        var (controller, db) = CreateController();
        var departed = Guid.CreateVersion7();
        var denied = Guid.CreateVersion7();
        await AddMemberAsync(db, denied, denied: true);
        var departedRule = await SeedInAppRuleAsync(db, departed);
        var deniedRule = await SeedInAppRuleAsync(db, denied);

        RecipientOf(await controller.GetRule(departedRule.Id, CancellationToken.None))
            .Should().BeEquivalentTo(new InAppRecipientResponse { SubjectId = departed, Name = null, CanReceive = false });
        RecipientOf(await controller.GetRule(deniedRule.Id, CancellationToken.None))
            .Should().BeEquivalentTo(new InAppRecipientResponse { SubjectId = denied, Name = null, CanReceive = false });
    }

    [Fact]
    public async Task GetRule_marks_a_stored_channel_that_names_no_one()
    {
        var (controller, db) = CreateController();
        var rule = await SeedInAppRuleAsync(db, Guid.Empty);
        rule = await db.AlertRules.Include(r => r.Channels).SingleAsync(r => r.Id == rule.Id);
        rule.Channels.Single().Destination = string.Empty;
        await db.SaveChangesAsync();

        RecipientOf(await controller.GetRule(rule.Id, CancellationToken.None))
            .Should().BeEquivalentTo(new InAppRecipientResponse { SubjectId = null, Name = null, CanReceive = false });
    }

    [Fact]
    public async Task GetInAppRecipients_lists_the_people_who_may_receive()
    {
        var (controller, db) = CreateController();
        var caregiver = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        await AddMemberAsync(db, caregiver);
        await AddMemberAsync(db, Guid.CreateVersion7(), isSystemSubject: true);
        await AddMemberAsync(db, Guid.CreateVersion7(), denied: true);

        var result = await controller.GetInAppRecipients(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Subject.Value.Should().BeAssignableTo<List<InAppRecipientResponse>>()
            .Subject.Select(r => r.SubjectId).Should().BeEquivalentTo(new Guid?[] { Subject, caregiver });
    }

    [Fact]
    public async Task UpdateRule_rejects_discord_channel_destination_that_is_a_webhook_url()
    {
        var (controller, db) = CreateController();
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
        };
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync();

        var result = await controller.UpdateRule(rule.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels =
            [
                new CreateAlertRuleChannelRequest
                {
                    ChannelType = ChannelType.DiscordChannel,
                    Destination = "https://discord.com/api/webhooks/123/abc",
                },
            ],
        }, CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    private const string SlackChannelId = "C00FAKECHAN1";

    /// <summary>Makes <paramref name="subjectId"/> the caller, whose access ends at <paramref name="accessEndsAt"/>.</summary>
    private static void ActAs(AlertRulesController controller, Guid? subjectId, DateTime? accessEndsAt = null)
    {
        var http = controller.ControllerContext.HttpContext;
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId, TenantId = Tenant };
        if (subjectId is { } subject)
            new Nocturne.API.Middleware.RequestMembership(
                    subject, Tenant,
                    new Nocturne.API.Middleware.MembershipFacts(
                        Guid.CreateVersion7(),
                        new Nocturne.Core.Contracts.Multitenancy.TenantMemberAccess(new HashSet<string> { "*" }, false, accessEndsAt),
                        new Nocturne.Core.Contracts.Multitenancy.TenantMemberAccess(new HashSet<string> { "*" }, false, accessEndsAt),
                        null))
                .StoreOn(http);
    }

    private static async Task<List<AlertRuleChannelEntity>> StoredChannelsAsync(NocturneDbContext db) =>
        await db.AlertRuleChannels.AsNoTracking().OrderBy(c => c.SortOrder).ToListAsync();

    private static CreateAlertRuleChannelRequest Typed(ChannelType type, string destination) =>
        new() { ChannelType = type, Destination = destination };

    [Fact]
    public async Task A_typed_in_channel_is_stamped_with_the_member_who_saves_it_and_stops_when_their_access_ends()
    {
        var (controller, db) = CreateController();
        var ends = DateTime.UtcNow.AddDays(3);
        await AddMemberAsync(db, Subject);
        ActAs(controller, Subject, ends);

        await controller.CreateRule(RuleWith(ChannelType.DiscordChannel, ChannelSnowflake), CancellationToken.None);

        (await StoredChannelsAsync(db)).Should().ContainSingle().Which.Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == Subject && c.StopsAt == ends);
    }

    [Fact]
    public async Task A_whatsapp_number_no_link_names_is_stamped_like_a_typed_in_channel_and_a_linked_one_is_not()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        await LinkIdentityAsync(db, "whatsapp", WhatsAppWaId);
        var ends = DateTime.UtcNow.AddDays(3);
        ActAs(controller, Subject, ends);

        await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels = [Typed(ChannelType.WhatsAppDm, "+15551234567"), Typed(ChannelType.WhatsAppDm, "+" + WhatsAppWaId)],
        }, CancellationToken.None);

        var stored = await StoredChannelsAsync(db);
        stored[0].Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == Subject && c.StopsAt == ends && c.RecipientSubjectId == null);
        stored[1].Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == null && c.StopsAt == null && c.RecipientSubjectId == Subject);
    }

    [Fact]
    public async Task A_typed_whatsapp_number_stays_typed_when_the_rule_is_saved_after_a_member_links_it()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var ends = DateTime.UtcNow.AddDays(3);
        ActAs(controller, Subject, ends);
        var number = Typed(ChannelType.WhatsAppDm, "+" + WhatsAppWaId);
        var ruleId = await CreateWithAsync(controller, number);
        await LinkIdentityAsync(db, "whatsapp", WhatsAppWaId);

        var saved = OkRule(await controller.UpdateRule(ruleId, new UpdateAlertRuleRequest
        {
            Name = "Renamed",
            ConditionType = AlertConditionType.Threshold,
            Channels = [number],
        }, CancellationToken.None));

        (await StoredChannelsAsync(db)).Should().ContainSingle().Which.Should().Match<AlertRuleChannelEntity>(
            c => c.RecipientSubjectId == null && c.AddedBySubjectId == Subject && c.StopsAt == ends,
            "a later unlink must leave the number delivering as it was typed in, not stop it for good");
        saved.Channels.Should().ContainSingle().Which.Should().Match<AlertRuleChannelResponse>(
            c => c.State == AlertChannelState.Active && c.TypedIn == false && c.StopsAt == null && c.AddedByName == null,
            "the link decides it while it lasts, so the typed-in stop date does not apply");
    }

    [Fact]
    public async Task A_typed_whatsapp_number_a_member_has_linked_cannot_be_kept()
    {
        var (controller, db) = CreateController();
        var rule = await SeedStoppedRuleAsync(db, Guid.CreateVersion7());
        var channel = await db.AlertRuleChannels.SingleAsync(c => c.ChannelType == ChannelType.DiscordChannel);
        channel.ChannelType = ChannelType.WhatsAppDm;
        channel.Destination = "+" + WhatsAppWaId;
        await db.SaveChangesAsync();
        await LinkIdentityAsync(db, "whatsapp", WhatsAppWaId);
        db.ChangeTracker.Clear();
        ActAs(controller, Subject);

        var result = await controller.KeepChannel(rule.Id, channel.Id, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await db.AlertRuleChannels.AsNoTracking().SingleAsync(c => c.Id == channel.Id)).AddedBySubjectId
            .Should().NotBe(Subject, "the link decides the channel, so its typed-in stamps are not written again");
    }

    [Fact]
    public async Task A_stopped_whatsapp_number_no_link_names_can_be_kept()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var rule = await SeedStoppedRuleAsync(db, Guid.CreateVersion7());
        var channel = await db.AlertRuleChannels.SingleAsync(c => c.ChannelType == ChannelType.DiscordChannel);
        channel.ChannelType = ChannelType.WhatsAppDm;
        channel.Destination = "+15551234567";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        ActAs(controller, Subject);

        var kept = OkRule(await controller.KeepChannel(rule.Id, channel.Id, CancellationToken.None));

        kept.Channels.Single(c => c.Id == channel.Id).State.Should().Be(AlertChannelState.Active);
    }

    [Fact]
    public async Task A_typed_in_channel_saved_by_no_member_is_not_stamped()
    {
        var (controller, db) = CreateController();
        ActAs(controller, subjectId: null);

        await controller.CreateRule(RuleWith(ChannelType.DiscordChannel, ChannelSnowflake), CancellationToken.None);

        (await StoredChannelsAsync(db)).Should().ContainSingle().Which.Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == null && c.StopsAt == null);
    }

    [Fact]
    public async Task An_unchanged_channel_keeps_its_stamps_when_another_member_saves_the_rule_and_a_changed_one_is_stamped_again()
    {
        var (controller, db) = CreateController();
        var sitterEnds = DateTime.UtcNow.AddDays(3);
        var other = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        ActAs(controller, Subject, sitterEnds);
        var created = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels = [Typed(ChannelType.DiscordChannel, ChannelSnowflake), Typed(ChannelType.SlackChannel, SlackChannelId)],
        }, CancellationToken.None);
        var ruleId = ((AlertRuleResponse)((CreatedAtActionResult)created.Result!).Value!).Id;

        await AddMemberAsync(db, other);
        ActAs(controller, other);
        await controller.UpdateRule(ruleId, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels = [Typed(ChannelType.DiscordChannel, ChannelSnowflake), Typed(ChannelType.SlackChannel, "C00FAKECHAN2")],
        }, CancellationToken.None);

        var stored = await StoredChannelsAsync(db);
        stored.Should().HaveCount(2);
        stored[0].Should().Match<AlertRuleChannelEntity>(c => c.AddedBySubjectId == Subject && c.StopsAt == sitterEnds,
            "the channel came back as it was stored");
        stored[1].Should().Match<AlertRuleChannelEntity>(c => c.AddedBySubjectId == other && c.StopsAt == null,
            "its destination changed, so the member who saved it added it");
    }

    /// <summary>A rule with a Discord channel added by <paramref name="adder"/> that stopped yesterday, and an in-app channel.</summary>
    private static async Task<AlertRuleEntity> SeedStoppedRuleAsync(NocturneDbContext db, Guid adder)
    {
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
        };
        rule.Channels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertRuleId = rule.Id,
            ChannelType = ChannelType.DiscordChannel,
            Destination = ChannelSnowflake,
            AddedBySubjectId = adder,
            StopsAt = DateTime.UtcNow.AddDays(-1),
        });
        rule.Channels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertRuleId = rule.Id,
            ChannelType = ChannelType.InApp,
            Destination = Subject.ToString(),
            SortOrder = 1,
        });
        db.AlertRules.Add(rule);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return rule;
    }

    private static AlertRuleResponse OkRule(ActionResult<AlertRuleResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;

    [Fact]
    public async Task Keeping_a_stopped_channel_as_a_member_with_no_end_date_makes_it_last()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var rule = await SeedStoppedRuleAsync(db, Guid.CreateVersion7());
        var channel = rule.Channels.Single(c => c.ChannelType == ChannelType.DiscordChannel);
        ActAs(controller, Subject);

        var kept = OkRule(await controller.KeepChannel(rule.Id, channel.Id, CancellationToken.None));

        (await StoredChannelsAsync(db))[0].Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == Subject && c.StopsAt == null);
        kept.Channels.Single(c => c.Id == channel.Id).State.Should().Be(AlertChannelState.Active);
    }

    [Fact]
    public async Task Keeping_a_stopped_channel_as_a_member_whose_access_ends_keeps_it_only_until_then()
    {
        var (controller, db) = CreateController();
        await AddMemberAsync(db, Subject);
        var rule = await SeedStoppedRuleAsync(db, Guid.CreateVersion7());
        var channel = rule.Channels.Single(c => c.ChannelType == ChannelType.DiscordChannel);
        var ends = DateTime.UtcNow.AddDays(2);
        ActAs(controller, Subject, ends);

        await controller.KeepChannel(rule.Id, channel.Id, CancellationToken.None);

        (await StoredChannelsAsync(db))[0].Should().Match<AlertRuleChannelEntity>(
            c => c.AddedBySubjectId == Subject && c.StopsAt == ends);
    }

    [Fact]
    public async Task A_channel_to_a_member_cannot_be_kept()
    {
        var (controller, db) = CreateController();
        var rule = await SeedStoppedRuleAsync(db, Guid.CreateVersion7());
        var inApp = rule.Channels.Single(c => c.ChannelType == ChannelType.InApp);

        var result = await controller.KeepChannel(rule.Id, inApp.Id, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await StoredChannelsAsync(db))[1].AddedBySubjectId.Should().BeNull();
    }

    [Fact]
    public async Task A_caller_who_may_edit_sees_each_channels_state_and_the_members_it_names()
    {
        var (controller, db) = CreateController();
        var sitter = Guid.CreateVersion7();
        var departed = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = sitter, Name = "Sitter" });
        db.Subjects.Add(new SubjectEntity { Id = departed, Name = "Departed" });
        await db.SaveChangesAsync();
        var rule = await SeedStoppedRuleAsync(db, sitter);
        db.AlertRuleChannels.Add(new AlertRuleChannelEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertRuleId = rule.Id,
            ChannelType = ChannelType.DiscordDm,
            Destination = DiscordUserSnowflake,
            RecipientSubjectId = departed,
            SortOrder = 2,
        });
        await db.SaveChangesAsync();

        var channels = OkRule(await controller.GetRule(rule.Id, CancellationToken.None)).Channels;

        var stopped = channels.Single(c => c.ChannelType == ChannelType.DiscordChannel);
        stopped.State.Should().Be(AlertChannelState.Stopped);
        stopped.AddedByName.Should().Be("Sitter");
        stopped.StopsAt.Should().NotBeNull().And.BeBefore(DateTime.UtcNow);
        var dm = channels.Single(c => c.ChannelType == ChannelType.DiscordDm);
        dm.State.Should().Be(AlertChannelState.NoRecipient);
        dm.MemberName.Should().Be("Departed", "the link is gone, and the channel stored who it belonged to");
        channels.Single(c => c.ChannelType == ChannelType.InApp).State.Should().Be(AlertChannelState.NoRecipient,
            "the in-app channel names a subject who is not a member");
    }

    [Fact]
    public async Task A_read_only_caller_sees_each_channels_state_and_no_one_behind_it()
    {
        var (controller, db) = CreateController(grantedScope: Scope.AlertsRead);
        var sitter = Guid.CreateVersion7();
        db.Subjects.Add(new SubjectEntity { Id = sitter, Name = "Sitter" });
        await db.SaveChangesAsync();
        var rule = await SeedStoppedRuleAsync(db, sitter);

        var channels = OkRule(await controller.GetRule(rule.Id, CancellationToken.None)).Channels;

        channels.Single(c => c.ChannelType == ChannelType.DiscordChannel).State.Should().Be(AlertChannelState.Stopped);
        channels.Single(c => c.ChannelType == ChannelType.InApp).State.Should().Be(AlertChannelState.NoRecipient);
        channels.Should().AllSatisfy(c =>
        {
            c.Recipient.Should().BeNull();
            c.MemberName.Should().BeNull();
            c.TypedIn.Should().BeNull();
            c.AddedByName.Should().BeNull();
            c.StopsAt.Should().BeNull();
        });
    }

    private async Task<Guid> CreateWithAsync(AlertRulesController controller, params CreateAlertRuleChannelRequest[] channels)
    {
        var created = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels = [.. channels],
        }, CancellationToken.None);
        return ((AlertRuleResponse)((CreatedAtActionResult)created.Result!).Value!).Id;
    }

    private static Task UpdateWithAsync(AlertRulesController controller, Guid ruleId, params CreateAlertRuleChannelRequest[] channels) =>
        controller.UpdateRule(ruleId, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            Channels = [.. channels],
        }, CancellationToken.None);

    [Fact]
    public async Task A_channel_added_again_beside_its_copy_takes_the_stamps_of_the_member_who_saves_it()
    {
        var (controller, db) = CreateController();
        var sitterEnds = DateTime.UtcNow.AddDays(3);
        var lasting = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        ActAs(controller, Subject, sitterEnds);
        var ruleId = await CreateWithAsync(controller, Typed(ChannelType.DiscordChannel, ChannelSnowflake));

        await AddMemberAsync(db, lasting);
        ActAs(controller, lasting);
        await UpdateWithAsync(controller, ruleId,
            Typed(ChannelType.DiscordChannel, ChannelSnowflake), Typed(ChannelType.DiscordChannel, ChannelSnowflake));

        (await StoredChannelsAsync(db)).Should().HaveCount(2).And.AllSatisfy(c =>
            c.Should().Match<AlertRuleChannelEntity>(r => r.AddedBySubjectId == lasting && r.StopsAt == null,
                "with two copies the key cannot tell which is which, so each is stamped by its writer"));
    }

    [Fact]
    public async Task Copies_stored_with_different_stamps_are_each_stamped_by_the_member_who_saves_them_back()
    {
        var (controller, db) = CreateController();
        var sitterEnds = DateTime.UtcNow.AddDays(3);
        var lasting = Guid.CreateVersion7();
        await AddMemberAsync(db, Subject);
        ActAs(controller, Subject, sitterEnds);
        var ruleId = await CreateWithAsync(controller,
            Typed(ChannelType.DiscordChannel, ChannelSnowflake), Typed(ChannelType.DiscordChannel, ChannelSnowflake));
        var lastingCopy = await db.AlertRuleChannels.OrderBy(c => c.SortOrder).LastAsync();
        lastingCopy.AddedBySubjectId = lasting;
        lastingCopy.StopsAt = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var editor = Guid.CreateVersion7();
        var editorEnds = DateTime.UtcNow.AddDays(5);
        await AddMemberAsync(db, editor);
        ActAs(controller, editor, editorEnds);
        await UpdateWithAsync(controller, ruleId,
            Typed(ChannelType.DiscordChannel, ChannelSnowflake), Typed(ChannelType.DiscordChannel, ChannelSnowflake));

        (await StoredChannelsAsync(db)).Should().HaveCount(2).And.AllSatisfy(c =>
            c.Should().Match<AlertRuleChannelEntity>(r => r.AddedBySubjectId == editor && r.StopsAt == editorEnds,
                "neither copy takes the other's stop"));
    }

    [Fact]
    public async Task A_dry_run_answers_with_the_channels_it_did_not_send()
    {
        var notSent = new AlertChannelNotSent(0, ChannelType.DiscordDm, AlertChannelState.NoRecipient);
        var delivery = new Mock<IAlertDeliveryService>();
        delivery.Setup(d => d.TestFireDryRunAsync(
                It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([notSent]);
        var (controller, _) = CreateController(delivery.Object);

        var result = await controller.TestFireDryRun(
            new TestFireDryRunRequest("Low", AlertRuleSeverity.Warning,
                [new CreateAlertRuleChannelRequest { ChannelType = ChannelType.DiscordDm, Destination = DiscordUserSnowflake }]),
            CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>()
            .Which.Value.Should().BeOfType<TestFireResponse>()
            .Which.NotSent.Should().Equal(notSent);
    }

    [Fact]
    public async Task A_test_fire_of_a_saved_rule_answers_with_the_channels_it_did_not_send()
    {
        var notSent = new AlertChannelNotSent(1, ChannelType.DiscordChannel, AlertChannelState.Stopped);
        var delivery = new Mock<IAlertDeliveryService>();
        IReadOnlyList<AlertRuleChannelSnapshot>? fired = null;
        delivery.Setup(d => d.TestFireAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, IReadOnlyList<AlertRuleChannelSnapshot> channels, AlertPayload _, CancellationToken _) => fired = channels)
            .ReturnsAsync(new AlertTestFire(Guid.NewGuid(), [notSent]));
        var (controller, _) = CreateController(delivery.Object);
        var ruleId = await CreateWithAsync(controller,
            Typed(ChannelType.Webhook, "https://example.test/hook"), Typed(ChannelType.DiscordChannel, ChannelSnowflake));

        var result = await controller.TestFire(ruleId, CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>()
            .Which.Value.Should().BeOfType<TestFireResponse>()
            .Which.NotSent.Should().Equal(notSent);
        fired!.Select(c => c.ChannelType).Should().Equal(
            [ChannelType.Webhook, ChannelType.DiscordChannel], "the index counts the channels in the order the editor shows");
    }

    [Fact]
    public async Task A_test_fire_of_a_saved_rule_that_reached_every_channel_answers_with_an_empty_list()
    {
        var delivery = new Mock<IAlertDeliveryService>();
        delivery.Setup(d => d.TestFireAsync(
                It.IsAny<Guid>(), It.IsAny<IReadOnlyList<AlertRuleChannelSnapshot>>(), It.IsAny<AlertPayload>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertTestFire(Guid.NewGuid(), []));
        var (controller, _) = CreateController(delivery.Object);
        var ruleId = await CreateWithAsync(controller, Typed(ChannelType.DiscordChannel, ChannelSnowflake));

        var result = await controller.TestFire(ruleId, CancellationToken.None);

        result.Should().BeOfType<AcceptedResult>()
            .Which.Value.Should().BeOfType<TestFireResponse>()
            .Which.NotSent.Should().BeEmpty();
    }
}
