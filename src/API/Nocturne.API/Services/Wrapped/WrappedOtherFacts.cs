using System.Collections.Frozen;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>A minute-average heart rate as the story counts it.</summary>
public readonly record struct WrappedHeartMinute(long Mills, double Bpm);

/// <summary>An acknowledged alert: when it started, when and by whom it was acknowledged.</summary>
public readonly record struct WrappedAcknowledgement(DateTime StartedAt, DateTime AcknowledgedAt, string? AcknowledgedBy);

/// <summary>
/// The facts of the story that come from sources other than glucose and therapy: steps, heart rate, sleep, travel,
/// the people with access and the devices. Pure: the reads are <see cref="WrappedDataReader"/>'s.
/// </summary>
public static class WrappedOtherFacts
{
    /// <summary>Each reading counts as a sheet one millimetre thick.</summary>
    public const double MetresPerReading = 0.001;

    public const double MetresPerStep = 0.75;

    /// <summary>Days with a step record (or a heart rate) the steps (or heartbeats) slide needs.</summary>
    public const int MinimumTrackedDays = 30;

    /// <summary>Main sleeps the typical sleep window is read from.</summary>
    public const int MinimumSleeps = 14;

    /// <summary>Most people listed on the crew slide.</summary>
    public const int MaxCrew = 8;

    /// <summary>Most devices listed on the lineup slide.</summary>
    public const int MaxDevices = 8;

    /// <summary>A sleep start before this local minute is read as after midnight, past the previous evening.</summary>
    private const int SleepDayTurnMinute = 12 * 60;

    private const int MinutesPerDay = 24 * 60;

    /// <summary>Heights in metres. Monuments are measured to their tip, the Statue of Liberty with its pedestal.</summary>
    public static readonly IReadOnlyList<(WrappedLandmark Landmark, double Metres)> Landmarks =
    [
        (WrappedLandmark.BasketballHoop, 3.05),
        (WrappedLandmark.LondonBus, 4.4),
        (WrappedLandmark.Giraffe, 5.5),
        (WrappedLandmark.ChristTheRedeemer, 38),
        (WrappedLandmark.NiagaraFalls, 51),
        (WrappedLandmark.LeaningTowerOfPisa, 56),
        (WrappedLandmark.TajMahal, 73),
        (WrappedLandmark.StatueOfLiberty, 93),
        (WrappedLandmark.BigBen, 96),
        (WrappedLandmark.SydneyHarbourBridge, 134),
        (WrappedLandmark.GreatPyramid, 139),
        (WrappedLandmark.WashingtonMonument, 169),
        (WrappedLandmark.EiffelTower, 330),
        (WrappedLandmark.EmpireStateBuilding, 443),
        (WrappedLandmark.BurjKhalifa, 828),
    ];

    /// <summary>Route lengths in kilometres, by road or trail.</summary>
    public static readonly IReadOnlyDictionary<WrappedRoute, int> RouteKm = new Dictionary<WrappedRoute, int>
    {
        [WrappedRoute.Marathon] = 42,
        [WrappedRoute.SydneyToCanberra] = 290,
        [WrappedRoute.SydneyToMelbourne] = 880,
        [WrappedRoute.SydneyToBrisbane] = 920,
        [WrappedRoute.SydneyToCairns] = 2420,
        [WrappedRoute.PerthToSydney] = 3930,
        [WrappedRoute.AucklandToWellington] = 640,
        [WrappedRoute.CapeReingaToBluff] = 3000,
        [WrappedRoute.LondonToBrighton] = 87,
        [WrappedRoute.LondonToEdinburgh] = 650,
        [WrappedRoute.LandsEndToJohnOGroats] = 1400,
        [WrappedRoute.CaminoFrances] = 780,
        [WrappedRoute.ParisToRome] = 1420,
        [WrappedRoute.LisbonToBerlin] = 2800,
        [WrappedRoute.NewYorkToBoston] = 350,
        [WrappedRoute.NewYorkToChicago] = 1270,
        [WrappedRoute.AppalachianTrail] = 3500,
        [WrappedRoute.NewYorkToLosAngeles] = 4500,
        [WrappedRoute.TorontoToMontreal] = 540,
        [WrappedRoute.TorontoToVancouver] = 4400,
        [WrappedRoute.TokyoToOsaka] = 500,
        [WrappedRoute.ShikokuPilgrimage] = 1200,
        [WrappedRoute.SeoulToBusan] = 400,
    };

    private static readonly WrappedRoute[] WorldRoutes =
        [WrappedRoute.Marathon, WrappedRoute.CaminoFrances, WrappedRoute.ParisToRome, WrappedRoute.LisbonToBerlin];

    /// <summary>The routes of each region (ISO 3166 country code); any other region gets <see cref="WorldRoutes"/>.</summary>
    private static readonly IReadOnlyDictionary<string, WrappedRoute[]> RegionRoutes =
        new Dictionary<string, WrappedRoute[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["AU"] = [WrappedRoute.Marathon, WrappedRoute.SydneyToCanberra, WrappedRoute.SydneyToMelbourne, WrappedRoute.SydneyToBrisbane, WrappedRoute.SydneyToCairns, WrappedRoute.PerthToSydney],
            ["NZ"] = [WrappedRoute.Marathon, WrappedRoute.AucklandToWellington, WrappedRoute.CapeReingaToBluff],
            ["GB"] = [WrappedRoute.Marathon, WrappedRoute.LondonToBrighton, WrappedRoute.LondonToEdinburgh, WrappedRoute.LandsEndToJohnOGroats],
            ["IE"] = [WrappedRoute.Marathon, WrappedRoute.LondonToBrighton, WrappedRoute.LondonToEdinburgh, WrappedRoute.LandsEndToJohnOGroats],
            ["US"] = [WrappedRoute.Marathon, WrappedRoute.NewYorkToBoston, WrappedRoute.NewYorkToChicago, WrappedRoute.AppalachianTrail, WrappedRoute.NewYorkToLosAngeles],
            ["CA"] = [WrappedRoute.Marathon, WrappedRoute.TorontoToMontreal, WrappedRoute.TorontoToVancouver],
            ["JP"] = [WrappedRoute.Marathon, WrappedRoute.TokyoToOsaka, WrappedRoute.ShikokuPilgrimage],
            ["KR"] = [WrappedRoute.Marathon, WrappedRoute.SeoulToBusan],
        };

    /// <summary>Zone id prefixes to a region, for a person who set no region format; the first match wins.</summary>
    private static readonly (string Prefix, string Region)[] ZoneRegions =
    [
        ("Australia/", "AU"),
        ("Pacific/Auckland", "NZ"),
        ("Pacific/Chatham", "NZ"),
        ("Europe/London", "GB"),
        ("Europe/Belfast", "GB"),
        ("Europe/Dublin", "IE"),
        ("America/Toronto", "CA"),
        ("America/Vancouver", "CA"),
        ("America/Montreal", "CA"),
        ("America/Edmonton", "CA"),
        ("America/Winnipeg", "CA"),
        ("America/Halifax", "CA"),
        ("America/St_Johns", "CA"),
        ("America/Regina", "CA"),
        ("America/New_York", "US"),
        ("America/Chicago", "US"),
        ("America/Denver", "US"),
        ("America/Los_Angeles", "US"),
        ("America/Phoenix", "US"),
        ("America/Anchorage", "US"),
        ("America/Detroit", "US"),
        ("America/Boise", "US"),
        ("America/Indiana/", "US"),
        ("America/Kentucky/", "US"),
        ("Pacific/Honolulu", "US"),
        ("Asia/Tokyo", "JP"),
        ("Asia/Seoul", "KR"),
    ];

    /// <summary>The readings stacked as sheets, against the tallest landmark they reach; null below the shortest.</summary>
    public static WrappedTowerPayload? Tower(int readings)
    {
        var metres = readings * MetresPerReading;
        var reached = Landmarks.LastOrDefault(l => l.Metres <= metres);
        return reached == default
            ? null
            : new WrappedTowerPayload(readings, ScaledRounding.Round(metres, 1), reached.Landmark, reached.Metres);
    }

    /// <summary>
    /// The year's steps against the longest route of the region they cover; null with step records on fewer than
    /// <see cref="MinimumTrackedDays"/> days, or too few steps for any route.
    /// </summary>
    /// <remarks><paramref name="region"/>: an ISO 3166 country code, or null to read the region off <paramref name="zone"/>.</remarks>
    public static WrappedStepsPayload? Steps(
        IEnumerable<WrappedStepSample> steps, WrappedWindow window, TimeZoneInfo zone, string? region)
    {
        var daily = DailySteps(steps, window, zone);
        if (daily.Count(d => d.HasValue) < MinimumTrackedDays)
            return null;

        var total = (long)Math.Round(daily.Sum(d => d ?? 0), MidpointRounding.AwayFromZero);
        var km = (int)Math.Floor(total * MetresPerStep / 1000);
        var routes = RoutesFor(region ?? RegionOf(zone.Id));
        var covered = routes.Where(r => RouteKm[r] <= km).OrderBy(r => RouteKm[r]).ToList();
        if (covered.Count == 0)
            return null;
        var route = covered[^1];
        return new WrappedStepsPayload(
            total,
            km,
            route,
            RouteKm[route],
            Rounded(daily));
    }

    /// <summary>The steps of each day of the window, null for a day with no step record.</summary>
    public static double?[] DailySteps(IEnumerable<WrappedStepSample> steps, WrappedWindow window, TimeZoneInfo zone)
    {
        var daily = new double?[window.DayCount];
        foreach (var step in steps)
        {
            if (DayOf(step.Mills, window, zone) is { } day)
                daily[day] = (daily[day] ?? 0) + step.Steps;
        }
        return daily;
    }

    public static IReadOnlyList<int?> Rounded(IEnumerable<double?> daily) =>
        [.. daily.Select(d => d is { } v ? (int?)Math.Round(v, MidpointRounding.AwayFromZero) : null)];

    /// <summary>
    /// The longest route of no region that <paramref name="km"/> covers, for a public link, whose route may not name
    /// the person's country. Every region's routes start at the marathon, so one is always covered.
    /// </summary>
    public static WrappedRoute WorldRoute(int km) =>
        WorldRoutes.Where(r => RouteKm[r] <= km).DefaultIfEmpty(WrappedRoute.Marathon).MaxBy(r => RouteKm[r]);

    /// <summary>The routes of <paramref name="region"/>, shortest first.</summary>
    public static IReadOnlyList<WrappedRoute> RoutesFor(string? region) =>
        region is not null && RegionRoutes.TryGetValue(region, out var routes) ? routes : WorldRoutes;

    /// <summary>The country of a region format such as <c>en-AU</c>; null for a bare language such as <c>fr</c>.</summary>
    public static string? RegionOfFormat(string? regionFormat)
    {
        if (string.IsNullOrWhiteSpace(regionFormat))
            return null;
        var tags = regionFormat.Split('-', '_');
        if (tags.Length < 2)
            return null;
        var last = tags[^1];
        return last.Length == 2 && last.All(char.IsLetter) ? last.ToUpperInvariant() : null;
    }

    /// <summary>The region a zone id places the person in, or null.</summary>
    public static string? RegionOf(string? zoneId)
    {
        var iana = zoneId is null ? null : TimeZoneHelper.ToIanaIdOrNull(zoneId) ?? zoneId;
        return iana is null
            ? null
            : ZoneRegions.FirstOrDefault(z => iana.StartsWith(z.Prefix, StringComparison.Ordinal)).Region;
    }

    /// <summary>
    /// The zones the person spent the window's days in, from their timezone timeline: a day is in the zone in effect at
    /// its local noon in <paramref name="zone"/>. A day counts as away only when that zone's UTC offset then differs
    /// from home's, so an alias or a fixed offset an uploader sends for home is not a trip. Home is
    /// <paramref name="zone"/>, unless another zone held more days. Null with fewer than two zones.
    /// </summary>
    /// <remarks><paramref name="timeline"/>: entries in any order; a day before the first is in <paramref name="zone"/>.</remarks>
    public static WrappedTimeZonesPayload? TimeZones(
        IEnumerable<TimezoneTimelineEntry> timeline, WrappedWindow window, TimeZoneInfo zone)
    {
        var entries = timeline
            .Select(e => (From: DateTime.SpecifyKind(e.EffectiveFrom, DateTimeKind.Utc), Zone: Iana(e.Timezone)))
            .Where(e => e.Zone is not null)
            .OrderBy(e => e.From)
            .ToList();
        var fallback = Iana(zone.Id) ?? zone.Id;
        var days = new string[window.DayCount];
        var noons = new DateTime[window.DayCount];
        for (var d = 0; d < days.Length; d++)
        {
            noons[d] = TimeZoneHelper.ConvertTimeToUtc(window.DateOf(d).ToDateTime(new TimeOnly(12, 0)), zone);
            var current = entries.LastOrDefault(e => e.From <= noons[d]);
            days[d] = current.Zone ?? fallback;
        }

        if (days.Length == 0)
            return null;
        FoldInto(fallback);
        var home = Counts().OrderByDescending(c => c.Value).ThenBy(c => c.Key == fallback ? 0 : 1)
            .ThenBy(c => c.Key, StringComparer.Ordinal).First().Key;
        FoldInto(home);
        var counts = Counts();
        if (counts.Count < 2)
            return null;

        var zones = counts.Keys
            .Select(z => new WrappedZone(z, OffsetMinutes(z, window.DateOf(Array.IndexOf(days, z)))))
            .OrderBy(z => z.OffsetMinutes)
            .ThenBy(z => z.Zone, StringComparer.Ordinal)
            .ToList();
        var trips = new List<WrappedTrip>();
        for (var d = 0; d < days.Length; d++)
        {
            if (days[d] == home)
                continue;
            var end = d;
            while (end + 1 < days.Length && days[end + 1] == days[d])
                end++;
            trips.Add(new WrappedTrip(days[d], d, end));
            d = end;
        }
        return new WrappedTimeZonesPayload(counts.Count, home, zones, trips);

        Dictionary<string, int> Counts() =>
            days.GroupBy(z => z, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        void FoldInto(string target)
        {
            for (var d = 0; d < days.Length; d++)
            {
                if (days[d] != target && OffsetMinutesAt(days[d], noons[d]) == OffsetMinutesAt(target, noons[d]))
                    days[d] = target;
            }
        }
    }

    private static string? Iana(string? zoneId) =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(zoneId, out var tz) ? TimeZoneHelper.ToIanaIdOrNull(tz.Id) ?? tz.Id : null;

    private static int OffsetMinutes(string zoneId, DateOnly date) =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(zoneId, out var tz)
            ? (int)tz.GetUtcOffset(date.ToDateTime(new TimeOnly(12, 0))).TotalMinutes
            : 0;

    private static int? OffsetMinutesAt(string zoneId, DateTime utc) =>
        TimeZoneHelper.TryGetTimeZoneInfoFromId(zoneId, out var tz) ? (int)tz.GetUtcOffset(utc).TotalMinutes : null;

    /// <summary>
    /// The heart's beats over the window: each minute average stands for one minute of beats, shared over the glucose
    /// readings of the hours with a heart rate (<see cref="ReadingsInHours"/>), so a watch worn for part of the year is
    /// not divided by the whole year's readings. Null with a heart rate on fewer than <see cref="MinimumTrackedDays"/>
    /// days, or no readings to divide by.
    /// </summary>
    public static WrappedHeartbeatsPayload? Heartbeats(double beats, int daysWithHeartRate, int readings)
    {
        if (daysWithHeartRate < MinimumTrackedDays || readings <= 0 || beats <= 0)
            return null;
        var total = (long)Math.Round(beats, MidpointRounding.AwayFromZero);
        return new WrappedHeartbeatsPayload(total, (int)Math.Round(beats / readings, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// How many of <paramref name="readingMills"/> fall in <c>[fromMills, toMills)</c> and in one of
    /// <paramref name="hours"/> (<see cref="HeartbeatTally.Hours"/>).
    /// </summary>
    public static int ReadingsInHours(IEnumerable<long> readingMills, IReadOnlySet<long> hours, long fromMills, long toMills) =>
        readingMills.Count(m => m >= fromMills && m < toMills && hours.Contains(HourOf(m)));

    private static long HourOf(long mills) => Math.DivRem(mills, HourMs, out var rest) - (rest < 0 ? 1 : 0);

    private const long HourMs = 3_600_000;

    /// <summary>Adds the minute averages up as they are read, so a year of them is never held at once.</summary>
    public sealed class HeartbeatTally(WrappedWindow window, TimeZoneInfo zone)
    {
        private readonly HashSet<int> _days = [];
        private readonly HashSet<long> _hours = [];

        public double Beats { get; private set; }

        public int Days => _days.Count;

        /// <summary>The UTC hours, as hours since the Unix epoch, with a minute average.</summary>
        public IReadOnlySet<long> Hours => _hours;

        public void Add(WrappedHeartMinute minute)
        {
            if (minute.Bpm <= 0 || DayOf(minute.Mills, window, zone) is not { } day)
                return;
            Beats += minute.Bpm;
            _days.Add(day);
            _hours.Add(HourOf(minute.Mills));
        }
    }

    /// <summary>The window's compression lows the detector found and the person did not dismiss; null for none.</summary>
    public static WrappedCountPayload? Compression(IEnumerable<CompressionLowSuggestion> suggestions, long fromMills, long toMills)
    {
        var count = suggestions.Count(s =>
            s.Status != CompressionLowStatus.Dismissed && s.StartMills >= fromMills && s.StartMills < toMills);
        return count > 0 ? new WrappedCountPayload(count) : null;
    }

    /// <summary>
    /// The typical sleep window: the median local start and end of the main sleeps, a start before noon read as after
    /// midnight. Null with fewer than <see cref="MinimumSleeps"/>.
    /// </summary>
    public static WrappedSleepWindow? SleepWindow(IEnumerable<SleepSession> sessions, TimeZoneInfo zone)
    {
        var main = sessions
            .Where(s => s.IsMainSleep ?? s.Type == SleepSessionType.Overnight)
            .Where(s => s.EndTime > s.StartTime)
            .ToList();
        if (main.Count < MinimumSleeps)
            return null;

        int LocalMinute(DateTime utc)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
            return local.Hour * 60 + local.Minute;
        }
        var starts = main.Select(s => LocalMinute(s.StartTime)).Select(m => m < SleepDayTurnMinute ? m + MinutesPerDay : m);
        var ends = main.Select(s => LocalMinute(s.EndTime));
        return new WrappedSleepWindow(MedianMinute(starts) % MinutesPerDay, MedianMinute(ends));
    }

    private static int MedianMinute(IEnumerable<int> minutes)
    {
        var sorted = minutes.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    /// <summary>
    /// The people with access other than the owners, by when they joined (the first <see cref="MaxCrew"/> named, all
    /// counted), and the one among them who acknowledged the most alerts. Null when no one else has access. A membership whose access has ended is still listed: the
    /// person was part of the year.
    /// </summary>
    /// <remarks><paramref name="acknowledgements"/>: the alerts acknowledged in the window; null when the caller may not read alerts.</remarks>
    public static WrappedCrewPayload? Crew(
        IEnumerable<TenantMemberRecord> members, IReadOnlyList<WrappedAcknowledgement>? acknowledgements)
    {
        var people = members
            .Where(m => m.SubjectIsActive && !m.IsSystemSubject && !m.IsDemoSubject)
            .Where(m => !m.Roles.Any(r => r.Slug == RoleSeeds.Owner))
            .OrderBy(m => m.SysCreatedAt)
            .Select(m => (Member: m, Name: NameOf(m)))
            .Where(p => p.Name is not null)
            .DistinctBy(p => p.Name!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (people.Count == 0)
            return null;

        var acks = acknowledgements ?? [];
        WrappedAlertHero? hero = null;
        foreach (var (member, name) in people)
        {
            var handles = new[] { member.Label, member.SubjectName, member.SubjectUsername, member.Username }
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var theirs = acks.Where(a => a.AcknowledgedBy is { } by && handles.Contains(by.Trim())).ToList();
            if (theirs.Count == 0)
                continue;
            var seconds = theirs.Select(a => Math.Max(0, (a.AcknowledgedAt - a.StartedAt).TotalSeconds)).Order().ToArray();
            var median = seconds.Length % 2 == 1
                ? seconds[seconds.Length / 2]
                : (seconds[seconds.Length / 2 - 1] + seconds[seconds.Length / 2]) / 2;
            var candidate = new WrappedAlertHero(name!, theirs.Count, (int)Math.Round(median, MidpointRounding.AwayFromZero));
            if (hero is null || candidate.Times > hero.Times || (candidate.Times == hero.Times && candidate.MedianSeconds < hero.MedianSeconds))
                hero = candidate;
        }
        return new WrappedCrewPayload([.. people.Take(MaxCrew).Select(p => new WrappedPerson(p.Name!))], people.Count, acks.Count, hero);
    }

    /// <summary>The member's name as the app shows it: their label, else their name, else their username.</summary>
    public static string? NameOf(TenantMemberRecord member) =>
        new[] { member.Label, member.SubjectName, member.SubjectUsername, member.Username }
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))?.Trim();

    /// <summary>
    /// The connectors that copy records another server or service already holds. A stream described under one of their
    /// names (category <c>connector</c>) carried no device of its own, so it stands for that server, not for the
    /// person's kit.
    /// </summary>
    private static readonly FrozenSet<string> RelayDataSources = FrozenSet.Create(
        DataSources.NightscoutConnector,
        DataSources.NocturneRemoteConnector,
        DataSources.TidepoolConnector,
        DataSources.GlookoConnector);

    /// <summary>Whether a stream described as <paramref name="info"/> is named by a relay connector.</summary>
    public static bool IsRelay(DataSourceInfo info) =>
        info.Category == "connector" && RelayDataSources.Contains(info.SourceType);

    /// <summary>
    /// <paramref name="buckets"/> with each of <paramref name="credits"/> moved: its count taken off the stream it names
    /// and added to the one it is credited to, so a reading is counted once.
    /// </summary>
    public static IEnumerable<WriterBucket> WithCredits(IEnumerable<WriterBucket> buckets, IEnumerable<DuplicateCredit> credits) =>
        buckets.Concat(credits.SelectMany(c => new[]
        {
            new WriterBucket(c.DataType, null, c.FromDataSource, c.FromDevice, -c.Count, -c.CountLast24Hours, default, default),
            new WriterBucket(c.DataType, null, c.ToDataSource, c.ToDevice, c.Count, c.CountLast24Hours, default, default),
        }));

    /// <summary>
    /// The records of one kind (a <see cref="SourceDataTypes"/> name) a device or app sent, and what it is, and
    /// whether it is a relay (<see cref="IsRelay"/>), which <see cref="Lineup"/> reads.
    /// </summary>
    public readonly record struct SourceSeen(string Name, string Category, string DataType, long Records, bool Relay = false);

    /// <summary>
    /// The least share, in percent, of the window's records of its main kind that puts a device in the lineup. A
    /// phone that filled a gap for a day, or a pump tried for a week, sent records but was not part of the year's
    /// setup. The share is of its main kind, the one it sent the most records of, since a kind with few records a
    /// year (BG checks, notes) would let one record pass.
    /// </summary>
    public const int LineupMinSharePercent = 5;

    /// <summary>
    /// The devices and apps that sent data in the window, CGM first, then pumps, AID apps and the rest, the busiest
    /// in the window first within each; and the date of the first reading Nocturne holds. Null when there is neither.
    /// </summary>
    /// <remarks>
    /// <paramref name="sources"/>: each with its records of one kind in the window and the category the data-source
    /// catalogue gives it (<c>cgm</c>, <c>pump</c>, <c>aid-system</c>, ...). An <c>unknown</c> source is named by the
    /// raw device string its uploader sent, which may name a person or a phone, so it is left out, as demo data and
    /// relays are. A device is shown once the streams of its name hold <see cref="LineupMinSharePercent"/> of the
    /// records of their main kind, every source's records of that kind counted.
    /// </remarks>
    public static WrappedLineupPayload? Lineup(IEnumerable<SourceSeen> sources, DateOnly? since)
    {
        var seen = sources.Where(s => s.Records > 0).ToList();
        var recordsOfKind = seen.GroupBy(s => s.DataType).ToDictionary(g => g.Key, g => g.Sum(s => s.Records));
        var devices = seen
            .Where(s => !s.Relay && !string.IsNullOrWhiteSpace(s.Name) && s.Category is not ("demo" or "unknown"))
            .GroupBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => HoldsLineupShare(g, recordsOfKind))
            .Select(g => (Device: new WrappedDevice(g.First().Name.Trim(), KindOf(g.Select(s => s.Category))), Records: g.Sum(s => s.Records)))
            .OrderBy(d => d.Device.Kind)
            .ThenByDescending(d => d.Records)
            .ThenBy(d => d.Device.Name, StringComparer.Ordinal)
            .Take(MaxDevices)
            .Select(d => d.Device)
            .ToList();
        return devices.Count == 0 && since is null ? null : new WrappedLineupPayload(devices, since);
    }

    private static bool HoldsLineupShare(IEnumerable<SourceSeen> device, IReadOnlyDictionary<string, long> recordsOfKind)
    {
        var main = device.GroupBy(s => s.DataType)
            .Select(kind => (Kind: kind.Key, Records: kind.Sum(s => s.Records)))
            .OrderByDescending(kind => kind.Records)
            .ThenBy(kind => kind.Kind, StringComparer.Ordinal)
            .First();
        return main.Records * 100 >= recordsOfKind[main.Kind] * LineupMinSharePercent;
    }

    private static WrappedDeviceKind KindOf(IEnumerable<string> categories)
    {
        var kinds = categories.Select(c => c switch
        {
            "cgm" => WrappedDeviceKind.Cgm,
            "pump" => WrappedDeviceKind.Pump,
            "aid-system" => WrappedDeviceKind.AidApp,
            _ => WrappedDeviceKind.Other,
        });
        return kinds.Min();
    }

    /// <summary>The window's day index of an instant, or null outside the window.</summary>
    public static int? DayOf(long mills, WrappedWindow window, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime, zone);
        var day = DateOnly.FromDateTime(local).DayNumber - window.From.DayNumber;
        return day >= 0 && day < window.DayCount ? day : null;
    }
}
