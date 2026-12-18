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
        var relay = new RelayFloodLimit(_time);

        for (var i = 0; i < 200; i++)
        {
            _time.Advance(budget.Take());
            relay.TryTake().Should().BeTrue($"frame {i} would close the socket with 1008");
        }
    }

    [Fact]
    public void ControlFramesSentAsSoonAsTheyMayNeverMeetTheRelaysControlLimit()
    {
        var budget = new RelayFrameBudget(_time, RelayProtocol.ControlBudget.Burst, RelayProtocol.ControlBudget.PerSecond);
        var relay = RelayFloodLimit.Control(_time);

        for (var i = 0; i < 100; i++)
        {
            _time.Advance(budget.Take());
            relay.TryTake().Should().BeTrue($"control frame {i} would be answered rate_limited");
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
