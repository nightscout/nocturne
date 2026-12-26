using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>The history of what a person's AID app was running.</summary>
public interface IAidConfigurationRepository
{
    /// <summary>
    /// Adds reports to the history, in any order and any number of times: a report of a configuration
    /// already known for its time changes nothing. One dated after now counts as made now.
    /// </summary>
    Task RecordAsync(IReadOnlyCollection<AidConfigurationObservation> observations, CancellationToken ct = default);

    /// <summary>
    /// The newest <paramref name="limit"/> periods that overlap [<paramref name="from"/>, <paramref name="to"/>],
    /// oldest first.
    /// </summary>
    Task<IReadOnlyList<AidConfigurationPeriod>> GetOverlappingAsync(
        DateTime from, DateTime to, int limit, CancellationToken ct = default);

    /// <summary>Whether the history holds a period of any time.</summary>
    Task<bool> AnyAsync(CancellationToken ct = default);
}
