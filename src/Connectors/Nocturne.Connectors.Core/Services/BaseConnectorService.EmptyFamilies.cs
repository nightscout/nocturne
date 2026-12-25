using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

/// <remarks>
/// A family with no stored record starts where a first sync does. In a source that is read in one pass for all its
/// families, one that the source holds nothing of (a pump without a sensor) would lead every sync back there. So the
/// connector keeps how far it has read each type of such a family, and the family resumes from that. The time is kept
/// per type: a type switched on later has none, and its history is still read.
/// </remarks>
public abstract partial class BaseConnectorService<TConfig>
{
    private static string EmptyReadsKey(string account) => $"empty-reads:{account}";

    /// <summary>
    ///     How far earlier runs read each type of a family that had no stored record, for the pump or person
    ///     <paramref name="account"/> names. Empty when the store cannot say, which leads to a full read.
    /// </summary>
    protected Task<IReadOnlyDictionary<SyncDataType, DateTime>> EmptyReadsAsync(
        string account, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync<IReadOnlyDictionary<SyncDataType, DateTime>>(
            "read how far the types with no records were read; reading them from the start",
            new Dictionary<SyncDataType, DateTime>(),
            async () => await VendorStateAsync<Dictionary<SyncDataType, DateTime>>(EmptyReadsKey(account), cancellationToken) ?? [],
            cancellationToken);

    /// <summary>
    ///     Lets each of <paramref name="families"/> that has no stored record resume from the time to which every one of
    ///     its types, those that are switched on, was read (<paramref name="emptyReads"/>).
    /// </summary>
    /// <param name="request">The run's own request, whose <see cref="SyncRequest.Resume"/> takes the points.</param>
    /// <param name="families">The families the run reads, each with its types that are switched on.</param>
    /// <param name="emptyReads">What <see cref="EmptyReadsAsync"/> gave.</param>
    protected static void ResumeAfterEmptyReads(
        SyncRequest request, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families,
        IReadOnlyDictionary<SyncDataType, DateTime> emptyReads)
    {
        foreach (var (family, types) in families)
            if (request.Resume.NothingStored(family) && types.All(emptyReads.ContainsKey))
                request.Resume = request.Resume.WithPoint(family, types.Min(type => emptyReads[type]));
    }

    /// <summary>
    ///     Records that a run which started at or before the point of each of <paramref name="families"/>
    ///     (<see cref="ResumeAfterEmptyReads"/>) read all of their types up to <paramref name="through"/>. A family with a stored record needs no such time,
    ///     and loses the one it had.
    /// </summary>
    protected async Task RememberEmptyReadsAsync(
        string account, SyncRequest request, IReadOnlyDictionary<ResumeFamily, HashSet<SyncDataType>> families,
        DateTime through, IReadOnlyDictionary<SyncDataType, DateTime> emptyReads, CancellationToken cancellationToken)
    {
        var next = emptyReads.ToDictionary();
        foreach (var (family, types) in families)
            foreach (var type in types)
                if (request.Resume.NothingStored(family))
                    next[type] = through;
                else
                    next.Remove(type);

        if (next.Count == emptyReads.Count && next.All(read => emptyReads.TryGetValue(read.Key, out var at) && at == read.Value))
            return;

        await WriteStateBestEffortAsync(
            "record how far the types with no records were read",
            () => SetVendorStateAsync(EmptyReadsKey(account), next.Count == 0 ? null : next, cancellationToken),
            cancellationToken);
    }
}
