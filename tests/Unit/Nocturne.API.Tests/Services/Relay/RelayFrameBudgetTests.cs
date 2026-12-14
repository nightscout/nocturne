using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Relay;
using Xunit;

namespace Nocturne.API.Tests.Services.Relay;

[Trait("Category", "Unit")]
public sealed class RelayFrameBudgetTests
{
    private readonly FakeTimeProvider _time = new(RelayRig.Start);

    [Fact]
    public void ABurstGoesAtOnceAndTheNextFrameWaitsForItsShare()
    {
        var budget = new RelayFrameBudget(_time);

        for (var i = 0; i < RelayProtocol.FrameBudget.Burst; i++)
            budget.Take().Should().Be(TimeSpan.Zero);

        budget.Take().Should().Be(TimeSpan.FromSeconds(1.0 / RelayProtocol.FrameBudget.PerSecond));
    }

    [Fact]
    public void FramesSentAsSoonAsTheyMayNeverTripTheRelaysFloodLimit()
    {
        var budget = new RelayFrameBudget(_time);

        // The relay's own bucket: 5 frames a second over a burst of 10.
        var relayTokens = 10.0;
        var last = _time.GetUtcNow();
        for (var i = 0; i < 200; i++)
        {
            _time.Advance(budget.Take());
            var now = _time.GetUtcNow();
            relayTokens = Math.Min(10, relayTokens + (now - last).TotalSeconds * 5) - 1;
            last = now;
            relayTokens.Should().BeGreaterThanOrEqualTo(0, $"frame {i} would close the socket with 1008");
        }
    }

    [Fact]
    public void AQuietSocketRegainsItsBurst()
    {
        var budget = new RelayFrameBudget(_time);
        for (var i = 0; i < 20; i++)
            _time.Advance(budget.Take());

        _time.Advance(TimeSpan.FromSeconds(10));

        for (var i = 0; i < RelayProtocol.FrameBudget.Burst; i++)
            budget.Take().Should().Be(TimeSpan.Zero);
    }
}
