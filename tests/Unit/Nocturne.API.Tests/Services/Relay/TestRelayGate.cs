using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// An <see cref="IRelayChannelGate"/> a test sets: the channel types on the relay, its health, and
/// the sends counted against it. The health it reads carries the platforms of
/// <see cref="Relayed"/> as the ones the bot reaches through the relay, as the registration does.
/// </summary>
internal sealed class TestRelayGate : IRelayChannelGate
{
    /// <summary>No channel type goes through the relay.</summary>
    public static TestRelayGate Off => new();

    public static RelayHealth Up { get; } =
        new(RelayHealthState.Up, RelayHold.None, null, new Dictionary<string, RelayTransportStatus>());

    public static RelayHealth NotReachableSince(DateTimeOffset since) =>
        new(RelayHealthState.Down, RelayHold.NotReachable, since, new Dictionary<string, RelayTransportStatus>());

    public static RelayHealth PlanEnded { get; } =
        new(RelayHealthState.Down, RelayHold.PlanEnded, null, new Dictionary<string, RelayTransportStatus>());

    public HashSet<ChannelType> Relayed { get; } = [];

    public RelayHealth Health { get; set; } = Up;

    /// <summary>The sends counted, in order: true for a delivery, false for a failure.</summary>
    public List<bool> Sends { get; } = [];

    public int HealthReads { get; private set; }

    public static TestRelayGate Carrying(params ChannelType[] types)
    {
        var gate = new TestRelayGate();
        gate.Relayed.UnionWith(types);
        return gate;
    }

    public Task<RelayHealth> HealthAsync(CancellationToken ct)
    {
        HealthReads++;
        return Task.FromResult(Health with
        {
            RelayPlatforms = Relayed
                .Select(ChannelDestinations.PlatformOf)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal),
        });
    }

    public Task RecordSendAsync(bool delivered, CancellationToken ct)
    {
        lock (Sends)
            Sends.Add(delivered);
        return Task.CompletedTask;
    }
}
