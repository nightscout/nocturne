using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>Which open rules reach nobody, so the engine is told that they silence nothing.</summary>
[Trait("Category", "Unit")]
public class AlertSupersessionReaderTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Higher = Guid.NewGuid();
    private static readonly Guid Lower = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 11, 22, 3, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Member = Guid.NewGuid();

    private readonly Mock<IAlertRepository> _repository = new();
    private readonly Mock<IAlertRuleRepository> _rules = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly TestRelayGate _relay = TestRelayGate.Carrying(ChannelType.SlackChannel);
    private readonly FakeTimeProvider _botTime = new(Now);
    private readonly BotHealthService _bot;

    public AlertSupersessionReaderTests() => _bot = new BotHealthService(_botTime);

    private async Task<AlertSupersession> ReadAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels, bool open = true, params Guid[] opening)
    {
        _repository.Setup(r => r.GetSupersessionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new AlertSupersession(
                new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower] },
                new Dictionary<Guid, AlertRuleSeverity> { [Higher] = AlertRuleSeverity.Critical, [Lower] = AlertRuleSeverity.Warning },
                open ? new HashSet<Guid> { Higher, Lower } : new HashSet<Guid> { Lower },
                new HashSet<Guid>()));
        _rules.Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>> { [Higher] = channels });
        var reader = new AlertSupersessionReader(
                _repository.Object, _rules.Object, SettableTenantAccessor.Resolved(Tenant), _members.Object,
                Mock.Of<INocturneDbContextFactory>(), _relay, _bot, new FakeTimeProvider(Now),
                NullLogger<AlertSupersessionReader>.Instance);
        return opening.Length == 0
            ? await reader.ReadAsync(CancellationToken.None)
            : await reader.ReadForPassAsync(opening, CancellationToken.None);
    }

    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination = "place", DateTime? stopsAt = null, int fromLevel = 0) =>
        new(Guid.NewGuid(), Higher, type, destination, null, 0, StopsAt: stopsAt, FromLevel: fromLevel);

    public static TheoryData<string, AlertRuleChannelSnapshot[], bool> Channels => new()
    {
        { "a working webhook", [Channel(ChannelType.Webhook)], true },
        { "a webhook that stops later", [Channel(ChannelType.Webhook, stopsAt: Now.AddMinutes(1))], true },
        { "a stopped webhook", [Channel(ChannelType.Webhook, stopsAt: Now)], false },
        { "a stopped webhook beside a working one", [Channel(ChannelType.Webhook, stopsAt: Now), Channel(ChannelType.Webhook)], true },
        { "a working channel at a higher level", [Channel(ChannelType.Webhook, stopsAt: Now), Channel(ChannelType.Webhook, fromLevel: 2)], true },
        { "no channel, so in-app is not used", [], false },
        { "in-app to a member with access", [Channel(ChannelType.InApp, Member.ToString())], true },
        { "in-app to somebody who left", [Channel(ChannelType.InApp, Guid.NewGuid().ToString())], false },
        { "in-app without a recipient", [Channel(ChannelType.InApp, "")], false },
        { "a kind with no delivery path", [Channel(ChannelType.WebPush)], false },
        { "a companion", [Channel(ChannelType.DeviceAction, DeviceKinds.Companion)], true },
        { "a TV", [Channel(ChannelType.DeviceAction, DeviceKinds.Tv)], false },
        { "a platform the bot reaches", [Channel(ChannelType.DiscordChannel)], true },
        { "a platform the bot lacks", [Channel(ChannelType.TelegramGroup)], false },
        { "a platform on the relay while it is down, whose fallback carries the alert", [Channel(ChannelType.SlackChannel)], true },
    };

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task An_open_rule_silences_only_while_one_of_its_channels_reaches_somebody(
        string what, AlertRuleChannelSnapshot[] channels, bool reaches)
    {
        _bot.Record(["discord", "slack"]);
        _relay.Health = TestRelayGate.PlanEnded;
        _members.Setup(m => m.ListLivePeopleAsync(Tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TenantMemberRecord(
                    Id: Guid.CreateVersion7(), TenantId: Tenant, SubjectId: Member, SubjectName: "Member",
                    SubjectUsername: null, SubjectIsActive: true, IsSystemSubject: false, IsDemoSubject: false, SubjectKind: SubjectKind.Local, HomeServer: null,
                    IsPlatformAdmin: false, HasConfirmedEmail: true, Roles: [], DirectPermissions: [Scope.FullAccess],
                    Label: null, Username: null, LimitTo24Hours: false, AccessEndsAt: null, LastUsedAt: null,
                    CreatedFromInviteId: null, SysCreatedAt: Now, Reasons: []),
            ]);

        var read = await ReadAsync(channels);

        read.Unheard.Contains(Higher).Should().Be(!reaches, what);
        RustEnvelopeMapper.BuildSupersession(read)!.Muted.Should().Equal(reaches ? [] : [Higher]);
    }

    [Theory]
    [InlineData(false, 2, true)]
    [InlineData(false, 3, false)]
    [InlineData(true, 2, true)]
    [InlineData(true, 3, false)]
    [InlineData(false, 3, true, ChannelType.SlackChannel)]
    [InlineData(true, 3, true, ChannelType.SlackChannel)]
    public async Task A_bot_not_heard_from_for_two_minutes_sends_only_through_the_relay_and_a_restart_gives_it_that_long(
        bool heard, int minutes, bool reaches, ChannelType type = ChannelType.TelegramGroup)
    {
        if (heard)
            _bot.Record(["telegram"]);
        _botTime.Advance(TimeSpan.FromMinutes(minutes));

        (await ReadAsync([Channel(type)])).Unheard.Contains(Higher).Should().Be(!reaches);
    }

    [Fact]
    public async Task Members_who_cannot_be_read_decide_nothing_on_open_alerts_and_silence_no_alert_that_opens()
    {
        _members.Setup(m => m.ListLivePeopleAsync(Tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("the store is away"));
        var inApp = Channel(ChannelType.InApp, Member.ToString());

        await FluentActions.Awaiting(() => ReadAsync([inApp])).Should().ThrowAsync<NpgsqlException>();
        (await ReadAsync([inApp], opening: [Lower])).Unheard.Should().Equal(Higher);
    }

    [Fact]
    public async Task A_rule_that_opens_in_the_pass_silences_nothing_when_its_channels_do_not_work()
    {
        var read = await ReadAsync([Channel(ChannelType.Webhook, stopsAt: Now)], open: false, opening: [Higher, Lower]);

        read.Unheard.Should().BeEmpty("it is not open yet");
        read.WithOpened(Higher, muted: false).Unheard.Should().Equal(Higher);
    }

    [Fact]
    public async Task Channels_are_not_read_while_no_rule_that_supersedes_another_is_open_or_opening()
    {
        await ReadAsync([], open: false, opening: [Lower]);

        _rules.VerifyNoOtherCalls();
    }
}
