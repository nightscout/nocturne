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
    ///     Lets each of <paramref name="families"/> resume from the time through which every one of its types was read
    ///     (<paramref name="readThrough"/>). A bounded run stores no such time, so the next open-ended run reads on from
    ///     it all the same, and the bounded one takes the family's newest record when that is later.
    /// </summary>
    /// <param name="request">The run's own request, whose <see cref="SyncRequest.Resume"/> takes the points.</param>
    /// <param name="families">The families the run reads, each with its types that are switched on.</param>
    /// <param name="readThrough">What <see cref="ReadThroughAsync"/> gave.</param>
    /// <param name="orNewestRecord">
    ///     Whether an open-ended run takes the newest record too when that is later. It does not when one type was read
    ///     less far than another, since the record can be of the one that is ahead.
    /// </param>
    protected static void ResumeFromReadThrough(
        SyncRequest request, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families,
        IReadOnlyDictionary<SyncDataType, DateTime> readThrough, bool orNewestRecord)
    {
        foreach (var (family, types) in families.Where(family => family.Value.All(readThrough.ContainsKey)))
        {
            var read = types.Min(type => readThrough[type]);
            var takesRecord = request.To is not null || (orNewestRecord && types.All(type => readThrough[type] == read));
            request.Resume = request.Resume.WithPoint(
                family, takesRecord ? TimeBounds.Later(read, request.Resume.Point(family)) : read);
        }
    }

    /// <summary>
    ///     Records that a run which started at or before the point of each of <paramref name="families"/>
    ///     (<see cref="ResumeFromReadThrough"/>) read and stored all of their types through <paramref name="through"/>.
    /// </summary>
    protected async Task RememberReadThroughAsync(
        string account, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families, DateTime through,
        IReadOnlyDictionary<SyncDataType, DateTime> readThrough, CancellationToken cancellationToken)
    {
        var read = families.Values.SelectMany(types => types).ToList();
        if (read.All(type => readThrough.TryGetValue(type, out var at) && at == through))
            return;

        var next = readThrough.ToDictionary();
        foreach (var type in read)
            next[type] = through;
        await WriteStateBestEffortAsync(
            "record the time through which each type was read",
            () => SetVendorStateAsync(ReadThroughKey(account), next, cancellationToken),
            cancellationToken);
    }

    private static string HeldStartsKey(string account) => $"held-starts:{account}";

    /// <summary>
    ///     Where each family of the pump or person <paramref name="account"/> names has to start again, because a run stored
    ///     some of its types from there on and others not. The newest record of one type would lead past those of the others.
    /// </summary>
    /// <remarks>Not best effort: a run that does not know of a held start would store records past it and lose it.</remarks>
    protected async Task<IReadOnlyDictionary<ResumeFamily, DateTime>> HeldStartsAsync(
        string account, CancellationToken cancellationToken) =>
        await VendorStateAsync<Dictionary<ResumeFamily, DateTime>>(HeldStartsKey(account), cancellationToken) ?? [];

    /// <summary>Lets each of <paramref name="families"/> resume no later than its start in <paramref name="held"/>.</summary>
    protected static void ResumeFromHeldStarts(
        SyncRequest request, IEnumerable<ResumeFamily> families, IReadOnlyDictionary<ResumeFamily, DateTime> held)
    {
        foreach (var family in families)
            if (held.TryGetValue(family, out var start) && !(request.Resume.Point(family) <= start))
                request.Resume = request.Resume.WithPoint(family, start);
    }

    /// <summary>Stores <paramref name="starts"/> as what <see cref="HeldStartsAsync"/> gives.</summary>
    protected Task HoldStartsAsync(
        string account, IReadOnlyDictionary<ResumeFamily, DateTime> starts, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record where the next sync has to start",
            () => SetVendorStateAsync(HeldStartsKey(account), starts.Count > 0 ? starts : null, cancellationToken),
            cancellationToken);
}
