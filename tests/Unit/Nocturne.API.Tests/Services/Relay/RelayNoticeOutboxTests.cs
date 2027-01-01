using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Chat;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// The messages of a relay outage to the fallback channels: one when it starts and one when it ends, a few
/// more tries for a channel that does not take one, and then a word to the owners.
/// </summary>
[Trait("Category", "Unit")]
public class RelayNoticeOutboxTests
{
    private const string Email = "alerts@example.org";

    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();
    private static readonly DateTimeOffset Since = new(2026, 12, 25, 8, 1, 0, TimeSpan.Zero);

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"relay_notices_{Guid.NewGuid()}", Tenant);
    private readonly FakeTimeProvider _time = new(Since.AddMinutes(2));
    private readonly Mock<IInAppNotificationService> _notifications = new();
    private readonly Mock<IRelayFallbackChannels> _fallback = new();
    private readonly Endpoint _bot = new() { Status = HttpStatusCode.Accepted };
    private readonly Endpoint _webhook = new() { Status = HttpStatusCode.OK };
    private List<AlertRuleChannelSnapshot> _channels = [Channel(ChannelType.Webhook, WebhookTestHarness.Url)];

    private sealed class Endpoint : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; }
        public List<(string Path, JsonElement Body)> Received { get; } = [];

        /// <summary>The signature of the latest request, and the one its body and timestamp have under "shared".</summary>
        public (string? Sent, string? Expected) Signature { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            Received.Add((request.RequestUri!.AbsolutePath, JsonDocument.Parse(body).RootElement));
            var headers = request.Headers.Concat(request.Content.Headers).ToDictionary(h => h.Key, h => h.Value.Single());
            Signature = headers.TryGetValue("X-Nocturne-Signature", out var sent)
                ? (sent, WebhookSignature.Create("shared", body, long.Parse(headers["X-Nocturne-Timestamp"])))
                : (null, null);
            return new HttpResponseMessage(Status);
        }
    }

    private static AlertRuleChannelSnapshot Channel(ChannelType type, string destination) =>
        new(Guid.Empty, Guid.Empty, type, destination, null, 0);

    private static RelayHealth Down(params string[] platforms) =>
        new(RelayHealthState.Down, RelayHold.NotReachable, Since, new Dictionary<string, RelayTransportStatus>())
        {
            RelayPlatforms = platforms.ToHashSet(),
        };

    private RelayNoticeOutbox Outbox(bool isDemo = false)
    {
        var tenant = new SettableTenantAccessor(new TenantContext(Tenant, "acme", "Alex at home", IsActive: true, isDemo));
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(ChatBotProvider.HttpClientName)).Returns(() => new HttpClient(_bot, disposeHandler: false));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WEB_URL"] = "http://nocturne-web:5173",
            ["INSTANCE_KEY"] = "test-instance-key",
        }).Build();
        var services = new ServiceCollection()
            .AddSingleton(new ChatBotProvider(clients.Object, configuration, tenant, NullLogger<ChatBotProvider>.Instance))
            .AddSingleton(new WebhookProvider(
                WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
            // As a Windows server stores it: the message needs the IANA id.
            .AddSingleton(ChatDisplaysTests.Over(new Mock<ISubjectRepository>(), GlucoseUnitDefaults.MgDl, zone: "Eastern Standard Time", ownerTimeFormat: "24"))
            .BuildServiceProvider();
        _fallback.Setup(f => f.ChannelsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(() => _channels);
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([Owner.ToString()]);

        return new RelayNoticeOutbox(
            _factory.AsNocturneFactory(), tenant, _fallback.Object, owners.Object, _notifications.Object, services, _time,
            NullLogger<RelayNoticeOutbox>.Instance);
    }

    private Task StopAsync(params string[] relayed) =>
        Outbox().StoppedAsync(Since.AddMinutes(2), Since, Down(relayed), CancellationToken.None);

    private Task StopAgainAsync() =>
        Outbox().StoppedAsync(Since.AddHours(3), Since.AddHours(2), Down(), CancellationToken.None);

    private async Task<List<RelayNoticeDeliveryEntity>> RowsAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.RelayNoticeDeliveries.AsNoTracking().OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync();
    }

    private void VerifyOwnerTold(string channelType, string destination, Times times) =>
        _notifications.Verify(n => n.CreateNotificationUnlessActiveAsync(
            Owner.ToString(), InAppNotificationType.SystemFallbackFailed, NotificationLabel.FallbackFailed.ToWireString(),
            It.IsAny<string>(), It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.Is<Dictionary<string, object>>(m =>
                m["channelType"].ToString() == channelType && m["destination"].ToString() == destination),
            It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), times);

    private void VerifyNobodyTold() =>
        _notifications.Verify(n => n.CreateNotificationUnlessActiveAsync(
            It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task A_webhook_gets_a_message_of_its_own_kind_with_the_start_and_the_cause_and_no_glucose()
    {
        await StopAsync("discord");

        var body = _webhook.Received.Should().ContainSingle().Subject.Body;
        body.GetProperty("Kind").GetString().Should().Be("relay_stopped");
        body.GetProperty("Since").GetDateTime().Should().Be(Since.UtcDateTime);
        body.GetProperty("Cause").GetString().Should().Be("not_reachable");
        body.GetProperty("Site").GetString().Should().Be("Alex at home");
        body.GetProperty("Id").GetGuid().Should().Be((await RowsAsync()).Single().Id);
        body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("Kind", "Id", "TenantId", "Site", "Since", "Cause");
        Enum.GetNames<AlertPayloadKind>().Should().NotContain(Enum.GetNames<RelayNoticeKind>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_webhook_gets_it_signed_with_the_secret_it_has(bool hasSecret)
    {
        _channels =
        [
            Channel(ChannelType.Webhook, WebhookTestHarness.Url) with
            {
                Secret = hasSecret ? WebhookTestHarness.Encryption().Encrypt("shared") : null,
            },
        ];

        await StopAsync("discord");

        _webhook.Received.Should().ContainSingle();
        (_webhook.Signature.Sent is not null).Should().Be(hasSecret);
        _webhook.Signature.Sent.Should().Be(_webhook.Signature.Expected);
    }

    [Fact]
    public async Task A_chat_or_email_gets_it_by_its_own_route_with_the_sites_time_zone_and_clock_and_no_cause()
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];

        await StopAsync("discord");

        var (path, body) = _bot.Received.Should().ContainSingle().Subject;
        path.Should().Be("/api/v4/bot/notice");
        body.GetProperty("destination").GetString().Should().Be(Email);
        body.GetProperty("kind").GetString().Should().Be("relay_stopped");
        body.GetProperty("timeZone").GetString().Should().Be("America/New_York");
        body.GetProperty("timeFormat").GetString().Should().Be("24");
        body.GetProperty("deliveryId").GetGuid().Should().Be((await RowsAsync()).Single().Id);
        body.TryGetProperty("cause", out _).Should().BeFalse();
        body.TryGetProperty("payload", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_channel_on_the_relay_and_an_in_app_channel_get_none_and_one_set_twice_gets_one()
    {
        _channels =
        [
            Channel(ChannelType.DiscordChannel, "123"), Channel(ChannelType.InApp, Owner.ToString()),
            Channel(ChannelType.TelegramGroup, "-100"), Channel(ChannelType.TelegramGroup, "-100"),
        ];

        await StopAsync("discord");

        (await RowsAsync()).Should().ContainSingle().Which.ChannelType.Should().Be(ChannelType.TelegramGroup);
    }

    [Fact]
    public async Task A_demo_site_sends_none()
    {
        await Outbox(isDemo: true).StoppedAsync(Since.AddMinutes(2), Since, Down("discord"), CancellationToken.None);

        (await RowsAsync()).Should().BeEmpty();
        _webhook.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task The_end_of_an_outage_tells_only_who_was_told_of_its_start()
    {
        _channels = [Channel(ChannelType.Webhook, WebhookTestHarness.Url), Channel(ChannelType.ResendEmail, Email)];
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        await StopAsync();
        _bot.Status = HttpStatusCode.Accepted;
        _channels.Add(Channel(ChannelType.TelegramGroup, "-100"));

        await Outbox().EndedAsync(restored: true, CancellationToken.None);

        _webhook.Received.Should().HaveCount(2);
        _webhook.Received[1].Body.GetProperty("Kind").GetString().Should().Be("relay_restored");
        _webhook.Received[1].Body.GetProperty("Since").GetDateTime().Should().Be(Since.UtcDateTime);
        _webhook.Received[1].Body.TryGetProperty("Cause", out _).Should().BeFalse();
        _bot.Received.Should().ContainSingle("the email never got the first message, and it is not sent late");
        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(ChatSendFailure.Unknown, true)]
    [InlineData(ChatSendFailure.Refused, false)]
    [InlineData(ChatSendFailure.NotSent, false)]
    public async Task The_end_of_an_outage_tells_a_chat_whose_first_message_may_have_arrived(ChatSendFailure failure, bool told)
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        await StopAsync();
        await Outbox().MarkFailedAsync((await RowsAsync()).Single().Id, "no answer", failure, CancellationToken.None);
        _bot.Received.Clear();

        await Outbox().EndedAsync(restored: true, CancellationToken.None);

        _bot.Received.Select(r => r.Body.GetProperty("kind").GetString())
            .Should().Equal(told ? ["relay_restored"] : Array.Empty<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_end_of_an_outage_tells_a_chat_whose_first_message_was_never_reported(bool givenUp)
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        await StopAsync();
        _bot.Received.Clear();
        if (givenUp)
        {
            _time.Advance(ChatBotProvider.ReportBound + TimeSpan.FromSeconds(1));
            await Outbox().SendDueAsync(CancellationToken.None);
            (await RowsAsync()).Single().Status.Should().Be("failed");
        }

        await Outbox().EndedAsync(restored: true, CancellationToken.None);

        _bot.Received.Should().ContainSingle().Which.Body.GetProperty("kind").GetString().Should().Be("relay_restored");
    }

    [Fact]
    public async Task The_same_outage_queued_again_sends_nothing_more()
    {
        await StopAsync();

        await StopAsync();

        _webhook.Received.Should().ContainSingle();
        (await RowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task The_end_handled_twice_keeps_a_message_that_is_still_owed()
    {
        await StopAsync();
        _webhook.Status = HttpStatusCode.InternalServerError;
        await Outbox().EndedAsync(restored: true, CancellationToken.None);
        _webhook.Status = HttpStatusCode.OK;

        await Outbox().EndedAsync(restored: true, CancellationToken.None);
        await StopAsync();
        _time.Advance(TimeSpan.FromSeconds(30));
        await Outbox().SendDueAsync(CancellationToken.None);

        _webhook.Received.Select(r => r.Body.GetProperty("Kind").GetString())
            .Should().Equal("relay_stopped", "relay_restored", "relay_restored");
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task What_an_earlier_outage_left_is_not_sent_in_the_next()
    {
        await StopAsync();
        _webhook.Status = HttpStatusCode.InternalServerError;
        await Outbox().EndedAsync(restored: true, CancellationToken.None);
        _webhook.Status = HttpStatusCode.OK;
        _webhook.Received.Clear();

        await StopAgainAsync();
        _time.Advance(TimeSpan.FromMinutes(1));
        await Outbox().SendDueAsync(CancellationToken.None);

        _webhook.Received.Should().ContainSingle().Which.Body.GetProperty("Kind").GetString().Should().Be("relay_stopped");
    }

    [Fact]
    public async Task An_outage_whose_end_was_never_handled_adds_no_message_to_the_end_of_the_next()
    {
        await StopAsync();
        await StopAgainAsync();
        _webhook.Received.Clear();

        await Outbox().EndedAsync(restored: true, CancellationToken.None);

        _webhook.Received.Should().ContainSingle().Which.Body.GetProperty("Since").GetDateTime()
            .Should().Be(Since.AddHours(2).UtcDateTime);
    }

    [Fact]
    public async Task The_owners_are_told_by_the_sweep_when_it_failed_the_first_time()
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        await StopAsync();
        var row = (await RowsAsync()).Single();
        var tell = _notifications.SetupSequence(n => n.CreateNotificationUnlessActiveAsync(
            It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<Dictionary<string, object>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()));
        tell.ThrowsAsync(new TimeoutException());
        tell.ReturnsAsync(true);

        await Outbox().MarkFailedAsync(row.Id, "refused", ChatSendFailure.Refused, CancellationToken.None);
        await Outbox().SendDueAsync(CancellationToken.None);
        await Outbox().SendDueAsync(CancellationToken.None);

        VerifyOwnerTold("resend_email", Email, Times.Exactly(2));
        (await RowsAsync()).Single().Status.Should().Be("failed");
    }

    [Fact]
    public async Task A_disconnect_ends_the_outage_with_no_message()
    {
        await StopAsync();

        await Outbox().EndedAsync(restored: false, CancellationToken.None);

        _webhook.Received.Should().ContainSingle();
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_webhook_that_does_not_take_it_is_tried_a_few_more_times_and_then_the_owners_are_told()
    {
        _webhook.Status = HttpStatusCode.InternalServerError;
        await StopAsync();

        foreach (var wait in new[] { 30, 60, 120 })
        {
            VerifyNobodyTold();
            _time.Advance(TimeSpan.FromSeconds(wait - 1));
            var before = _webhook.Received.Count;
            await Outbox().SendDueAsync(CancellationToken.None);
            _webhook.Received.Should().HaveCount(before);
            _time.Advance(TimeSpan.FromSeconds(1));
            await Outbox().SendDueAsync(CancellationToken.None);
            _webhook.Received.Should().HaveCount(before + 1);
        }

        _time.Advance(TimeSpan.FromHours(1));
        await Outbox().SendDueAsync(CancellationToken.None);
        _webhook.Received.Should().HaveCount(RelayNoticeOutbox.MaxAttempts);
        _webhook.Received.Select(r => r.Body.GetProperty("Id").GetGuid()).Distinct().Should().ContainSingle();
        VerifyOwnerTold("webhook", new Uri(WebhookTestHarness.Url).Host, Times.Once());
    }

    [Theory]
    [InlineData(ChatSendFailure.Refused, false)]
    [InlineData(ChatSendFailure.Unknown, false)]
    [InlineData(ChatSendFailure.NotSent, true)]
    public async Task A_chat_is_tried_again_only_when_the_message_did_not_arrive(ChatSendFailure failure, bool again)
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        await StopAsync();
        var row = (await RowsAsync()).Single();

        (await Outbox().MarkFailedAsync(row.Id, "the platform said no", failure, CancellationToken.None)).Should().BeTrue();
        _time.Advance(TimeSpan.FromSeconds(30));
        await Outbox().SendDueAsync(CancellationToken.None);

        _bot.Received.Should().HaveCount(again ? 2 : 1);
        VerifyOwnerTold("resend_email", Email, again ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task A_message_the_bot_never_reports_is_given_up_and_the_owners_are_told()
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        await StopAsync();

        _time.Advance(ChatBotProvider.ReportBound);
        await Outbox().SendDueAsync(CancellationToken.None);
        VerifyNobodyTold();

        _time.Advance(TimeSpan.FromSeconds(1));
        await Outbox().SendDueAsync(CancellationToken.None);
        VerifyOwnerTold("resend_email", Email, Times.Once());
        _bot.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task A_message_that_arrives_takes_back_the_notice_of_its_channel()
    {
        _channels = [Channel(ChannelType.ResendEmail, Email)];
        string? raised = null;
        _notifications
            .Setup(n => n.CreateNotificationUnlessActiveAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<NotificationCategory?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, InAppNotificationType _, string _, string source, NotificationCategory? _, string? _, string? _,
                Dictionary<string, object>? _, DateTime? _, CancellationToken _) => raised = source)
            .ReturnsAsync(true);
        await StopAsync();
        var row = (await RowsAsync()).Single();
        await Outbox().MarkFailedAsync(row.Id, "no answer", ChatSendFailure.Unknown, CancellationToken.None);

        (await Outbox().MarkDeliveredAsync(row.Id, CancellationToken.None)).Should().BeTrue();

        raised.Should().NotBeNull();
        _notifications.Verify(n => n.ArchiveBySourceAsync(
            Owner.ToString(), InAppNotificationType.SystemFallbackFailed, raised!, NotificationArchiveReason.ConditionMet,
            It.IsAny<CancellationToken>()), Times.Once);
        (await RowsAsync()).Single().Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_fallback_that_was_removed_is_not_tried_again()
    {
        _webhook.Status = HttpStatusCode.InternalServerError;
        await StopAsync();
        _channels = [];

        _time.Advance(TimeSpan.FromSeconds(30));
        await Outbox().SendDueAsync(CancellationToken.None);

        _webhook.Received.Should().ContainSingle();
        (await RowsAsync()).Should().BeEmpty();
        VerifyNobodyTold();
    }

    [Fact]
    public async Task A_report_of_something_else_is_not_taken()
    {
        (await Outbox().MarkDeliveredAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();
        (await Outbox().MarkFailedAsync(Guid.NewGuid(), "x", ChatSendFailure.Refused, CancellationToken.None)).Should().BeFalse();
    }
}
