using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>How a body zone stands for the next site of one kind.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SiteZoneState>))]
public enum SiteZoneState
{
    /// <summary>Something of any kind is worn there now.</summary>
    InUse,

    /// <summary>The last one of the kind came out less than the rest period ago.</summary>
    Resting,

    /// <summary>One of the kind was there, and the rest period is over.</summary>
    Rested,

    /// <summary>None of the kind was ever recorded there.</summary>
    NotUsed,
}

/// <summary>One zone of the body map, for one kind of site.</summary>
public sealed class SiteZone
{
    public BodySite Zone { get; init; }

    /// <summary>Whether people usually put this kind of site there. Any zone can be recorded.</summary>
    public bool IsTypical { get; init; }

    /// <summary>Null when the reader sees only recent history and nothing is worn there, as what came before is not known to them.</summary>
    public SiteZoneState? State { get; init; }

    /// <summary>The kinds worn there now.</summary>
    public IReadOnlyList<SitePlacementKind> WornKinds { get; init; } = [];

    /// <summary>When a site of the kind was last put in there, in Unix milliseconds.</summary>
    public long? LastPlacedMills { get; init; }

    /// <summary>When the rest of the zone ends, in Unix milliseconds. Set only while it rests.</summary>
    public long? RestingUntilMills { get; init; }
}

/// <summary>The body map of one kind of site: every zone, and the one to use next.</summary>
public sealed class SiteRotationState
{
    public SitePlacementKind Kind { get; init; }

    /// <summary>How many days a zone rests after a site of the kind came out.</summary>
    public int RestDays { get; init; }

    /// <summary>The reader sees only recent history, so the zones say only what is worn now and none is suggested.</summary>
    public bool HistoryLimited { get; init; }

    public IReadOnlyList<SiteZone> Zones { get; init; } = [];

    /// <summary>The zone to use next, or null when there is none to suggest.</summary>
    public BodySite? SuggestedZone { get; init; }

    /// <summary>No zone has rested long enough, so the suggested one is the one that has rested longest.</summary>
    public bool SuggestedIsResting { get; init; }
}

/// <summary>What the stored placements of one kind say about one zone.</summary>
/// <param name="Zone">The zone.</param>
/// <param name="Kind">The kind of site.</param>
/// <param name="LastPlacedAt">When the latest one was put in.</param>
/// <param name="LastRemovedAt">When the latest one came out, or null when none has.</param>
/// <param name="IsWorn">Whether one is worn now.</param>
public sealed record SiteZoneUse(
    BodySite Zone, SitePlacementKind Kind, DateTime LastPlacedAt, DateTime? LastRemovedAt, bool IsWorn);

/// <summary>Works out the body map of a kind of site from where its sites were.</summary>
public static class SiteRotation
{
    /// <summary>The longest rest period a person can set, in days.</summary>
    public const int MaxRestDays = 365;

    /// <summary>A zone not used for this many months is not suggested: the person may have a reason to avoid it.</summary>
    public const int SuggestedWithinMonths = 6;

    /// <summary>The zones of the body map, which <see cref="BodySite.Other"/> is not on.</summary>
    public static readonly IReadOnlyList<BodySite> Zones = [.. Enum.GetValues<BodySite>().Where(z => z != BodySite.Other)];

    public static int DefaultRestDays(SitePlacementKind kind) => kind switch
    {
        SitePlacementKind.InfusionSite => 14,
        SitePlacementKind.Sensor => 14,
        SitePlacementKind.Injection => 28,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Whether people usually put a site of <paramref name="kind"/> at <paramref name="zone"/>.</summary>
    /// <remarks>The chest, forearm and calf have little fat to deliver insulin into, so only a sensor is usual there.</remarks>
    public static bool IsTypical(BodySite zone, SitePlacementKind kind) => zone switch
    {
        BodySite.Other => false,
        BodySite.FrontRightUpperChest or BodySite.FrontLeftUpperChest
            or BodySite.FrontRightForearm or BodySite.FrontLeftForearm
            or BodySite.BackRightCalf or BodySite.BackLeftCalf => kind == SitePlacementKind.Sensor,
        _ => true,
    };

    /// <summary>The body map of <paramref name="kind"/> at <paramref name="now"/>.</summary>
    /// <param name="kind">The kind of site to rotate.</param>
    /// <param name="uses">What each zone was used for, one for each zone and kind, whatever the kind.</param>
    /// <param name="restDays">The rest period of the kind.</param>
    /// <param name="now">The time the map is for.</param>
    /// <param name="historyLimited">Whether <paramref name="uses"/> leaves older sites out.</param>
    public static SiteRotationState StateOf(
        SitePlacementKind kind, IReadOnlyCollection<SiteZoneUse> uses, int restDays, DateTime now, bool historyLimited)
    {
        var ofKind = uses.Where(u => u.Kind == kind).ToDictionary(u => u.Zone);
        var worn = uses.Where(u => u.IsWorn).ToLookup(u => u.Zone, u => u.Kind);

        var zones = Zones.Select(zone =>
        {
            var use = historyLimited ? null : ofKind.GetValueOrDefault(zone);
            var restingUntil = use?.LastRemovedAt?.AddDays(restDays);
            var isResting = !worn.Contains(zone) && restingUntil > now;
            return new SiteZone
            {
                Zone = zone,
                IsTypical = IsTypical(zone, kind),
                WornKinds = [.. worn[zone].Order()],
                State = worn.Contains(zone) ? SiteZoneState.InUse
                    : historyLimited ? null
                    : isResting ? SiteZoneState.Resting
                    : use is null ? SiteZoneState.NotUsed
                    : SiteZoneState.Rested,
                LastPlacedMills = use is null ? null : MillsOf(use.LastPlacedAt),
                RestingUntilMills = isResting ? MillsOf(restingUntil!.Value) : null,
            };
        }).ToList();

        var usedSince = now.AddMonths(-SuggestedWithinMonths);
        var suggested = historyLimited ? null : zones
            .Where(z => z.IsTypical && z.State is (SiteZoneState.Resting or SiteZoneState.Rested))
            .Select(z => (Zone: z, RemovedAt: ofKind[z.Zone].LastRemovedAt!.Value))
            .Where(z => z.RemovedAt >= usedSince)
            .OrderBy(z => z.RemovedAt)
            .Select(z => z.Zone)
            .FirstOrDefault();

        return new SiteRotationState
        {
            Kind = kind,
            RestDays = restDays,
            HistoryLimited = historyLimited,
            Zones = zones,
            SuggestedZone = suggested?.Zone,
            SuggestedIsResting = suggested?.State == SiteZoneState.Resting,
        };
    }

    private static long MillsOf(DateTime time) => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
