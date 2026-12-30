namespace Nocturne.Core.Models.V4;

/// <summary>What a device event says about the site its kind is worn at.</summary>
public enum SiteEventRole
{
    /// <summary>A new set, pod or sensor went in, so the one before it came out.</summary>
    Change,

    /// <summary>The worn one came out and nothing replaced it.</summary>
    End,

    /// <summary>
    /// A session began. It often follows the change of the same sensor, so it says that the worn one came out only
    /// when that one is past its life.
    /// </summary>
    Start,
}

/// <summary>
/// Which device events place, and which close, a <see cref="SitePlacement"/>.
/// </summary>
public static class SiteEvents
{
    private static readonly Dictionary<DeviceEventType, (SitePlacementKind Kind, SiteEventRole Role)> Roles = new()
    {
        [DeviceEventType.SiteChange] = (SitePlacementKind.InfusionSite, SiteEventRole.Change),
        [DeviceEventType.CannulaChange] = (SitePlacementKind.InfusionSite, SiteEventRole.Change),
        [DeviceEventType.PodChange] = (SitePlacementKind.InfusionSite, SiteEventRole.Change),
        [DeviceEventType.PodActivated] = (SitePlacementKind.InfusionSite, SiteEventRole.Change),
        [DeviceEventType.PodDeactivated] = (SitePlacementKind.InfusionSite, SiteEventRole.End),
        [DeviceEventType.SensorChange] = (SitePlacementKind.Sensor, SiteEventRole.Change),
        [DeviceEventType.TransmitterSensorInsert] = (SitePlacementKind.Sensor, SiteEventRole.Change),
        [DeviceEventType.SensorStart] = (SitePlacementKind.Sensor, SiteEventRole.Start),
        [DeviceEventType.SensorStop] = (SitePlacementKind.Sensor, SiteEventRole.End),
    };

    /// <summary>The kind of site an event of <paramref name="type"/> is about and what it says of it, or null for one about none.</summary>
    public static (SitePlacementKind Kind, SiteEventRole Role)? Of(DeviceEventType type) =>
        Roles.TryGetValue(type, out var role) ? role : null;

    /// <summary>The kind of site a person can give an event of <paramref name="type"/>, or null for one that puts nothing in.</summary>
    public static SitePlacementKind? KindInsertedBy(DeviceEventType type) =>
        Of(type) is { Role: not SiteEventRole.End } of ? of.Kind : null;

    /// <summary>The kind of site a tracker of <paramref name="category"/> follows, or null for one that follows none.</summary>
    public static SitePlacementKind? KindFollowedBy(TrackerCategory category) => category switch
    {
        TrackerCategory.Sensor => SitePlacementKind.Sensor,
        TrackerCategory.Cannula or TrackerCategory.Pod => SitePlacementKind.InfusionSite,
        _ => null,
    };

    /// <summary>The events about sites of <paramref name="kind"/>.</summary>
    public static IReadOnlyList<DeviceEventType> About(SitePlacementKind kind) =>
        [.. Roles.Where(r => r.Value.Kind == kind).Select(r => r.Key)];
}

/// <summary>A device event as <see cref="SiteWear"/> reads it.</summary>
public sealed record SiteWearEvent(Guid Id, DateTime At, DeviceEventType Type, Guid? PatientDeviceId);

/// <summary>A placement as <see cref="SiteWear"/> reads it, and settles its end and its source.</summary>
public sealed class WornSite
{
    public required Guid Id { get; init; }

    public required DateTime PlacedAt { get; init; }

    public Guid? PatientDeviceId { get; init; }

    /// <summary>The event that placed it, or the change that took it over.</summary>
    public Guid? DeviceEventId { get; set; }

    /// <summary>Whether <see cref="DeviceEventId"/> is a change that took it over, which is worked out anew.</summary>
    public bool TakenOver { get; set; }

    /// <summary>The end, kept as it is when <see cref="EndSetByUser"/>, and else worked out anew.</summary>
    public DateTime? RemovedAt { get; set; }

    public bool EndSetByUser { get; init; }

    public Guid? ClosedByDeviceEventId { get; set; }

    /// <summary>
    /// Whether it was recorded for a tracker run, so it was worn from the start of that run and was not put in for a
    /// later change.
    /// </summary>
    public bool HasRun { get; init; }

    /// <summary>When a person ended the tracker run the placement belongs to, which takes the site out too.</summary>
    public DateTime? RunEndedAt { get; set; }

    internal bool IsWornAt(DateTime at) => PlacedAt <= at && (RemovedAt is not { } removed || removed > at);
}

/// <summary>
/// When each worn infusion set, pod or sensor came out, worked out from the device events of its kind in the order
/// they happened, so the answer does not depend on the order they arrived in.
/// </summary>
/// <remarks>
/// A placement never closes another: a sensor put in a day before it is started, and two sensors worn at once, are
/// both worn. Events and placements that name different devices have nothing to do with each other. When either names
/// none, the event is about the placement only if no other of its kind is worn then.
/// </remarks>
public static class SiteWear
{
    /// <summary>
    /// How long after a change another type of change is a second record of it, as when AAPS sends a site change
    /// and the pump's connector a cannula change, and a site recorded with no event is the one that change put in.
    /// </summary>
    public static readonly TimeSpan SameChange = TimeSpan.FromHours(2);

    /// <summary>How long before a change a placement with no event can have been put in and still be the one it is about.</summary>
    public static readonly TimeSpan TakenOverWithin = TimeSpan.FromHours(48);

    /// <summary>
    /// How far before the first instant to settle the events have to reach, so that a second record of a change
    /// just before it is known to be one.
    /// </summary>
    public static readonly TimeSpan LeadIn = TimeSpan.FromDays(1);

    /// <summary>
    /// Sets the end and the source of each of <paramref name="worn"/> from <paramref name="events"/>.
    /// </summary>
    /// <param name="worn">The placements of one kind that were worn at <paramref name="from"/> or put in later.</param>
    /// <param name="events">The events about that kind from <see cref="LeadIn"/> before <paramref name="from"/> on.</param>
    /// <param name="from">
    /// Nothing before this changes: a placement that came out earlier is not in <paramref name="worn"/>. It is
    /// <see cref="SameChange"/> before what was written, since a site can be recorded that long after its change.
    /// </param>
    /// <param name="placing">The events that have a live placement, one that came out before <paramref name="from"/> too.</param>
    /// <param name="runEndOf">When a person ended the tracker run that a change started, or null when there is none or it goes on.</param>
    /// <param name="lifeOf">The rated life of a sensor of a device with its grace period, or null when it is not known.</param>
    public static void Settle(
        IReadOnlyList<WornSite> worn, IEnumerable<SiteWearEvent> events, DateTime from, IReadOnlySet<Guid> placing,
        Func<Guid, DateTime?> runEndOf, Func<Guid?, TimeSpan?> lifeOf)
    {
        foreach (var site in worn.Where(s => !s.EndSetByUser))
            (site.RemovedAt, site.ClosedByDeviceEventId) = (null, null);

        var types = new Dictionary<Guid, (DeviceEventType Type, DateTime At)>();
        var timeline = events.OrderBy(e => e.At).ThenBy(e => e.Id).ToList();
        var known = new List<Change>();
        var changes = new List<SiteWearEvent>();
        foreach (var e in timeline)
        {
            types[e.Id] = (e.Type, e.At);
            if (SiteEvents.Of(e.Type)?.Role is SiteEventRole.Change && !IsRepeat(known, e))
                changes.Add(e);
        }

        var isNew = changes.Select(c => c.Id).ToHashSet();
        var given = placing.ToHashSet();
        foreach (var site in worn.Where(s => s.TakenOver && s.DeviceEventId is { } id && types.TryGetValue(id, out var taker) && taker.At >= from))
        {
            given.Remove(site.DeviceEventId!.Value);
            (site.DeviceEventId, site.TakenOver) = (null, false);
            if (!site.HasRun)
                site.RunEndedAt = null;
        }

        foreach (var deviceEvent in timeline)
        {
            var at = deviceEvent.At;
            EndWithRuns(worn, from, at);
            var role = SiteEvents.Of(deviceEvent.Type)?.Role;
            if (at < from || role is null || role is SiteEventRole.Change && !isNew.Contains(deviceEvent.Id))
                continue;

            if (role is SiteEventRole.Change && !given.Contains(deviceEvent.Id))
                TakeOver(worn, deviceEvent, changes, types, runEndOf);

            var others = worn.Where(s => s.DeviceEventId != deviceEvent.Id && s.PlacedAt < at && s.IsWornAt(at)
                && !(role is SiteEventRole.Change && IsOfSameChange(s, deviceEvent, types))
                && !(role is SiteEventRole.End && IsForNextChange(s, at, worn))).ToList();
            foreach (var site in others.Where(s => IsAbout(deviceEvent, s, others.Count)).ToList())
            {
                if (site.EndSetByUser)
                    continue;
                if (role is SiteEventRole.Start
                    && !(lifeOf(site.PatientDeviceId ?? deviceEvent.PatientDeviceId) is { } life && at > site.PlacedAt + life))
                    continue;

                (site.RemovedAt, site.ClosedByDeviceEventId) = (at, deviceEvent.Id);
            }
        }

        EndWithRuns(worn, from, DateTime.MaxValue);
    }

    /// <summary>Takes out each site whose run a person ended before <paramref name="until"/>.</summary>
    private static void EndWithRuns(IReadOnlyList<WornSite> worn, DateTime from, DateTime until)
    {
        foreach (var site in worn)
        {
            if (site is { RunEndedAt: { } at, EndSetByUser: false } && at >= from && at < until && site.PlacedAt < at && site.IsWornAt(at))
                site.RemovedAt = at;
        }
    }

    private static bool IsAbout(SiteWearEvent deviceEvent, WornSite site, int wornCount) =>
        deviceEvent.PatientDeviceId is { } device && site.PatientDeviceId is { } worn ? device == worn : wornCount == 1;

    /// <summary>
    /// Gives the change the placement no event placed that is nearest to it: one put in before it, or one recorded
    /// just after it and before the next change. One that was recorded for a tracker run is only taken by a record of
    /// the change that the run started with.
    /// </summary>
    /// <remarks>
    /// A stop just before the change ends a soaked sensor when the one it was about has no site to end, so the change
    /// takes that end back. A pod is not soaked, so one that was deactivated came out.
    /// </remarks>
    private static void TakeOver(
        IReadOnlyList<WornSite> worn, SiteWearEvent change, IReadOnlyList<SiteWearEvent> changes,
        Dictionary<Guid, (DeviceEventType Type, DateTime At)> types, Func<Guid, DateTime?> runEndOf)
    {
        var free = worn.Where(s => s.DeviceEventId is null).ToList();
        var before = free.Where(s => s.PlacedAt >= change.At - (s.HasRun ? SameChange : TakenOverWithin) && s.IsWornAt(change.At)).ToList();
        var after = free.Where(s => s.PlacedAt > change.At && s.PlacedAt <= change.At + SameChange
            && !changes.Any(c => c.At > change.At && c.At <= s.PlacedAt && MayBeOfOneDevice(c.PatientDeviceId, s.PatientDeviceId))).ToList();
        var taken = before.Where(s => IsAbout(change, s, before.Count))
            .Concat(after.Where(s => IsAbout(change, s, after.Count)))
            .MinBy(s => (s.PlacedAt - change.At).Duration());
        if (taken is null)
        {
            var stopped = free.Where(s => s.PlacedAt >= change.At - TakenOverWithin && IsStoppedFor(s)).ToList();
            taken = stopped.Where(s => IsAbout(change, s, stopped.Count)).MaxBy(s => s.PlacedAt);
            if (taken is null)
                return;
            (taken.RemovedAt, taken.ClosedByDeviceEventId) = (null, null);
        }

        (taken.DeviceEventId, taken.TakenOver) = (change.Id, true);
        if (!taken.HasRun)
            taken.RunEndedAt = runEndOf(change.Id) is { } end && end > change.At ? end : null;

        bool IsStoppedFor(WornSite site) =>
            SiteEvents.Of(change.Type)?.Kind is SitePlacementKind.Sensor && site is { HasRun: false, ClosedByDeviceEventId: { } closer }
            && types.TryGetValue(closer, out var end) && SiteEvents.Of(end.Type)?.Role is SiteEventRole.End
            && end.At <= change.At && change.At - end.At <= SameChange;
    }

    /// <summary>
    /// Whether <paramref name="site"/> was put in for the change that is still to come, and the end at
    /// <paramref name="at"/> is that of the one worn before it: a sensor is stopped just before the soaked one starts.
    /// </summary>
    private static bool IsForNextChange(WornSite site, DateTime at, IReadOnlyList<WornSite> worn) =>
        site is { DeviceEventId: null, HasRun: false } && site.PlacedAt >= at - TakenOverWithin
        && worn.Any(s => s.PlacedAt < site.PlacedAt && MayBeOfOneDevice(s.PatientDeviceId, site.PatientDeviceId)
            && (s.RemovedAt is not { } removed || removed >= at - SameChange));

    private static bool MayBeOfOneDevice(Guid? one, Guid? other) => one is null || other is null || one == other;

    /// <summary>
    /// Whether another type of record of the change that put <paramref name="site"/> in is <paramref name="change"/>:
    /// a sensor start that comes just before its sensor change.
    /// </summary>
    private static bool IsOfSameChange(
        WornSite site, SiteWearEvent change, Dictionary<Guid, (DeviceEventType Type, DateTime At)> types) =>
        site.DeviceEventId is { } source && types.TryGetValue(source, out var placed)
        && placed.Type != change.Type && change.At - placed.At <= SameChange;

    /// <summary>
    /// Whether <paramref name="change"/> is another record of a change already in <paramref name="changes"/>. A type
    /// that change already has a record of is a new change: a set that failed is replaced within minutes.
    /// </summary>
    private static bool IsRepeat(List<Change> changes, SiteWearEvent change)
    {
        var latest = changes.FindLast(c => MayBeOfOneDevice(c.PatientDeviceId, change.PatientDeviceId));
        if (latest is not null && change.At - latest.At <= SameChange && latest.Types.Add(change.Type))
            return true;

        changes.Add(new Change(change.At, change.PatientDeviceId, [change.Type]));
        return false;
    }

    private sealed record Change(DateTime At, Guid? PatientDeviceId, HashSet<DeviceEventType> Types);
}
