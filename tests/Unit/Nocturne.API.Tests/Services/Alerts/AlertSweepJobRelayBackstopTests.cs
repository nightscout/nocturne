using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>
/// The sweep falls back for a relay send whose process stopped before it did: one still pending past
/// its bound, one that failed owing a fallback, and a fallback delivery that was written and never sent.
/// </summary>
[Trait("Category", "Unit")]
public class AlertSweepJobRelayBackstopTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Tenant = Guid.NewGuid();

    private readonly Mock<IAlertRepository> _repository = AlertSweepRuns.Repository(Tenant, () => Now.AddMinutes(-1));
    private readonly Mock<IAlertDeliveryService> _deliveries = new();
    private readonly List<SendOwingFallback> _owing = [];
    private readonly List<Guid> _unsent = [];
    private DateTime? _pendingBefore;
    private DateTime? _unsentBefore;
    private DateTime? _owingSince;
    private DateTime? _unsentSince;

    public AlertSweepJobRelayBackstopTests()
    {
        _repository
            .Setup(r => r.GetSendsOwingFallbackAsync(
                ChatBotProvider.SupportedChannelTypes, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<ChannelType> _, DateTime pendingBefore, DateTime since, CancellationToken _) =>
                (_pendingBefore, _owingSince) = (pendingBefore, since))
            .ReturnsAsync(() => _owing);
        _repository
            .Setup(r => r.GetUnsentFallbacksAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback((DateTime createdBefore, DateTime since, CancellationToken _) =>
                (_unsentBefore, _unsentSince) = (createdBefore, since))
            .ReturnsAsync(() => _unsent);
        _deliveries
            .Setup(d => d.FallBackAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private async Task SweepAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_repository.Object);
        services.AddSingleton(_deliveries.Object);
        services.AddSweepServices();
        await using var provider = services.BuildServiceProvider();
        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(provider, Tenant, new DateTimeOffset(Now));
    }

    private static SendOwingFallback Send(
        TimeSpan age, bool pending = true, string? reason = null,
        AlertRuleSeverity severity = AlertRuleSeverity.Critical, RuleScopeClass scope = RuleScopeClass.Low) =>
        new(Guid.NewGuid(), Now - age, pending, reason, severity, new RuleScope(scope, AlertConditionType.Threshold, "{}"));

    [Fact]
    public async Task A_watched_send_with_no_status_past_the_bound_falls_back()
    {
        var send = Send(RelayDeliveryWatch.Bound + TimeSpan.FromSeconds(5));
        _owing.Add(send);

        await SweepAsync();

        _pendingBefore.Should().Be(Now - RelayDeliveryWatch.Bound);
        _deliveries.Verify(d => d.FallBackAsync(send.DeliveryId, RelayDeliveryWatch.NoStatus, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_send_of_an_alert_that_is_not_watched_waits_for_the_report_bound()
    {
        var early = Send(TimeSpan.FromMinutes(2), severity: AlertRuleSeverity.Warning, scope: RuleScopeClass.High);
        var late = Send(ChatBotProvider.ReportBound + TimeSpan.FromSeconds(1), severity: AlertRuleSeverity.Warning, scope: RuleScopeClass.High);
        _owing.AddRange([early, late]);

        await SweepAsync();

        _deliveries.Verify(d => d.FallBackAsync(early.DeliveryId, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _deliveries.Verify(d => d.FallBackAsync(
            late.DeliveryId, RelayFallbackReasons.Wire(RelayFallbackReason.NoReport), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_send_that_failed_owing_a_fallback_falls_back_with_its_reason()
    {
        var failed = Send(TimeSpan.FromMinutes(3), pending: false, reason: "send_failed");
        _owing.Add(failed);

        await SweepAsync();

        _deliveries.Verify(d => d.FallBackAsync(failed.DeliveryId, "send_failed", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_fallback_delivery_written_and_never_sent_is_sent()
    {
        var unsent = Guid.NewGuid();
        _unsent.Add(unsent);

        await SweepAsync();

        _unsentBefore.Should().Be(Now - AlertSweepJob.UnsentFallbackAfter);
        _deliveries.Verify(d => d.DispatchFallbackAsync(unsent, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Chat_deliveries_with_no_report_past_the_bound_fail_as_ones_that_may_have_arrived()
    {
        var unreported = Guid.NewGuid();
        _repository
            .Setup(r => r.GetUnreportedDeliveriesAsync(
                ChatBotProvider.SupportedChannelTypes, Now - ChatBotProvider.ReportBound, It.IsAny<CancellationToken>()))
            .ReturnsAsync([unreported]);

        await SweepAsync();

        _deliveries.Verify(d => d.MarkFailedAsync(
            unreported, ChatBotProvider.NoReport, ChatSendFailure.Unknown, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task One_fallback_that_fails_does_not_hold_back_the_others()
    {
        var sends = new[] { Send(TimeSpan.FromMinutes(3), pending: false, reason: "send_failed"), Send(TimeSpan.FromMinutes(3), pending: false, reason: "send_failed") };
        _owing.AddRange(sends);
        _unsent.AddRange([Guid.NewGuid(), Guid.NewGuid()]);
        _deliveries
            .Setup(d => d.FallBackAsync(sends[0].DeliveryId, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no payload"));
        _deliveries
            .Setup(d => d.DispatchFallbackAsync(_unsent[0], It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no payload"));

        await SweepAsync();

        _deliveries.Verify(d => d.FallBackAsync(
            sends[1].DeliveryId, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _deliveries.Verify(d => d.DispatchFallbackAsync(_unsent[1], It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task With_nothing_owed_in_the_last_hour_nothing_is_sent()
    {
        await SweepAsync();

        (_owingSince, _unsentSince).Should().Be((Now.AddHours(-1), Now.AddHours(-1)));
        _deliveries.VerifyNoOtherCalls();
    }
}
