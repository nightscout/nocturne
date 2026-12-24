using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Tests.Services.Alerts.Webhooks;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The fallback of an urgent low goes to a webhook and then to the owner in the app. Each is claimed
/// directly before its send, so the sweep sends what a process that stopped had not reached, and nothing
/// twice. On PostgreSQL under the runtime role, since the claim rests on a lock.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AlertFallbackHandOverPostgresTests(AlertFallbackHandOverPostgresTests.Database database)
    : IClassFixture<AlertFallbackHandOverPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("fallback_hand_over");

    /// <summary>A webhook target that runs <see cref="During"/> while the call to it waits, then answers.</summary>
    private sealed class SlowTarget : HttpMessageHandler
    {
        public Func<Task>? During { get; set; }

        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (During is { } during)
                await during();
            ct.ThrowIfCancellationRequested();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private readonly SlowTarget _webhook = new();
    private readonly Mock<IInAppNotificationService> _inApp = new();
    private readonly Guid _tenant = Guid.CreateVersion7();
    private readonly Guid _owner = Guid.CreateVersion7();

    private readonly FailingClaims _failing = new();

    /// <summary>Fails the claim of the rows of <see cref="Type"/>.</summary>
    private sealed class FailingClaims : SaveChangesInterceptor
    {
        public ChannelType? Type { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<AlertDeliveryEntity>()
                .Any(e => e.State == EntityState.Modified && e.Entity.ChannelType == Type)
                ? throw new InvalidOperationException("The claim failed")
                : ValueTask.FromResult(result);
    }

    private NocturneDbContext Context() => TestContexts.Context(database.AppConnectionString, _tenant, [_failing]);

    /// <summary>The service as one process runs it.</summary>
    private AlertDeliveryService Process(ITenantMembershipRepository? members = null)
    {
        var contexts = new SuppliedContextFactory(Context);
        var fallback = new Mock<IRelayFallbackChannels>();
        fallback.Setup(f => f.ChannelsAsync(_tenant, It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new AlertRuleChannelSnapshot(Guid.Empty, Guid.Empty, ChannelType.Webhook, WebhookTestHarness.Url, null, 0),
            new AlertRuleChannelSnapshot(Guid.Empty, Guid.Empty, ChannelType.InApp, _owner.ToString(), null, 1),
        ]);
        return DeliveryServices.Build(
            contexts,
            SettableTenantAccessor.Resolved(_tenant),
            providers: new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddSingleton(_inApp.Object)
                .AddSingleton<InAppProvider>()
                .AddSingleton(new WebhookProvider(
                    WebhookTestHarness.Sender(_webhook), WebhookTestHarness.Encryption(), NullLogger<WebhookProvider>.Instance))
                .BuildServiceProvider(),
            members: members,
            relay: TestRelayGate.Carrying(ChannelType.DiscordChannel),
            fallback: fallback.Object);
    }

    private async Task<Guid> SeedRelaySendAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"hand-over-{_tenant:N}", "hand-over-test");
        }

        var (rule, excursion, instance) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var send = Guid.CreateVersion7();
        await using var db = Context();
        db.Subjects.Add(new SubjectEntity { Id = _owner, Name = "Owner" });
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            SubjectId = _owner,
            DirectPermissions = ["*"],
        });
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = rule,
            TenantId = _tenant,
            Name = "Urgent low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":55}""",
            Severity = AlertRuleSeverity.Critical,
            IsEnabled = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = excursion,
            TenantId = _tenant,
            AlertRuleId = rule,
            StartedAt = DateTime.UtcNow.AddMinutes(-3),
        });
        db.AlertInstances.Add(new AlertInstanceEntity
        {
            Id = instance,
            TenantId = _tenant,
            AlertExcursionId = excursion,
            TriggeredAt = DateTime.UtcNow.AddMinutes(-3),
        });
        db.AlertDeliveries.Add(new AlertDeliveryEntity
        {
            Id = send,
            TenantId = _tenant,
            AlertInstanceId = instance,
            ChannelType = ChannelType.DiscordChannel,
            Destination = "1234567890",
            Payload = System.Text.Json.JsonSerializer.Serialize(new AlertPayload
            {
                AlertType = AlertConditionType.Threshold,
                RuleName = "Urgent low",
                Severity = AlertRuleSeverity.Critical,
                TenantId = _tenant,
                GlucoseValue = 52,
                Trend = null,
                TrendRate = null,
                ReadingTimestamp = DateTime.UtcNow,
                SubjectName = "Synthetic",
                ExcursionId = excursion,
                InstanceId = instance,
                ActiveExcursionCount = 1,
            }),
            Status = "pending",
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            ViaRelay = true,
        });
        await db.SaveChangesAsync();
        return send;
    }

    private async Task<AlertDeliveryEntity> FallbackAsync(ChannelType type)
    {
        await using var db = Context();
        return await db.AlertDeliveries.AsNoTracking()
            .SingleAsync(d => d.FallbackForDeliveryId != null && d.ChannelType == type);
    }

    /// <summary>Sends what the alert sweep finds unsent once the wait for it has passed.</summary>
    private async Task SweepAsync()
    {
        var unsent = await new AlertRepository(new SuppliedContextFactory(Context))
            .GetUnsentFallbacksAsync(DateTime.UtcNow.AddMinutes(1), DateTime.UtcNow.AddHours(-1), CancellationToken.None);
        foreach (var delivery in unsent)
            await Process().DispatchFallbackAsync(delivery, CancellationToken.None);
    }

    private int OwnerTold => _inApp.Invocations.Count(i => i.Method.Name == nameof(IInAppNotificationService.CreateNotificationAsync));

    [Fact]
    public async Task A_fallback_the_stopped_process_had_not_reached_is_sent_by_the_sweep_once()
    {
        var send = await SeedRelaySendAsync();
        using var stop = new CancellationTokenSource();
        _webhook.During = stop.CancelAsync;

        await Process().Invoking(p => p.FallBackAsync(send, "no_status", onlyWhilePending: true, stop.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        OwnerTold.Should().Be(0);
        (await FallbackAsync(ChannelType.InApp)).Should().Match<AlertDeliveryEntity>(d => d.Status == "pending" && d.DispatchedAt == null);
        (await FallbackAsync(ChannelType.Webhook)).DispatchedAt.Should().NotBeNull("the webhook was already called");

        _webhook.During = null;
        await SweepAsync();
        await SweepAsync();

        OwnerTold.Should().Be(1);
        (await FallbackAsync(ChannelType.InApp)).Status.Should().Be("delivered");
        _webhook.Requests.Should().Be(1, "it cannot be known that the webhook did not arrive, so it is not called again");
    }

    [Fact]
    public async Task A_fallback_the_sweep_sent_while_the_one_before_it_was_slow_is_not_sent_again()
    {
        var send = await SeedRelaySendAsync();
        _webhook.During = SweepAsync;

        await Process().FallBackAsync(send, "no_status", onlyWhilePending: true, CancellationToken.None);

        OwnerTold.Should().Be(1);
        _webhook.Requests.Should().Be(1);
        (await FallbackAsync(ChannelType.InApp)).Status.Should().Be("delivered");
        (await FallbackAsync(ChannelType.Webhook)).Status.Should().Be("delivered");
    }

    [Fact]
    public async Task A_fallback_whose_alert_ended_while_the_one_before_it_was_slow_is_not_sent()
    {
        var send = await SeedRelaySendAsync();
        _webhook.During = async () =>
        {
            await using var db = Context();
            var instance = await db.AlertInstances.Select(i => i.Id).SingleAsync();
            await new AlertRepository(new SuppliedContextFactory(Context))
                .ExpirePendingDeliveriesAsync([instance], CancellationToken.None);
        };

        await Process().FallBackAsync(send, "no_status", onlyWhilePending: true, CancellationToken.None);

        OwnerTold.Should().Be(0);
        (await FallbackAsync(ChannelType.InApp)).Status.Should().Be("expired");
    }

    [Fact]
    public async Task A_sweep_that_stops_before_it_sends_a_fallback_leaves_it_for_the_next_one()
    {
        var send = await SeedRelaySendAsync();
        using var stop = new CancellationTokenSource();
        _webhook.During = stop.CancelAsync;
        await Process().Invoking(p => p.FallBackAsync(send, "no_status", onlyWhilePending: true, stop.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        var stopped = new Mock<ITenantMembershipRepository>();
        stopped.Setup(m => m.ListLivePeopleAsync(_tenant, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(stop.Token));
        var unsent = (await FallbackAsync(ChannelType.InApp)).Id;

        // The stop reaches the sweep in its last read before the send.
        await Process(stopped.Object).Invoking(p => p.DispatchFallbackAsync(unsent, CancellationToken.None))
            .Should().ThrowAsync<OperationCanceledException>();
        OwnerTold.Should().Be(0);
        await SweepAsync();

        OwnerTold.Should().Be(1);
    }

    [Fact]
    public async Task A_fallback_that_cannot_be_claimed_does_not_hold_back_the_next_one()
    {
        var send = await SeedRelaySendAsync();
        _failing.Type = ChannelType.Webhook;

        await Process().FallBackAsync(send, "no_status", onlyWhilePending: true, CancellationToken.None);

        OwnerTold.Should().Be(1);
        _webhook.Requests.Should().Be(0);
        _failing.Type = null;
        await SweepAsync();
        _webhook.Requests.Should().Be(1);
        OwnerTold.Should().Be(1);
    }

    [Fact]
    public async Task Processes_that_reach_a_fallback_together_send_it_once()
    {
        var send = await SeedRelaySendAsync();
        using var stop = new CancellationTokenSource();
        _webhook.During = stop.CancelAsync;
        await Process().Invoking(p => p.FallBackAsync(send, "no_status", onlyWhilePending: true, stop.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        var unsent = (await FallbackAsync(ChannelType.InApp)).Id;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => Process().DispatchFallbackAsync(unsent, CancellationToken.None))));

        OwnerTold.Should().Be(1);
    }
}
