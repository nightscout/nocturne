using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// A send through Nocturne Relay for an urgent or a low alert falls back
/// <see cref="RelayDeliveryWatch.Bound"/> after it was handed over unless it has a status by then,
/// in the tenant it was sent for.
/// </summary>
[Trait("Category", "Unit")]
public class RelayDeliveryWatchTests
{
    private static readonly TenantContext Tenant = new(Guid.CreateVersion7(), "site", "Site", true, false);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    private readonly Mock<IAlertDeliveryService> _deliveries = new();
    private readonly List<Guid> _tenantsSeen = [];
    private readonly TaskCompletionSource _fellBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestRelayGate _relay = TestRelayGate.Carrying(ChannelType.DiscordChannel);

    private RelayDeliveryWatch Watch(bool fallsBack = true)
    {
        _deliveries
            .Setup(d => d.FallBackAsync(It.IsAny<Guid>(), It.IsAny<string>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(fallsBack)
            .Callback(() => _fellBack.TrySetResult());
        var services = new ServiceCollection()
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor(onSet: t => _tenantsSeen.Add(t.TenantId)))
            .AddScoped(_ => _deliveries.Object)
            .AddSingleton<IRelayChannelGate>(_relay)
            .BuildServiceProvider();
        return new RelayDeliveryWatch(
            services.GetRequiredService<IServiceScopeFactory>(), _time, new RuleScopeClassifier(NullLogger<RuleScopeClassifier>.Instance), NullLogger<RelayDeliveryWatch>.Instance);
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.High, true)]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Low, true)]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.High, false)]
    [InlineData(AlertRuleSeverity.Info, RuleScopeClass.Undirected, false)]
    public void Urgent_and_low_alerts_are_watched(AlertRuleSeverity severity, RuleScopeClass scope, bool watched)
    {
        Watch().IsWatched(severity, new RuleScope(scope, AlertConditionType.Threshold, "{}")).Should().Be(watched);
    }

    /// <summary>A low or a fall counts whatever the class, which only decides what a mute silences.</summary>
    [Theory]
    [InlineData(RuleScopeClass.Undirected, """{"type":"threshold","threshold":{"operator":"<","value":70}}""", true)]
    [InlineData(RuleScopeClass.Composite, """{"type":"threshold","threshold":{"operator":"<","value":70}}""", true)]
    [InlineData((RuleScopeClass)(-1), """{"type":"threshold","threshold":{"operator":"<","value":70}}""", true)]
    [InlineData(RuleScopeClass.Undirected, """{"type":"rate_of_change","rate_of_change":{"operator":"<=","value":-3}}""", true)]
    [InlineData(RuleScopeClass.Undirected, """{"type":"glucose_change","glucose_change":{"operator":"<=","value":-30,"window_minutes":15}}""", true)]
    [InlineData(RuleScopeClass.Undirected, """{"type":"glucose_change","glucose_change":{"operator":">=","value":30,"window_minutes":15}}""", false)]
    public void An_alert_on_a_low_or_a_fall_is_watched(RuleScopeClass scope, string condition, bool watched)
    {
        var body = $$$"""{"schema_version":2,"operator":"or","conditions":[{{{condition}}}]}""";

        Watch().IsWatched(AlertRuleSeverity.Warning, new RuleScope(scope, AlertConditionType.Composite, body)).Should().Be(watched);
    }

    [Fact]
    public void An_alert_whose_rule_is_gone_is_watched_only_when_urgent()
    {
        Watch().IsWatched(AlertRuleSeverity.Critical, null).Should().BeTrue();
        Watch().IsWatched(AlertRuleSeverity.Warning, null).Should().BeFalse();
    }

    [Fact]
    public async Task A_send_is_checked_at_the_bound_and_not_before()
    {
        var watch = Watch();
        var delivery = Guid.CreateVersion7();

        watch.Watch(Tenant, delivery, _time.GetUtcNow().UtcDateTime);
        _time.Advance(RelayDeliveryWatch.Bound - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        _deliveries.Verify(d => d.FallBackAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        _time.Advance(TimeSpan.FromSeconds(1));
        await _fellBack.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _deliveries.Verify(d => d.FallBackAsync(delivery, RelayDeliveryWatch.NoStatus, true, It.IsAny<CancellationToken>()), Times.Once);
        _tenantsSeen.Should().Equal(Tenant.TenantId);
    }

    [Fact]
    public async Task A_send_handed_over_earlier_is_checked_at_its_own_bound()
    {
        var watch = Watch();

        watch.Watch(Tenant, Guid.CreateVersion7(), _time.GetUtcNow().UtcDateTime - RelayDeliveryWatch.Bound);

        await _fellBack.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_send_with_no_status_by_the_bound_counts_against_the_relay()
    {
        var delivery = Guid.CreateVersion7();

        await Watch().CheckAsync(Tenant, delivery, CancellationToken.None);

        _deliveries.Verify(d => d.FallBackAsync(delivery, RelayDeliveryWatch.NoStatus, true, It.IsAny<CancellationToken>()), Times.Once);
        _relay.Sends.Should().Equal(false);
    }

    [Fact]
    public async Task A_send_that_got_its_status_in_time_counts_nothing()
    {
        await Watch(fallsBack: false).CheckAsync(Tenant, Guid.CreateVersion7(), CancellationToken.None);

        _relay.Sends.Should().BeEmpty();
    }
}
