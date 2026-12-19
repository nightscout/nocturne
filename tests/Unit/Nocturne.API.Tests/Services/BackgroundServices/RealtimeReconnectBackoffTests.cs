using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Connectors.Nightscout.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class RealtimeReconnectBackoffTests
{
    private static readonly ListenerTarget Site = new(new Uri("https://site.example/"), null, null);
    private readonly FakeTimeProvider _clock = new();
    private readonly Guid _tenant = Guid.NewGuid();

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 30)]
    [InlineData(50, 30)]
    public void Delay_DoublesPerFailureUpToTheCap(int failures, int minutes)
    {
        RealtimeReconnectBackoff.Delay(failures, jitter: 1).Should().Be(TimeSpan.FromMinutes(minutes));
        RealtimeReconnectBackoff.Delay(failures, jitter: 0).Should().Be(TimeSpan.FromMinutes(minutes) / 2);
    }

    [Fact]
    public void HeldUntil_NoFailure_IsNull()
    {
        new RealtimeReconnectBackoff(_clock, () => 1).HeldUntil(_tenant, Site).Should().BeNull();
    }

    [Fact]
    public void Failed_InARow_HoldsTheTenantLongerEachTime()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        var start = _clock.GetUtcNow();

        backoff.Failed(_tenant, Site).Should().Be(start + TimeSpan.FromMinutes(5));
        backoff.HeldUntil(_tenant, Site).Should().Be(start + TimeSpan.FromMinutes(5));

        _clock.Advance(TimeSpan.FromMinutes(5));
        backoff.HeldUntil(_tenant, Site).Should().BeNull();

        backoff.Failed(_tenant, Site).Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void HeldUntil_AnotherAddress_IsNotHeld()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);

        backoff.HeldUntil(_tenant, Site with { BaseUri = new Uri("https://moved.example/") }).Should().BeNull();
    }

    [Fact]
    public void Failed_AtAnotherAddress_StartsAgainFromTheFirstDelay()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);
        backoff.Failed(_tenant, Site);

        backoff.Failed(_tenant, Site with { BaseUri = new Uri("https://moved.example/") })
            .Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Lost_AConnectionThatLasted_ClearsTheFailures()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);
        backoff.Failed(_tenant, Site);
        var connectedAt = _clock.GetUtcNow();
        _clock.Advance(RealtimeReconnectBackoff.StableConnection);

        backoff.Lost(_tenant, Site, connectedAt).Should().BeNull();

        backoff.HeldUntil(_tenant, Site).Should().BeNull();
        backoff.Failed(_tenant, Site).Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Lost_SoonAfterConnecting_CountsAsAFailure()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);
        var connectedAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(1));

        backoff.Lost(_tenant, Site, connectedAt).Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Lost_WithNoConnectSeen_CountsAsAFailure()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);

        backoff.Lost(_tenant, Site, connectedAt: null).Should().Be(_clock.GetUtcNow() + TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void HeldUntil_AnotherTokenOrSecret_IsNotHeld()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        var held = ListenerTarget.Of(NightscoutAddress.Resolve("https://site.example/?token=old"), "old-secret");
        backoff.Failed(_tenant, held);

        backoff.HeldUntil(_tenant, held).Should().NotBeNull();
        backoff.HeldUntil(
                _tenant, ListenerTarget.Of(NightscoutAddress.Resolve("https://site.example/?token=new"), "old-secret"))
            .Should().BeNull();
        backoff.HeldUntil(
                _tenant, ListenerTarget.Of(NightscoutAddress.Resolve("https://site.example/?token=old"), "new-secret"))
            .Should().BeNull();
    }

    [Fact]
    public void ListenerTarget_DoesNotHoldTheSecret()
    {
        ListenerTarget.Of(NightscoutAddress.Resolve("https://site.example/"), "the-api-secret")
            .ToString().Should().NotContain("the-api-secret");
    }

    /// <summary>Some hosts end every connection at 300 s, which must not read as a failure.</summary>
    [Fact]
    public void Lost_AConnectionAHostEndedAt300Seconds_ClearsTheFailures()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);
        var connectedAt = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(299));

        backoff.Lost(_tenant, Site, connectedAt).Should().BeNull();
        backoff.HeldUntil(_tenant, Site).Should().BeNull();
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    public void QuickRetryWait_AddsUpToHalfAsMuchAgain(int attempt, int seconds)
    {
        RealtimeReconnectBackoff.QuickRetryWait(attempt, jitter: 0).Should().Be(TimeSpan.FromSeconds(seconds));
        RealtimeReconnectBackoff.QuickRetryWait(attempt, jitter: 1).Should().Be(TimeSpan.FromSeconds(seconds * 1.5));
    }

    [Fact]
    public void QuickRetries_EndBeforeTheFirstHold()
    {
        RealtimeReconnectBackoff.QuickRetries.Select((_, attempt) => RealtimeReconnectBackoff.QuickRetryWait(attempt, jitter: 1))
            .Aggregate(TimeSpan.Zero, (sum, wait) => sum + wait)
            .Should().BeLessThan(RealtimeReconnectBackoff.FirstDelay);
    }
}
