using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class ChatRetryCheckTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 25, 3, 0, 0, TimeSpan.Zero));
    private readonly Mock<IAlertRepository> _repository = new();
    private readonly Mock<IAlertDeliveryService> _deliveries = new();
    private readonly Mock<IDoNotDisturbNow> _dnd = new();
    private readonly SensorContext _current = new() { LatestValue = 47, LatestTimestamp = null, TrendRate = null, LastReadingAt = null };
    private int _reads;

    private async Task CheckAsync(DndScope[] scopes, params DueChatRetry[] due)
    {
        _repository
            .Setup(r => r.GetDueChatRetriesAsync(_time.GetUtcNow().UtcDateTime, It.IsAny<CancellationToken>()))
            .ReturnsAsync(due);
        _dnd.Setup(d => d.ReadAsync(
                It.IsAny<DateTime>(), It.IsAny<TenantAlertSettingsSnapshot?>(), It.IsAny<KnownZone?>(),
                It.IsAny<ZoneFailure>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DoNotDisturbState(new DndResolution(scopes.ToHashSet(), null), false, null, null));
        await new ChatRetryCheck(_repository.Object, _dnd.Object, _deliveries.Object, _time, NullLogger<ChatRetryCheck>.Instance)
            .CheckAsync(_ => { _reads++; return Task.FromResult(_current); }, CancellationToken.None);
    }

    private static DueChatRetry Due(AlertRuleSeverity severity, bool through = false, RuleScopeClass scope = RuleScopeClass.Low) =>
        new(Guid.NewGuid(), severity, through, scope);

    private void VerifySent(DueChatRetry retry, Times times) =>
        _deliveries.Verify(d => d.RetryAsync(retry.DeliveryId, _current, It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task A_try_that_Do_Not_Disturb_covers_waits_and_one_that_passes_it_goes()
    {
        var warning = Due(AlertRuleSeverity.Warning);
        var critical = Due(AlertRuleSeverity.Critical);
        var allowed = Due(AlertRuleSeverity.Warning, through: true);

        await CheckAsync([DndScope.All], warning, critical, allowed);

        VerifySent(warning, Times.Never());
        VerifySent(critical, Times.Once());
        VerifySent(allowed, Times.Once());
        _reads.Should().Be(1);
    }

    [Fact]
    public async Task A_try_that_throws_does_not_stop_the_next()
    {
        var first = Due(AlertRuleSeverity.Critical);
        var second = Due(AlertRuleSeverity.Critical);
        _deliveries.Setup(d => d.RetryAsync(first.DeliveryId, It.IsAny<SensorContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no payload"));

        await CheckAsync([], first, second);

        VerifySent(second, Times.Once());
    }

    [Fact]
    public async Task With_nothing_due_nothing_is_read()
    {
        await CheckAsync([]);

        _reads.Should().Be(0);
        _dnd.VerifyNoOtherCalls();
    }
}
