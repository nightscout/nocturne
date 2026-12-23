using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Responses;

/// <summary>A device event that renews a sensor, site, reservoir or pump battery, with what it renews.</summary>
public sealed class DeviceRenewalEvent
{
    public Guid Id { get; init; }

    /// <summary>When the event happened, in Unix milliseconds.</summary>
    public long Mills { get; init; }

    /// <summary>The event as recorded, for a client that names it; what it renews is <see cref="Renewal"/>.</summary>
    public DeviceEventType EventType { get; init; }

    /// <summary>What the event renews, from <see cref="DeviceRenewals"/>.</summary>
    public LegacyConsumableKind Renewal { get; init; }
}
