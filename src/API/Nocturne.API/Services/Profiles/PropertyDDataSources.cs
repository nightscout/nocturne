using Nocturne.Core.Contracts.Legacy;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// The <see cref="DDataCollections"/> each property of <see cref="PropertiesService"/> reads, and so
/// the only ones a request for those properties must load.
/// </summary>
internal static class PropertyDDataSources
{
    private static readonly Dictionary<string, DDataCollections> Sources = new()
    {
        ["bgnow"] = DDataCollections.Sgvs,
        ["buckets"] = DDataCollections.Sgvs,
        ["delta"] = DDataCollections.Sgvs,
        ["direction"] = DDataCollections.Sgvs,
        ["rawbg"] = DDataCollections.Sgvs,
        ["ar2"] = DDataCollections.Sgvs,
        ["iob"] = DDataCollections.Sgvs | DDataCollections.Treatments,
        ["cob"] = DDataCollections.Sgvs | DDataCollections.Treatments,
        ["bwp"] = DDataCollections.Sgvs | DDataCollections.Treatments | DDataCollections.Profiles,
        ["basal"] = DDataCollections.Treatments | DDataCollections.Profiles,
        ["profile"] = DDataCollections.Profiles,
        ["devicestatus"] = DDataCollections.DeviceStatus,
        ["upbat"] = DDataCollections.DeviceStatus,
        ["pump"] = DDataCollections.DeviceStatus | DDataCollections.Treatments,
        ["loop"] = DDataCollections.DeviceStatus | DDataCollections.Treatments,
        ["openaps"] = DDataCollections.DeviceStatus | DDataCollections.Treatments,
        ["dbsize"] = DDataCollections.DbStats,
        ["cage"] = DDataCollections.None,
        ["sage"] = DDataCollections.None,
        ["iage"] = DDataCollections.None,
        ["bage"] = DDataCollections.None,
        ["runtimestate"] = DDataCollections.None,
    };

    /// <summary>
    /// The collections every property together needs. A property added without an entry is missing its data
    /// here; <c>PropertiesDDataLoadingTests.EveryPropertyBuilt_HasASourceEntry</c> fails on one its data
    /// builds, so a property built only in some conditions needs those in that test's data.
    /// </summary>
    internal static readonly DDataCollections EveryProperty = For(Sources.Keys);

    /// <summary>
    /// The collections <paramref name="requested"/> needs; everything when a name is not mapped.
    /// </summary>
    internal static DDataCollections For(IReadOnlyCollection<string> requested)
    {
        var needed = DDataCollections.None;
        foreach (var name in requested)
            needed |= Sources.GetValueOrDefault(name, DDataCollections.All);
        return needed;
    }
}
