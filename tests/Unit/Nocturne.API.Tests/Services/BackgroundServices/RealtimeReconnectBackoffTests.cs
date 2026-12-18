using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.BackgroundServices;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

[Trait("Category", "Unit")]
public class RealtimeReconnectBackoffTests
{
    private static readonly Uri Site = new("https://site.example/");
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

        backoff.HeldUntil(_tenant, new Uri("https://moved.example/")).Should().BeNull();
    }

    [Fact]
    public void Failed_AtAnotherAddress_StartsAgainFromTheFirstDelay()
    {
        var backoff = new RealtimeReconnectBackoff(_clock, () => 1);
        backoff.Failed(_tenant, Site);
        backoff.Failed(_tenant, Site);

        backoff.Failed(_tenant, new Uri("https://moved.example/"))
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
}
