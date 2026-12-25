using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <remarks>
/// A source that is read in one pass for all its families starts at the earliest of their points. A family that the
/// source holds nothing new of (a pump whose sensor stopped, or that never had one) keeps its point, and would lead
/// every sync back there. So the connector keeps the time through which each type was read, records or not. The time
/// is kept per type: a type switched on later has none, and the family then starts at its own point.
/// </remarks>
public abstract partial class BaseConnectorService<TConfig>
{
    private static string ReadThroughKey(string account) => $"read-through:{account}";

    /// <summary>
    ///     The time through which each type of the pump or person <paramref name="account"/> names was read. Empty when
    ///     the store cannot say, which leaves each family at its own point.
    /// </summary>
    protected Task<IReadOnlyDictionary<SyncDataType, DateTime>> ReadThroughAsync(
        string account, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync<IReadOnlyDictionary<SyncDataType, DateTime>>(
            "read the time through which each type was read; resuming from stored records",
            new Dictionary<SyncDataType, DateTime>(),
            async () => await VendorStateAsync<Dictionary<SyncDataType, DateTime>>(ReadThroughKey(account), cancellationToken) ?? [],
            cancellationToken);

    /// <summary>
    ///     Moves the point of each of <paramref name="families"/> up to the time through which every one of its types
    ///     was read (<paramref name="readThrough"/>).
    /// </summary>
    /// <param name="request">The run's own request, whose <see cref="SyncRequest.Resume"/> takes the points.</param>
    /// <param name="families">The families the run reads, each with its types that are switched on.</param>
    /// <param name="readThrough">What <see cref="ReadThroughAsync"/> gave.</param>
    protected static void ResumeFromReadThrough(
        SyncRequest request, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families,
        IReadOnlyDictionary<SyncDataType, DateTime> readThrough)
    {
        foreach (var (family, types) in families)
            if (types.All(readThrough.ContainsKey))
                request.Resume = request.Resume.WithPoint(
                    family, TimeBounds.Later(types.Min(type => readThrough[type]), request.Resume.Point(family)));
    }

    /// <summary>
    ///     Records that a run which started at or before the point of each of <paramref name="families"/>
    ///     (<see cref="ResumeFromReadThrough"/>) read and stored each of their types through <paramref name="through"/> of it.
    /// </summary>
    protected async Task RememberReadThroughAsync(
        string account, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families,
        Func<SyncDataType, DateTime> through, IReadOnlyDictionary<SyncDataType, DateTime> readThrough, CancellationToken cancellationToken)
    {
        var read = families.Values.SelectMany(types => types).ToList();
        if (read.All(type => readThrough.TryGetValue(type, out var at) && at == through(type)))
            return;

        var next = readThrough.ToDictionary();
        foreach (var type in read)
            next[type] = through(type);
        await WriteStateBestEffortAsync(
            "record the time through which each type was read",
            () => SetVendorStateAsync(ReadThroughKey(account), next, cancellationToken),
            cancellationToken);
    }
}
