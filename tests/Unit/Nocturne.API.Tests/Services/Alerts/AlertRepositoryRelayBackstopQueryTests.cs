using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The rows the alert sweep's fallback backstop acts on: chat sends that still owe a
/// fallback, and fallbacks never handed to their channel.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRepositoryRelayBackstopQueryTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Since = Now.AddHours(-1);
    private static readonly RuleScope Scope = new(
        RuleScopeClass.Undirected, AlertConditionType.GlucoseChange, """{"schema_version":2,"operator":"<=","value":-30,"window_minutes":15}""");

    private readonly IDbContextFactory<NocturneDbContext> _factory =
        TestDbContextFactory.ForInMemoryDatabase($"relay_backstop_queries_{Guid.NewGuid()}", Tenant);

    private AlertRepository Repository() => new(_factory.AsNocturneFactory());

    private async Task<Guid> SeedAlertAsync(bool resolved = false, bool acknowledged = false)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var rule = new AlertRuleEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            Name = "Urgent low",
            Severity = AlertRuleSeverity.Critical,
            ScopeClass = Scope.ScopeClass,
            ConditionType = Scope.ConditionType,
            ConditionParams = Scope.ConditionParams
        };
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertRuleId = rule.Id,
            StartedAt = Now.AddMinutes(-30),
            AcknowledgedAt = acknowledged ? Now.AddMinutes(-1) : null,
        };
        var instance = new AlertInstanceEntity
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            AlertExcursionId = excursion.Id,
            TriggeredAt = excursion.StartedAt,
            ResolvedAt = resolved ? Now.AddMinutes(-1) : null,
        };
        db.AlertRules.Add(rule);
        db.AlertExcursions.Add(excursion);
        db.AlertInstances.Add(instance);
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private async Task<AlertDeliveryEntity> AddDeliveryAsync(Guid instance, Action<AlertDeliveryEntity> shape)
    {
        var row = new AlertDeliveryEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            AlertInstanceId = instance,
            ChannelType = ChannelType.DiscordChannel,
            Destination = "1234567890",
            Status = "pending",
            CreatedAt = Now.AddMinutes(-10),
        };
        shape(row);
        await using var db = await _factory.CreateDbContextAsync();
        db.AlertDeliveries.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static void FailedRelaySend(AlertDeliveryEntity d)
    {
        d.ViaRelay = true;
        d.Status = "failed";
        d.FallbackReason = "send_failed";
    }

    private Task<IReadOnlyList<SendOwingFallback>> OwingAsync() =>
        Repository().GetSendsOwingFallbackAsync(ChatBotProvider.SupportedChannelTypes, Now.AddSeconds(-60), Since, CancellationToken.None);

    [Fact]
    public async Task A_failed_relay_send_owing_a_fallback_is_found()
    {
        var send = await AddDeliveryAsync(await SeedAlertAsync(), FailedRelaySend);

        (await OwingAsync()).Select(o => o.DeliveryId).Should().Equal(send.Id);
    }

    [Fact]
    public async Task A_relay_send_pending_past_the_bound_is_found_and_one_within_it_is_not()
    {
        var instance = await SeedAlertAsync();
        var late = await AddDeliveryAsync(instance, d => d.ViaRelay = true);
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            d.ViaRelay = true;
            d.CreatedAt = Now.AddSeconds(-30);
        });

        (await OwingAsync()).Should().ContainSingle().Which.Should().Match<SendOwingFallback>(o => o.DeliveryId == late.Id && o.Pending && o.Rule == Scope);
    }

    [Fact]
    public async Task The_scope_of_an_alerts_rule_is_read_with_the_body_it_came_from()
    {
        var rules = new AlertRuleRepository(_factory.AsNocturneFactory(), TimeProvider.System);

        (await rules.GetScopeOfInstanceAsync(await SeedAlertAsync(), CancellationToken.None)).Should().Be(Scope);
        (await rules.GetScopeOfInstanceAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_failed_relay_send_that_owes_nothing_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            d.ViaRelay = true;
            d.Status = "failed";
            d.LastError = "refused";
        });

        (await OwingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_of_a_resolved_alert_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(resolved: true), FailedRelaySend);

        (await OwingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_of_an_acknowledged_alert_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(acknowledged: true), FailedRelaySend);

        (await OwingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_whose_alert_fell_back_after_it_is_not_found()
    {
        var instance = await SeedAlertAsync();
        var send = await AddDeliveryAsync(instance, FailedRelaySend);
        await AddDeliveryAsync(instance, d =>
        {
            d.ChannelType = ChannelType.InApp;
            d.FallbackForDeliveryId = send.Id;
            d.CreatedAt = send.CreatedAt.AddSeconds(1);
        });

        (await OwingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_is_found_though_another_alert_fell_back_after_it()
    {
        var send = await AddDeliveryAsync(await SeedAlertAsync(), FailedRelaySend);
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            d.ChannelType = ChannelType.InApp;
            d.FallbackForDeliveryId = Guid.CreateVersion7();
            d.CreatedAt = send.CreatedAt.AddMinutes(1);
        });

        (await OwingAsync()).Select(o => o.DeliveryId).Should().Equal(send.Id);
    }

    [Fact]
    public async Task A_send_whose_alert_fell_back_only_before_it_is_found()
    {
        var instance = await SeedAlertAsync();
        var send = await AddDeliveryAsync(instance, FailedRelaySend);
        await AddDeliveryAsync(instance, d =>
        {
            d.ChannelType = ChannelType.InApp;
            d.FallbackForDeliveryId = Guid.CreateVersion7();
            d.CreatedAt = send.CreatedAt.AddMinutes(-5);
        });

        (await OwingAsync()).Select(o => o.DeliveryId).Should().Equal(send.Id);
    }

    [Fact]
    public async Task A_failed_send_of_the_servers_own_bot_is_found()
    {
        var send = await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            FailedRelaySend(d);
            d.ViaRelay = false;
        });

        (await OwingAsync()).Select(o => o.DeliveryId).Should().Equal(send.Id);
    }

    [Fact]
    public async Task A_test_send_or_a_send_of_another_channel_type_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            FailedRelaySend(d);
            d.IsTest = true;
        });
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            FailedRelaySend(d);
            d.ChannelType = ChannelType.Webhook;
        });

        (await OwingAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_older_than_the_window_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), d =>
        {
            FailedRelaySend(d);
            d.CreatedAt = Since.AddMinutes(-1);
        });

        (await OwingAsync()).Should().BeEmpty();
    }

    private Task<IReadOnlyList<Guid>> UnsentAsync() =>
        Repository().GetUnsentFallbacksAsync(Now.AddSeconds(-60), Since, CancellationToken.None);

    private static Action<AlertDeliveryEntity> Fallback(Action<AlertDeliveryEntity>? more = null) => d =>
    {
        d.ChannelType = ChannelType.TelegramGroup;
        d.Destination = "-100123";
        d.FallbackForDeliveryId = Guid.CreateVersion7();
        d.FallbackReason = "send_failed";
        more?.Invoke(d);
    };

    [Fact]
    public async Task A_fallback_never_handed_over_is_found()
    {
        var fallback = await AddDeliveryAsync(await SeedAlertAsync(), Fallback());

        (await UnsentAsync()).Should().Equal(fallback.Id);
    }

    [Fact]
    public async Task A_fallback_handed_to_a_bot_that_has_not_reported_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), Fallback(d => d.DispatchedAt = d.CreatedAt));

        (await UnsentAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("failed")]
    public async Task A_fallback_no_longer_pending_is_not_found(string status)
    {
        await AddDeliveryAsync(await SeedAlertAsync(), Fallback(d => d.Status = status));

        (await UnsentAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_fallback_within_the_wait_or_older_than_the_window_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), Fallback(d => d.CreatedAt = Now.AddSeconds(-30)));
        await AddDeliveryAsync(await SeedAlertAsync(), Fallback(d => d.CreatedAt = Since.AddMinutes(-1)));

        (await UnsentAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_send_that_is_not_a_fallback_is_not_found()
    {
        await AddDeliveryAsync(await SeedAlertAsync(), _ => { });

        (await UnsentAsync()).Should().BeEmpty();
    }
}
