using Nocturne.API.Models.Relay;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Relay;

/// <summary>The <see cref="RelayFallbackReason"/> of a fallback, as stored on a delivery row.</summary>
public static class RelayFallbackReasons
{
    /// <summary>The reason an alert falls back while the relay, or the channel's platform on it, is held for <paramref name="hold"/>.</summary>
    public static RelayFallbackReason Of(RelayHold hold) => hold switch
    {
        RelayHold.NotConnected => RelayFallbackReason.NotConnected,
        RelayHold.KeyRefused => RelayFallbackReason.KeyRefused,
        RelayHold.NoPlanToken => RelayFallbackReason.NoPlanToken,
        RelayHold.PlanEnded => RelayFallbackReason.PlanEnded,
        RelayHold.SendsFailing => RelayFallbackReason.SendsFailing,
        RelayHold.TransportFailing => RelayFallbackReason.TransportFailing,
        _ => RelayFallbackReason.NotReachable,
    };

    public static string Wire(RelayFallbackReason reason) => EnumWireNames<RelayFallbackReason>.Of(reason);

    /// <summary>The stored reason, or null when the row holds none or one this build does not know.</summary>
    public static RelayFallbackReason? Read(string? stored) => EnumWireNames<RelayFallbackReason>.Parse(stored);
}

/// <summary>The relay platforms as <c>relay_registration.relay_platforms</c> holds them: names, sorted, comma separated.</summary>
public static class RelayPlatformList
{
    public static string Write(IEnumerable<string> platforms) =>
        string.Join(',', platforms.Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    public static IReadOnlySet<string>? Read(string? stored) =>
        stored is null ? null : stored.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
}
