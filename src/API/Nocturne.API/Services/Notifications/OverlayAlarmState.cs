using System.Collections.Concurrent;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Whether the last event each tenant's web alarm overlay was sent is an alarm or an all-clear, for a page or a
/// bridge that had no connection when the all-clear went out. Any all-clear empties the overlay, whatever its
/// group and level. One per instance and in memory, so after a restart nothing is known until the next event.
/// </summary>
public sealed class OverlayAlarmState
{
    private readonly ConcurrentDictionary<Guid, bool> _cleared = [];

    public void Raised(Guid tenantId) => _cleared[tenantId] = false;

    public void Cleared(Guid tenantId) => _cleared[tenantId] = true;

    /// <summary>Whether an all-clear is the last event known; false when none is.</summary>
    public bool IsCleared(Guid tenantId) => _cleared.GetValueOrDefault(tenantId);
}
