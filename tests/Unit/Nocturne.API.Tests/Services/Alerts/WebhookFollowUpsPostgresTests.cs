using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// What a webhook hears of an alert after the alert itself, through the real close and the real
/// acknowledgement. On PostgreSQL under the runtime role, since telling a channel once rests on an
/// advisory lock and a conditional update.
/// </summary>
[Trait("Category", "Integration")]
public sealed class WebhookFollowUpsPostgresTests(WebhookFollowUpsPostgresTests.Database database)
    : IClassFixture<WebhookFollowUpsPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("webhook_follow_ups");

    private const string Secret = "not-a-real-secret";
    private static readonly DateTime Started = AtMicroseconds(DateTime.UtcNow.AddMinutes(-30));
    private static readonly DateTime Ended = Started.AddMinutes(20);

    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Receiver _receiver = new();
    private readonly ISecretEncryptionService _encryption = WebhookTestHarness.Encryption();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<WebhookFollowUps> _followUps = [];
    private bool _isDemo;

    [Fact]
    public async Task A_webhook_that_asks_for_it_is_told_once_when_the_alert_it_got_ends()
    {
        var alert = await AlertAsync(Asking());

        await CloseAsync(alert, ExcursionCloseReason.Hysteresis);

        var told = await ToldAsync();
        told.Should().ContainSingle();
        var message = told[0].Body;
        message.GetProperty("Kind").GetString().Should().Be("resolved");
        message.GetProperty("Reason").GetString().Should().Be("hysteresis");
        message.GetProperty("ResolvedAt").GetDateTime().Should().Be(Ended);
        message.GetProperty("ReadingTimestamp").GetDateTime().Should().Be(Ended);
        message.GetProperty("ExcursionId").GetGuid().Should().Be(alert.Excursion);
        message.GetProperty("InstanceId").GetGuid().Should().Be(alert.Instance);
        message.GetProperty("TenantId").GetGuid().Should().Be(_tenant);
        message.GetProperty("RuleName").GetString().Should().Be("Urgent low");
        message.GetProperty("Level").GetInt32().Should().Be(0);
        message.GetProperty("ActiveExcursionCount").GetInt32().Should().Be(0);
        foreach (var empty in new[] { "GlucoseValue", "Trend", "TrendRate" })
            message.GetProperty(empty).ValueKind.Should().Be(JsonValueKind.Null);
        foreach (var absent in new[] { "GlucoseText", "MetBy", "Cause", "OutsideSensorRange", "AcknowledgedAt", "AcknowledgedBy" })
            message.TryGetProperty(absent, out _).Should().BeFalse($"{absent} says nothing of an end");
    }

    [Fact]
    public async Task A_webhook_nobody_turned_it_on_for_hears_neither_an_end_nor_an_acknowledgement()
    {
        var alert = await AlertAsync(Asking() with { SendsFollowUps = false });

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_demo_site_tells_no_webhook()
    {
        _isDemo = true;
        var alert = await AlertAsync(Asking());

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Only_the_channels_that_got_the_alert_are_told()
    {
        var got = Asking("got");
        AlertRuleChannelSnapshot failed = Asking("failed"), higher = Asking("higher"), fallback = Asking("fallback");
        var alert = await AlertAsync([got, failed, higher, fallback], delivered: [got]);
        await DeliverAsync(alert, failed, "failed");
        await DeliverAsync(alert, fallback, "delivered", fallbackFor: Guid.CreateVersion7());

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Select(t => (t.Url, t.Kind)).Should()
            .BeEquivalentTo([(got.Destination, "acknowledged"), (got.Destination, "resolved")]);
    }

    [Fact]
    public async Task An_alert_sent_many_times_ends_once_however_often_its_close_runs()
    {
        var channel = Asking();
        var alert = await AlertAsync(channel);
        await DeliverAsync(alert, channel);

        await CloseAsync(alert, ExcursionCloseReason.AutoResolve);
        await CloseAsync(alert, reason: null);
        (await Handler().CloseAgainIfEndedAsync(alert.Excursion, _tenant, CancellationToken.None)).Should().BeTrue();

        (await ToldAsync()).Select(t => t.Kind).Should().Equal("resolved");
    }

    [Fact]
    public async Task Of_closes_that_run_at_once_one_tells_the_channel()
    {
        var alert = await AlertAsync(Asking());
        await EndAsync(alert);

        // Both stand between their read and their mark, unless one waits for the other before it reads.
        await using var holder = new NpgsqlConnection(database.MigratorConnectionString);
        await holder.OpenAsync();
        await holder.PinTenantAsync(_tenant);
        await using var hold = await holder.BeginTransactionAsync();
        (await holder.ExecuteAsync("UPDATE alert_deliveries SET retry_count = 0")).Should().Be(1);
        var closes = Task.WhenAll(FollowUps().ResolvedAsync(alert.Excursion), FollowUps().ResolvedAsync(alert.Excursion));
        for (var waited = 0; waited < 100 && await holder.ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE NOT granted") < 2; waited++)
            await Task.Delay(100);
        await hold.CommitAsync();
        await closes;

        (await ToldAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_channel_whose_alert_landed_while_it_closed_is_told_by_the_close_that_runs_again_with_the_first_end_and_reason()
    {
        AlertRuleChannelSnapshot first = Asking("first"), late = Asking("late");
        var alert = await AlertAsync([first, late], delivered: [first]);
        await CloseAsync(alert, ExcursionCloseReason.AutoResolve);
        await DeliverAsync(alert, first);
        await DeliverAsync(alert, late);

        await Handler().CloseAgainIfEndedAsync(alert.Excursion, _tenant, CancellationToken.None);

        var told = await ToldAsync();
        told.Select(t => t.Url).Should().BeEquivalentTo([first.Destination, late.Destination]);
        var again = told.Single(t => t.Url == late.Destination).Body;
        again.GetProperty("Reason").GetString().Should().Be("auto");
        again.GetProperty("ResolvedAt").GetDateTime().Should().Be(Ended);
    }

    [Fact]
    public async Task A_channel_saved_again_under_a_new_id_is_the_one_that_got_the_alert()
    {
        var channel = Asking();
        var alert = await AlertAsync(channel);
        await using (var db = Context())
        {
            db.AlertRuleChannels.Remove(await db.AlertRuleChannels.SingleAsync());
            await db.SaveChangesAsync();
            db.AlertRuleChannels.Add(Entity(channel with { Id = Guid.CreateVersion7() }));
            await db.SaveChangesAsync();
        }

        await CloseAsync(alert);

        (await ToldAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task A_channel_that_no_longer_sends_is_not_told()
    {
        var alert = await AlertAsync(Asking() with { StopsAt = DateTime.UtcNow.AddMinutes(-1) });

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_test_alert_and_a_notice_about_the_rule_are_followed_by_nothing(bool test)
    {
        var alert = await AlertAsync(Asking());
        await using (var db = Context())
        {
            var excursion = await db.AlertExcursions.Include(e => e.Instances).SingleAsync();
            if (test)
                excursion.Instances.Single().IsTest = true;
            else
                excursion.UnevaluableConditionVersion = "v1";
            await db.SaveChangesAsync();
        }

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_acknowledgement_for_everyone_is_told_once_and_the_end_after_it_too()
    {
        var alert = await AlertAsync(Asking());

        await AcknowledgeAsync(alert, "Kitchen clock");
        await AcknowledgeAsync(alert, "Somebody else");
        await CloseAsync(alert);

        var told = await ToldAsync();
        told.Select(t => t.Kind).Should().BeEquivalentTo(["acknowledged", "resolved"]);
        var message = told.Single(t => t.Kind == "acknowledged").Body;
        message.GetProperty("AcknowledgedBy").GetString().Should().Be("Kitchen clock");
        message.GetProperty("ReadingTimestamp").GetDateTime().Should().Be(message.GetProperty("AcknowledgedAt").GetDateTime());
        message.GetProperty("ExcursionId").GetGuid().Should().Be(alert.Excursion);
        message.TryGetProperty("ResolvedAt", out _).Should().BeFalse();
        message.TryGetProperty("Reason", out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_answer_given_before_a_gap_that_ended_the_first_one_tells_nothing_and_a_new_answer_does()
    {
        var alert = await AlertAsync(Asking());
        await AcknowledgeAsync(alert, "First");
        await using (var db = Context())
        {
            await db.AlertExcursions.ExecuteUpdateAsync(u => u.SetProperty(e => e.AcknowledgedAt, (DateTime?)null));
            await db.AlertExcursionEvents.ExecuteUpdateAsync(u => u.SetProperty(e => e.EndedAt, DateTime.UtcNow));
        }

        var late = await Acknowledgements().AcknowledgeExcursionAsync(
            _tenant, alert.Excursion, "Late", new AlertAcknowledgementAuthority(null, new HashSet<string> { Scope.AlertsReadWrite }),
            broadcast: true, CancellationToken.None, new AcknowledgementOrigin("test", Started.AddMinutes(5)));
        await AcknowledgeAsync(alert, "Second");

        late.Should().Be(AlertAcknowledgementOutcome.SentAgain);
        (await ToldAsync()).Select(t => t.Body.GetProperty("AcknowledgedBy").GetString()).Should().BeEquivalentTo(["First", "Second"]);
    }

    [Fact]
    public async Task Acknowledge_all_tells_of_each_alert()
    {
        var channel = Asking();
        var alert = await AlertAsync(channel);
        var other = await OpenAsync();
        await DeliverAsync(other, channel);

        await Acknowledgements().AcknowledgeAllAsync(_tenant, "Parent", CancellationToken.None);

        (await ToldAsync()).Select(t => (t.Kind, t.Body.GetProperty("ExcursionId").GetGuid())).Should()
            .BeEquivalentTo([("acknowledged", alert.Excursion), ("acknowledged", other.Excursion)]);
    }

    [Fact]
    public async Task The_automatic_acknowledgement_of_an_info_alert_and_a_mute_tell_nothing()
    {
        var alert = await AlertAsync(Asking());
        await Acknowledgements().AcknowledgeExcursionAsync(
            _tenant, alert.Excursion, "Caregiver",
            new AlertAcknowledgementAuthority(await SubjectAsync(), new HashSet<string>()), broadcast: true, CancellationToken.None);
        await Acknowledgements().AcknowledgeExcursionAsync(
            _tenant, alert.Excursion, ExcursionOpenedHandler.AutoAcknowledgedBy, AlertAcknowledgementAuthority.System,
            broadcast: false, CancellationToken.None);

        (await ToldAsync()).Should().BeEmpty();
        await using var db = Context();
        (await db.AlertExcursionMutes.CountAsync()).Should().Be(1);
        (await db.AlertExcursions.SingleAsync()).AcknowledgedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_snooze_tells_nothing()
    {
        var alert = await AlertAsync(Asking());
        var contexts = new SuppliedContextFactory(Context);
        var tenant = SettableTenantAccessor.Resolved(_tenant);
        var repository = new AlertRepository(contexts);
        var snoozes = new AlertSnoozeService(
            contexts, tenant, repository, StoredSupersession.Of(AlertSupersession.None), _broadcast.Object,
            Mock.Of<IEngineAlarmRelay>(),
            new AlertRenotifier(
                tenant, repository, Mock.Of<IAlertRuleRepository>(), Mock.Of<IAlertDeliveryService>(),
                Mock.Of<ISensorContextEnricher>(), Mock.Of<ICanonicalGlucoseService>(), TimeProvider.System,
                NullLogger<AlertRenotifier>.Instance),
            Handler(), Lifecycles.Engine(), TimeProvider.System, NullLogger<AlertSnoozeService>.Instance);

        var outcome = await snoozes.SnoozeAsync(alert.Instance, 15, CancellationToken.None);

        outcome.Result.Should().Be(SnoozeResult.Snoozed);
        (await ToldAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Do_not_disturb_holds_neither_message()
    {
        var alert = await AlertAsync(Asking());
        await using (var db = Context())
        {
            db.DndWindows.Add(new DndWindowEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = _tenant,
                StartedAt = DateTime.UtcNow.AddHours(-1),
                Scope = DndScope.All,
            });
            await db.SaveChangesAsync();
        }

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_messages_are_signed_as_the_alert_is()
    {
        var alert = await AlertAsync(Asking() with { Secret = _encryption.Encrypt(Secret) });

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);

        var told = await ToldAsync();
        told.Should().HaveCount(2);
        foreach (var message in told)
            message.Signature.Should().Be(WebhookSignature.Create(Secret, message.Raw, message.Timestamp));
    }

    [Fact]
    public async Task A_receiver_that_does_not_answer_holds_up_neither_the_acknowledgement_nor_the_close()
    {
        var alert = await AlertAsync(Asking());
        _receiver.Hold = new TaskCompletionSource();

        await AcknowledgeAsync(alert).WaitAsync(TimeSpan.FromSeconds(8));
        await CloseAsync(alert).WaitAsync(TimeSpan.FromSeconds(8));

        await AssertFinishedAsync(alert);
        _followUps.Should().Contain(f => !f.Sending.IsCompleted, "the receiver still has the message");
        _receiver.Hold.SetResult();
        await ToldAsync();
    }

    [Fact]
    public async Task A_receiver_that_refuses_and_a_read_that_fails_stop_neither_and_nothing_is_sent_again()
    {
        var alert = await AlertAsync(Asking());
        _receiver.Answer = HttpStatusCode.InternalServerError;

        await AcknowledgeAsync(alert);
        await CloseAsync(alert);
        await CloseAsync(alert);

        (await ToldAsync()).Should().HaveCount(2);
        await AssertFinishedAsync(alert);

        var noDatabase = new ServiceCollection().AddScoped<ITenantAccessor, SettableTenantAccessor>().BuildServiceProvider();
        var noScope = new ServiceCollection().BuildServiceProvider();
        await noScope.DisposeAsync();
        foreach (var broken in new[] { noDatabase, noScope })
        {
            var unread = new WebhookFollowUps(
                new ScopesOf(broken), SettableTenantAccessor.Resolved(_tenant), TimeProvider.System,
                NullLogger<WebhookFollowUps>.Instance);
            await FluentActions.Awaiting(() => unread.ResolvedAsync(alert.Excursion)).Should().NotThrowAsync();
        }
    }

    private async Task AssertFinishedAsync(Alert alert)
    {
        await using var db = Context();
        var row = await db.AlertExcursions.Include(e => e.Instances).SingleAsync(e => e.Id == alert.Excursion);
        row.AcknowledgedAt.Should().NotBeNull();
        row.Instances.Single().Status.Should().Be("resolved");
        _broadcast.Verify(b => b.BroadcastAlertResolvedAsync(It.IsAny<AlertResolvedEvent>()), Times.AtLeastOnce);
    }

    private sealed record Alert(Guid Excursion, Guid Instance);

    private readonly Guid _rule = Guid.CreateVersion7();

    private static DateTime AtMicroseconds(DateTime at) => at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant);

    private AlertRuleChannelSnapshot Asking(string name = "hook") =>
        new(Guid.CreateVersion7(), _rule, ChannelType.Webhook, $"{WebhookTestHarness.Url}/{name}", null, 0, SendsFollowUps: true);

    private AlertRuleChannelEntity Entity(AlertRuleChannelSnapshot c) => new()
    {
        Id = c.Id,
        TenantId = _tenant,
        AlertRuleId = _rule,
        ChannelType = c.ChannelType,
        Destination = c.Destination,
        Secret = c.Secret,
        StopsAt = c.StopsAt,
        SendsFollowUps = c.SendsFollowUps,
    };

    private Task<Alert> AlertAsync(AlertRuleChannelSnapshot channel) => AlertAsync([channel], [channel]);

    private async Task<Alert> AlertAsync(
        IReadOnlyList<AlertRuleChannelSnapshot> channels, IReadOnlyList<AlertRuleChannelSnapshot> delivered)
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"follow-{_tenant:N}", "follow-test");
        }
        await using (var db = Context())
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = _rule,
                TenantId = _tenant,
                Name = "Urgent low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
                Severity = AlertRuleSeverity.Critical,
                IsEnabled = true,
                CreatedAt = Started,
                UpdatedAt = Started,
            });
            db.AlertRuleChannels.AddRange(channels.Select(Entity));
            await db.SaveChangesAsync();
        }

        var alert = await OpenAsync();
        foreach (var channel in delivered)
            await DeliverAsync(alert, channel);
        return alert;
    }

    private async Task<Alert> OpenAsync()
    {
        var alert = new Alert(Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var db = Context();
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = alert.Excursion,
            TenantId = _tenant,
            AlertRuleId = _rule,
            StartedAt = Started,
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = alert.Instance,
            TenantId = _tenant,
            AlertExcursionId = alert.Excursion,
            TriggeredAt = Started,
        });
        await db.SaveChangesAsync();
        return alert;
    }

    private async Task DeliverAsync(
        Alert alert, AlertRuleChannelSnapshot channel, string status = "delivered", Guid? fallbackFor = null)
    {
        await using var db = Context();
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            AlertInstanceId = alert.Instance,
            AlertRuleChannelId = channel.Id,
            ChannelType = channel.ChannelType,
            Destination = channel.Destination,
            Status = status,
            CreatedAt = Started,
            FallbackForDeliveryId = fallbackFor,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SubjectAsync()
    {
        var id = Guid.CreateVersion7();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("INSERT INTO subjects (id, name) VALUES (@id, 'Caregiver')", ("id", id));
        return id;
    }

    private async Task EndAsync(Alert alert)
    {
        await using var db = Context();
        await db.AlertExcursions.Where(e => e.Id == alert.Excursion)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.EndedAt, Ended));
    }

    private async Task CloseAsync(Alert alert, ExcursionCloseReason? reason = ExcursionCloseReason.Hysteresis)
    {
        await EndAsync(alert);
        await Handler().HandleClosedAsync(
            new ExcursionTransition(ExcursionTransitionType.ExcursionClosed, alert.Excursion, reason), _tenant, CancellationToken.None);
    }

    private Task AcknowledgeAsync(Alert alert, string by = "Parent") => Acknowledgements().AcknowledgeExcursionAsync(
        _tenant, alert.Excursion, by, new AlertAcknowledgementAuthority(null, new HashSet<string> { Scope.AlertsReadWrite }),
        broadcast: true, CancellationToken.None);

    private ExcursionResolutionHandler Handler() => new(
        new AlertRepository(new SuppliedContextFactory(Context)), _broadcast.Object, Mock.Of<IInAppNotificationService>(),
        Mock.Of<IEngineAlarmRelay>(), TimeProvider.System, NullLogger<ExcursionResolutionHandler>.Instance, FollowUps());

    private AlertAcknowledgementService Acknowledgements() => new(
        new SuppliedContextFactory(Context), _broadcast.Object, Mock.Of<ITenantMemberService>(), Mock.Of<IEngineAlarmRelay>(),
        AlertReceipts.Over(new SuppliedContextFactory(Context)), Lifecycles.Engine(), NullLogger<AlertAcknowledgementService>.Instance, TimeProvider.System, followUps: FollowUps());

    private WebhookFollowUps FollowUps()
    {
        var contexts = new SuppliedContextFactory(Context);
        var services = new ServiceCollection()
            .AddScoped<ITenantAccessor, SettableTenantAccessor>()
            .AddSingleton<INocturneDbContextFactory>(contexts)
            .AddSingleton<IAlertRepository>(new AlertRepository(contexts))
            .AddSingleton(Mock.Of<ITenantMembershipRepository>())
            .AddSingleton<IRelayChannelGate>(TestRelayGate.Off)
            .AddSingleton(new WebhookProvider(
                WebhookTestHarness.Sender(_receiver), _encryption, NullLogger<WebhookProvider>.Instance))
            .BuildServiceProvider();
        var followUps = new WebhookFollowUps(
            services.GetRequiredService<IServiceScopeFactory>(), SettableTenantAccessor.Resolved(_tenant, isDemo: _isDemo), TimeProvider.System,
            NullLogger<WebhookFollowUps>.Instance);
        lock (_followUps)
            _followUps.Add(followUps);
        return followUps;
    }

    /// <summary>Everything the receiver got, once every send that was started has ended.</summary>
    private async Task<IReadOnlyList<Told>> ToldAsync()
    {
        await Task.WhenAll(_followUps.Select(f => f.Sending)).WaitAsync(TimeSpan.FromSeconds(30));
        return [.. _receiver.Got];
    }

    private sealed class ScopesOf(IServiceProvider provider) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => provider.CreateScope();
    }

    private sealed record Told(string Url, string Raw, string? Signature, long Timestamp)
    {
        public JsonElement Body { get; } = JsonDocument.Parse(Raw).RootElement;

        public string? Kind => Body.GetProperty("Kind").GetString();
    }

    private sealed class Receiver : HttpMessageHandler
    {
        public ConcurrentQueue<Told> Got { get; } = new();

        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        public TaskCompletionSource? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Content!.Headers;
            Got.Enqueue(new Told(
                request.RequestUri!.ToString(),
                await request.Content.ReadAsStringAsync(cancellationToken),
                headers.TryGetValues("X-Nocturne-Signature", out var signature) ? signature.Single() : null,
                headers.TryGetValues("X-Nocturne-Timestamp", out var at) ? long.Parse(at.Single()) : 0));
            if (Hold is { } hold)
                await hold.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(Answer);
        }
    }
}
