using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// An alert that the server's own bot could not send goes to the fallback channels at the first failure,
/// and is tried again on the same row until it is answered or ends.
/// </summary>
[Trait("Category", "Unit")]
public class AlertDeliveryServiceRetryTests
{
    private const string Chat = "-1001234567890";

    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Owner = Guid.CreateVersion7();

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"delivery_retry_{Guid.NewGuid()}", Tenant);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero));
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly BotRoute _bot = new();
    private readonly Guid _rule = Guid.NewGuid();
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Guid _excursion = Guid.NewGuid();
    private readonly AlertRuleChannelSnapshot _channel;

    public AlertDeliveryServiceRetryTests() =>
        _channel = new(Guid.NewGuid(), _rule, ChannelType.TelegramGroup, Chat, null, 0);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The web app's dispatch route: it answers with <see cref="Status"/>, or throws, and keeps what it was sent.</summary>
    private sealed class BotRoute : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.Accepted;
        public Exception? Throws { get; set; }
        public List<JsonElement> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement);
            return Throws is { } failure ? throw failure : new HttpResponseMessage(Status);
        }
    }

    private AlertDeliveryService Service(IRelayFallbackChannels? fallback = null)
    {
        var tenant = SettableTenantAccessor.Resolved(Tenant, "acme", "Acme");
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(ChatBotProvider.HttpClientName)).Returns(() => new HttpClient(_bot, disposeHandler: false));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WEB_URL"] = "http://nocturne-web:5173",
            ["INSTANCE_KEY"] = "test-instance-key",
        }).Build();
        var providers = new ServiceCollection()
            .AddSingleton(_inApp.Object)
            .AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>))
            .AddSingleton<InAppProvider>()
            .AddSingleton(new ChatBotProvider(clients.Object, configuration, tenant, NullLogger<ChatBotProvider>.Instance))
            .BuildServiceProvider();
        var contexts = _factory.AsNocturneFactory();
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync([Owner.ToString()]);

        return DeliveryServices.Build(
            contexts, tenant, providers, clock: _time, relay: _relay,
            fallback: fallback ?? new RelayFallbackChannels(new TenantAlertSettingsRepository(contexts, _time), owners.Object, WebhookTestHarness.Encryption(), _time));
    }

    private readonly TestRelayGate _relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);

    private AlertPayload Payload(AlertRuleSeverity severity) => new()
    {
        AlertType = AlertConditionType.Threshold,
        RuleName = "Urgent low",
        Severity = severity,
        TenantId = Tenant,
        GlucoseValue = 52,
        Trend = null,
        TrendRate = -1.5m,
        ReadingTimestamp = Now,
        SubjectName = "Synthetic",
        ExcursionId = _excursion,
        InstanceId = _instance,
        ActiveExcursionCount = 1,
    };

    private SensorContext Reading(decimal? mgdl) =>
        new() { LatestValue = mgdl, LatestTimestamp = mgdl is null ? Now.AddHours(-1) : Now, TrendRate = 0.5m, LastReadingAt = Now };

    /// <summary>An open alert of a rule with the one chat channel, sent once.</summary>
    private async Task<AlertDeliveryEntity> SentAsync(
        AlertRuleSeverity severity = AlertRuleSeverity.Critical, string fallbackChannels = "[]")
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = _rule,
                TenantId = Tenant,
                Name = "Urgent low",
                Severity = severity,
                IsEnabled = true,
                Channels =
                [
                    new AlertRuleChannelEntity
                    {
                        Id = _channel.Id, TenantId = Tenant, AlertRuleId = _rule, ChannelType = _channel.ChannelType, Destination = Chat,
                    },
                ],
            });
            db.AlertExcursions.Add(new AlertExcursionEntity { Id = _excursion, TenantId = Tenant, AlertRuleId = _rule, StartedAt = Now });
            db.AlertInstances.Add(new AlertInstanceEntity
            {
                Id = _instance,
                TenantId = Tenant,
                AlertExcursionId = _excursion,
                TriggeredAt = Now,
            });
            db.Subjects.Add(new SubjectEntity { Id = Owner, Name = "Owner" });
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.NewGuid(),
                TenantId = Tenant,
                SubjectId = Owner,
                DirectPermissions = ["*"],
            });
            db.TenantAlertSettings.Add(new TenantAlertSettingsEntity { TenantId = Tenant, FallbackChannels = fallbackChannels });
            await db.SaveChangesAsync();
        }
        await Service().DispatchAsync(_instance, [_channel], Payload(severity), CancellationToken.None);
        return await OwnRowAsync();
    }

    private async Task<List<AlertDeliveryEntity>> RowsAsync()
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.AlertDeliveries.AsNoTracking().OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToListAsync();
    }

    private async Task<AlertDeliveryEntity> OwnRowAsync() =>
        (await RowsAsync()).Single(d => d.FallbackForDeliveryId == null);

    private async Task EditAsync(Action<AlertInstanceEntity> edit)
    {
        await using var db = await _factory.CreateDbContextAsync();
        edit(await db.AlertInstances.Include(i => i.AlertExcursion).SingleAsync());
        await db.SaveChangesAsync();
    }

    private void VerifyOwnerTold(Times times) =>
        _inApp.Verify(n => n.CreateNotificationAsync(
            Owner.ToString(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
            It.IsAny<Nocturne.Core.Models.NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(),
            It.IsAny<ResolutionConditions?>(), It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task A_failure_that_can_pass_tells_the_owner_at_once_and_sends_the_same_row_again_with_the_newest_reading()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        (sent.Status, sent.RetryAt).Should().Be(("failed", Now + TimeSpan.FromSeconds(30)));
        VerifyOwnerTold(Times.Once());

        _bot.Status = HttpStatusCode.Accepted;
        _time.Advance(TimeSpan.FromSeconds(30));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        var row = await OwnRowAsync();
        (row.Id, row.Status, row.RetryAt, row.DispatchedAt).Should().Be((sent.Id, "pending", null, Now));
        _bot.Sent.Should().HaveCount(2);
        var payload = _bot.Sent[1].GetProperty("payload");
        payload.GetProperty("glucoseValue").GetDecimal().Should().Be(47);
        payload.GetProperty("trendRate").GetDecimal().Should().Be(0.5m);
        payload.GetProperty("readingTimestamp").GetDateTime().Should().Be(Now);
        VerifyOwnerTold(Times.Once());

        await Service().MarkDeliveredAsync(sent.Id, "m1", null, CancellationToken.None);
        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "delivered" && d.RetryAt == null);
    }

    [Fact]
    public async Task A_try_that_fails_again_waits_longer_and_falls_back_no_more()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        _time.Advance(TimeSpan.FromSeconds(30));

        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        var row = await OwnRowAsync();
        (row.Status, row.RetryCount, row.RetryAt).Should().Be(("failed", 2, Now + TimeSpan.FromMinutes(1)));
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_later_try_with_no_recent_reading_carries_no_glucose_rather_than_the_old_one()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        _time.Advance(TimeSpan.FromMinutes(20));

        await Service().RetryAsync(sent.Id, Reading(null), CancellationToken.None);

        var payload = _bot.Sent[1].GetProperty("payload");
        payload.GetProperty("glucoseValue").ValueKind.Should().Be(JsonValueKind.Null);
        payload.GetProperty("readingTimestamp").GetDateTime().Should().Be(Now);
    }

    [Fact]
    public async Task A_delivery_is_not_sent_again_before_its_time_or_twice_at_it()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        _bot.Status = HttpStatusCode.Accepted;

        _time.Advance(TimeSpan.FromSeconds(29));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);
        _bot.Sent.Should().HaveCount(1);

        _time.Advance(TimeSpan.FromSeconds(1));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);
        _bot.Sent.Should().HaveCount(2);
    }

    public static TheoryData<string, Action<AlertInstanceEntity>> Answers => new()
    {
        { "acknowledged", i => i.AlertExcursion!.AcknowledgedAt = DateTime.UnixEpoch },
        { "resolved", i => i.ResolvedAt = DateTime.UnixEpoch },
        { "snoozed", i => i.SnoozedUntil = DateTime.UnixEpoch.AddYears(200) },
        { "silenced", i => i.AlertExcursion!.SilencedAt = DateTime.UnixEpoch },
        { "held by Do Not Disturb", i => i.SuppressionReason = "dnd:all" },
        { "sent again", i => i.RenotifiedAt = DateTime.UnixEpoch.AddYears(200) },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task The_tries_end_once_the_alert_is_answered_over_or_sent_again(string because, Action<AlertInstanceEntity> edit)
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        await EditAsync(edit);
        _time.Advance(TimeSpan.FromMinutes(1));

        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        _bot.Sent.Should().HaveCount(1, because);
        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "failed" && d.RetryAt == null, because);
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task A_failure_reported_after_the_alert_was_answered_over_or_sent_again_does_not_fall_back(
        string because, Action<AlertInstanceEntity> edit)
    {
        var sent = await SentAsync();
        await EditAsync(edit);

        await Service().MarkFailedAsync(sent.Id, "The platform did not take it", ChatSendFailure.NotSent, CancellationToken.None);

        (await OwnRowAsync()).Status.Should().Be("failed", because);
        VerifyOwnerTold(Times.Never());
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task A_fallback_never_sent_expires_once_the_alert_is_answered_over_or_sent_again(
        string because, Action<AlertInstanceEntity> edit)
    {
        var sent = await SentAsync();
        var fallback = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.AlertDeliveries.Add(new AlertDeliveryEntity
            {
                Id = fallback,
                TenantId = Tenant,
                AlertInstanceId = _instance,
                ChannelType = ChannelType.InApp,
                Destination = Owner.ToString(),
                Payload = sent.Payload,
                CreatedAt = Now,
                FallbackForDeliveryId = sent.Id,
                FallbackReason = "send_failed",
            });
            await db.SaveChangesAsync();
        }
        await EditAsync(edit);

        await Service().DispatchFallbackAsync(fallback, CancellationToken.None);

        (await RowsAsync()).Single(d => d.Id == fallback).Status.Should().Be("expired", because);
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task A_notice_sent_after_Do_Not_Disturb_silenced_it_falls_back_and_is_sent_again()
    {
        var sent = await SentAsync();
        await EditAsync(i =>
        {
            i.SuppressionReason = "dnd:all";
            i.AlertExcursion!.UnevaluableConditionVersion = "open_state:pump";
        });

        await Service().MarkFailedAsync(sent.Id, "The platform did not take it", ChatSendFailure.NotSent, CancellationToken.None);
        VerifyOwnerTold(Times.Once());
        _time.Advance(TimeSpan.FromSeconds(30));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        _bot.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_info_alert_acknowledged_with_its_send_falls_back_and_is_sent_again()
    {
        var sent = await SentAsync(AlertRuleSeverity.Info);
        await EditAsync(i =>
        {
            i.AlertExcursion!.AcknowledgedAt = Now;
            i.AlertExcursion.AcknowledgedBy = AlertExcursion.AutoAcknowledgedBy;
        });

        await Service().MarkFailedAsync(sent.Id, "The platform did not take it", ChatSendFailure.NotSent, CancellationToken.None);
        VerifyOwnerTold(Times.Once());
        _time.Advance(TimeSpan.FromSeconds(30));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        _bot.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_tries_end_once_the_channel_is_removed_from_the_rule()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        var sent = await SentAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertRuleChannels.SingleAsync()).Destination = "-100999";
            (await db.AlertRuleChannels.SingleAsync()).Id.Should().Be(_channel.Id);
            db.AlertRuleChannels.Remove(await db.AlertRuleChannels.SingleAsync());
            await db.SaveChangesAsync();
        }
        _time.Advance(TimeSpan.FromMinutes(1));

        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        _bot.Sent.Should().HaveCount(1);
        (await OwnRowAsync()).RetryAt.Should().BeNull();
    }

    [Theory]
    [InlineData(ChatSendFailure.Refused, AlertRuleSeverity.Critical, false)]
    [InlineData(ChatSendFailure.Unknown, AlertRuleSeverity.Critical, true)]
    [InlineData(ChatSendFailure.Unknown, AlertRuleSeverity.Warning, false)]
    [InlineData(ChatSendFailure.NotSent, AlertRuleSeverity.Warning, true)]
    public async Task A_failure_the_bot_reports_falls_back_whether_or_not_it_is_tried_again(
        ChatSendFailure failure, AlertRuleSeverity severity, bool again)
    {
        var sent = await SentAsync(severity);

        await Service().MarkFailedAsync(sent.Id, "The platform did not take it", failure, CancellationToken.None);

        (await OwnRowAsync()).RetryAt.HasValue.Should().Be(again);
        VerifyOwnerTold(Times.Once());
    }

    [Fact]
    public async Task A_fallback_that_cannot_be_read_stops_no_send_and_stays_owed_for_the_sweep()
    {
        var sent = await SentAsync();
        var broken = new Mock<IRelayFallbackChannels>();
        broken.Setup(f => f.ChannelsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TimeoutException());

        await Service(broken.Object).MarkFailedAsync(sent.Id, "refused", ChatSendFailure.Refused, CancellationToken.None);

        var row = await OwnRowAsync();
        row.Status.Should().Be("failed");
        row.FallbackReason.Should().NotBeNull();
        VerifyOwnerTold(Times.Never());
    }

    [Fact]
    public async Task The_fallback_leaves_out_a_chat_the_alert_went_to_and_uses_a_relay_channel_that_delivers()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;

        await SentAsync(fallbackChannels: $$"""
            [{"channelType":"telegram_group","destination":"{{Chat}}"},
             {"channelType":"discord_channel","destination":"1234567890"}]
            """);

        (await RowsAsync()).Where(d => d.FallbackForDeliveryId != null).Select(d => (d.ChannelType, d.ViaRelay))
            .Should().BeEquivalentTo([(ChannelType.DiscordChannel, true), (ChannelType.InApp, false)]);
    }

    [Fact]
    public async Task A_chat_fallback_that_fails_is_tried_again_too_while_it_is_set()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        await SentAsync(fallbackChannels: """[{"channelType":"telegram_group","destination":"-100777"}]""");
        var fallback = (await RowsAsync()).Single(d => d.Destination == "-100777");
        fallback.RetryAt.Should().Be(Now + TimeSpan.FromSeconds(30));
        _bot.Status = HttpStatusCode.Accepted;
        _time.Advance(TimeSpan.FromSeconds(30));

        await Service().RetryAsync(fallback.Id, Reading(47), CancellationToken.None);

        (await RowsAsync()).Single(d => d.Id == fallback.Id).Status.Should().Be("pending");
        _bot.Sent.Last().GetProperty("destination").GetString().Should().Be("-100777");
    }

    [Fact]
    public async Task A_test_fire_that_fails_is_not_tried_again()
    {
        _bot.Status = HttpStatusCode.ServiceUnavailable;
        await Service().TestFireAsync(_rule, [_channel], Payload(AlertRuleSeverity.Critical), CancellationToken.None);

        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "failed" && d.RetryAt == null);
    }

    /// <summary>Two tries can each leave a message, whose reports land in any order.</summary>
    [Fact]
    public async Task A_failure_of_an_earlier_message_does_not_undo_a_delivery_by_a_later_one()
    {
        var sent = await SentAsync();
        await Service().MarkDeliveredAsync(sent.Id, "second", null, CancellationToken.None);

        await Service().MarkSentMessageFailedAsync(sent.Id, "first", "undeliverable", ChatSendFailure.Refused, CancellationToken.None);
        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "delivered" && d.PlatformMessageId == "second");

        await Service().MarkSentMessageFailedAsync(sent.Id, "second", "undeliverable", ChatSendFailure.Refused, CancellationToken.None);
        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "failed" && d.PlatformMessageId == "second");
    }

    [Fact]
    public async Task A_message_known_to_have_failed_settles_nothing_while_its_alert_is_sent_again()
    {
        var sent = await SentAsync();
        await Service().MarkSentMessageFailedAsync(sent.Id, "first", "rate limited", ChatSendFailure.NotSent, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30));
        await Service().RetryAsync(sent.Id, Reading(47), CancellationToken.None);

        await Service().MarkDeliveredAsync(sent.Id, "first", null, CancellationToken.None);
        await Service().MarkSentMessageFailedAsync(sent.Id, "first", "rate limited", ChatSendFailure.NotSent, CancellationToken.None);

        (await OwnRowAsync()).Should().Match<AlertDeliveryEntity>(d => d.Status == "pending" && d.RetryCount == 1);
    }

    [Fact]
    public async Task An_expired_delivery_stays_expired_when_its_message_fails()
    {
        var sent = await SentAsync();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.AlertDeliveries.SingleAsync()).Status = "expired";
            await db.SaveChangesAsync();
        }

        await Service().MarkSentMessageFailedAsync(sent.Id, "first", "undeliverable", ChatSendFailure.NotSent, CancellationToken.None);

        (await OwnRowAsync()).Status.Should().Be("expired");
    }

    public static TheoryData<Exception, ChatSendFailure> DispatchFailures => new()
    {
        { new InvalidOperationException("WEB_URL is not configured"), ChatSendFailure.Refused },
        { new HttpRequestException("400", null, HttpStatusCode.BadRequest), ChatSendFailure.Refused },
        { new HttpRequestException("401", null, HttpStatusCode.Unauthorized), ChatSendFailure.NotSent },
        { new HttpRequestException("500", null, HttpStatusCode.InternalServerError), ChatSendFailure.NotSent },
        { new HttpRequestException("502", null, HttpStatusCode.BadGateway), ChatSendFailure.Unknown },
        { new HttpRequestException("504", null, HttpStatusCode.GatewayTimeout), ChatSendFailure.Unknown },
        { new HttpRequestException(HttpRequestError.ConnectionError), ChatSendFailure.NotSent },
        { new HttpRequestException(HttpRequestError.ResponseEnded), ChatSendFailure.Unknown },
        { new TimeoutException(), ChatSendFailure.Unknown },
    };

    [Theory]
    [MemberData(nameof(DispatchFailures))]
    public void A_dispatch_failure_says_whether_the_bot_can_have_the_alert(Exception failure, ChatSendFailure expected)
    {
        ChatBotProvider.FailureOf(failure).Should().Be(expected);
    }
}
