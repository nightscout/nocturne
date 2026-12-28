using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// What a rule read says of a channel's destination: everything to a caller who may edit alert rules,
/// and to one who may only read them, that there is a channel, never where it goes. The responses are
/// read as the JSON a client gets.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerWithheldDestinationTests
{
    private static readonly Guid Tenant = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid Caller = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid OtherMember = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private const string MetadataAddress = "metadata-address.example.test";

    private readonly NocturneDbContext _db = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
    { TenantId = Tenant };

    private AlertRulesController ControllerFor(string scope, Guid? subjectId)
    {
        var contexts = new TestNocturneDbContextFactory(_db);
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId, TenantId = Tenant };
        http.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { scope };
        return new AlertRulesController(
            TestRelayGate.Off,
            contexts,
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, TimeProvider.System),
            new AlertRepository(contexts),
            new AlertRuleRepository(contexts, TimeProvider.System),
            new DndWindowRepository(contexts, TimeProvider.System),
            SettableTenantAccessor.Resolved(Tenant),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private async Task<Guid> SeedRuleAsync(params (ChannelType Type, string Destination, string? Metadata)[] channels)
    {
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = "{}",
            IsEnabled = true,
            Channels =
            [
                .. channels.Select((c, i) => new AlertRuleChannelEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = Tenant,
                    ChannelType = c.Type,
                    Destination = c.Destination,
                    DestinationLabel = $"Label {i}",
                    Metadata = c.Metadata,
                    SortOrder = i,
                }),
            ],
        };
        _db.AlertRules.Add(rule);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return rule.Id;
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonNode Body<T>(ActionResult<T> result) =>
        JsonSerializer.SerializeToNode(((ObjectResult)result.Result!).Value, Web)!;

    /// <summary>The channels of the rule as each of the two reads gives them.</summary>
    private static async Task<IReadOnlyList<JsonArray>> ReadBothWaysAsync(AlertRulesController controller, Guid ruleId) =>
    [
        Body(await controller.GetRule(ruleId, CancellationToken.None))["channels"]!.AsArray(),
        Body(await controller.GetRules(CancellationToken.None)).AsArray()
            .Single(r => r!["id"]!.GetValue<Guid>() == ruleId)!["channels"]!.AsArray(),
    ];

    public static TheoryData<ChannelType> EveryChannelType => new(Enum.GetValues<ChannelType>());

    [Theory]
    [MemberData(nameof(EveryChannelType))]
    public async Task A_reader_gets_the_type_label_and_state_of_a_channel_and_not_where_it_goes(ChannelType type)
    {
        var destination = type == ChannelType.InApp ? OtherMember.ToString() : "the-address";
        var ruleId = await SeedRuleAsync((type, destination, $$"""{"url":"{{MetadataAddress}}"}"""));

        foreach (var channels in await ReadBothWaysAsync(ControllerFor(Scope.AlertsRead, Caller), ruleId))
        {
            var channel = channels.Should().ContainSingle().Subject!.AsObject();
            channel["channelType"]!.GetValue<string>().Should().Be(EnumWireNames<ChannelType>.Of(type));
            channel["destinationLabel"]!.GetValue<string>().Should().Be("Label 0");
            channel["state"].Should().NotBeNull();
            channel.ContainsKey("destination").Should().BeFalse("an address is left out, not emptied");
            channel.ToJsonString().Should().NotContain(destination).And.NotContain(MetadataAddress);
        }
    }

    [Theory]
    [MemberData(nameof(EveryChannelType))]
    public async Task A_caller_who_may_edit_gets_the_destination_and_metadata(ChannelType type)
    {
        var destination = type == ChannelType.InApp ? OtherMember.ToString() : "the-address";
        var ruleId = await SeedRuleAsync((type, destination, $$"""{"url":"{{MetadataAddress}}"}"""));

        foreach (var channels in await ReadBothWaysAsync(ControllerFor(Scope.AlertsReadWrite, Caller), ruleId))
        {
            var channel = channels.Should().ContainSingle().Subject!.AsObject();
            channel["destination"]!.GetValue<string>().Should().Be(destination);
            channel["metadata"]!["url"]!.GetValue<string>().Should().Be(MetadataAddress);
            channel.ContainsKey("sameDestinationId").Should().BeFalse();
            channel.ContainsKey("goesToCaller").Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_reader_gets_only_the_known_capabilities_of_a_device_channel()
    {
        var ruleId = await SeedRuleAsync(
            (ChannelType.DeviceAction, "companion", $$"""{"capabilities":["notify","{{MetadataAddress}}"],"token":"secret"}"""));

        foreach (var channels in await ReadBothWaysAsync(ControllerFor(Scope.AlertsRead, Caller), ruleId))
            channels.Single()!["metadata"]!.ToJsonString().Should().Be("""{"capabilities":["notify"]}""");
    }

    [Fact]
    public async Task A_reader_is_told_whether_an_in_app_channel_goes_to_them()
    {
        var ruleId = await SeedRuleAsync(
            (ChannelType.InApp, Caller.ToString().ToUpperInvariant(), null),
            (ChannelType.InApp, OtherMember.ToString(), null),
            (ChannelType.Webhook, "https://example.test/hook", null));

        foreach (var channels in await ReadBothWaysAsync(ControllerFor(Scope.AlertsRead, Caller), ruleId))
        {
            channels[0]!["goesToCaller"]!.GetValue<bool>().Should().BeTrue();
            channels[1]!["goesToCaller"]!.GetValue<bool>().Should().BeFalse();
            channels[2]!.AsObject().ContainsKey("goesToCaller").Should().BeFalse();
        }

        foreach (var channels in await ReadBothWaysAsync(ControllerFor(Scope.AlertsRead, subjectId: null), ruleId))
            channels[0]!["goesToCaller"]!.GetValue<bool>().Should().BeFalse("a caller who is no person is no member");
    }

    /// <summary>The rule page reads one rule by itself and the rest in the list, and compares the two.</summary>
    [Fact]
    public async Task A_reader_can_tell_which_channels_of_two_rules_go_to_one_place()
    {
        var replacing = await SeedRuleAsync(
            (ChannelType.Webhook, "https://example.test/a", null), (ChannelType.DiscordDm, "1", null));
        var replaced = await SeedRuleAsync(
            (ChannelType.Webhook, "https://example.test/b", null),
            (ChannelType.Webhook, "https://example.test/a", null),
            (ChannelType.TelegramDm, "1", null));
        var controller = ControllerFor(Scope.AlertsRead, Caller);

        static Guid Id(JsonNode? channel) => channel!["sameDestinationId"]!.GetValue<Guid>();
        var own = (await ReadBothWaysAsync(controller, replacing))[0].Select(Id).ToList();
        var inList = (await ReadBothWaysAsync(controller, replaced))[1].Select(Id).ToList();

        inList[1].Should().Be(own[0]);
        inList[0].Should().NotBe(own[0], "another address of the same type is another place");
        inList[2].Should().NotBe(own[1], "one text on another platform is another place");
        (await ReadBothWaysAsync(controller, replaced))[0].Select(Id).Should().Equal(inList);
    }

    [Fact]
    public async Task Saving_what_a_caller_who_may_edit_was_sent_keeps_the_destination()
    {
        const string snowflake = "1234567890123456789";
        var ruleId = await SeedRuleAsync((ChannelType.DiscordChannel, snowflake, null));
        var controller = ControllerFor(Scope.AlertsReadWrite, Caller);
        var read = (await ReadBothWaysAsync(controller, ruleId))[0].Single()!;

        var saved = Body(await controller.UpdateRule(ruleId, new UpdateAlertRuleRequest
        {
            Name = "Renamed",
            ConditionType = AlertConditionType.Threshold,
            Channels = [read.Deserialize<CreateAlertRuleChannelRequest>(Web)!],
        }, CancellationToken.None));

        saved["channels"]!.AsArray().Single()!["destination"]!.GetValue<string>().Should().Be(snowflake);
        (await _db.AlertRuleChannels.AsNoTracking().SingleAsync()).Destination.Should().Be(snowflake);
    }
}
