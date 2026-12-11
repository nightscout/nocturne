using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Connectors;
using Nocturne.Core.Clinical.Devices;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// Which sources the caller may read, by their read scopes. A story is computed only from what its caller may
/// read, and its cache key names this (<see cref="Key"/>), since <c>ITenantCache</c> shares a partition across
/// scopes.
/// </summary>
/// <remarks>
/// <paramref name="Members"/>: the caller has an account and may list the members, as the members list requires
/// (<see cref="MemberListingScopes"/>; an owner holds them all), so may see who else has access and who acknowledged
/// an alert.
/// </remarks>
public sealed record WrappedAccess(
    bool Glucose,
    bool Treatments,
    bool Devices,
    bool Steps,
    bool HeartRate,
    bool Sleep,
    bool Alerts,
    bool Therapy,
    bool Members)
{
    /// <summary>The scopes any one of which lets a caller list the tenant's members.</summary>
    public static readonly IReadOnlyList<string> MemberListingScopes = [Scope.MembersInvite, Scope.MembersManage, Scope.SharingManage];

    public static WrappedAccess Of(IReadOnlySet<string> scopes, bool hasAccount) => new(
        Scope.Satisfies(scopes, Scope.GlucoseRead),
        Scope.Satisfies(scopes, Scope.TreatmentsRead),
        Scope.Satisfies(scopes, Scope.DevicesRead),
        Scope.Satisfies(scopes, Scope.StepCountRead),
        Scope.Satisfies(scopes, Scope.HeartRateRead),
        Scope.Satisfies(scopes, Scope.SleepRead),
        Scope.Satisfies(scopes, Scope.AlertsRead),
        Scope.Satisfies(scopes, Scope.TherapyRead),
        hasAccount && MemberListingScopes.Any(s => Scope.Satisfies(scopes, s)));

    public string Key => string.Concat(
        new[] { Glucose, Treatments, Devices, Steps, HeartRate, Sleep, Alerts, Therapy, Members }.Select(b => b ? '1' : '0'));
}

/// <summary>What one story reads: its instants <c>[FromUtc, ToUtc)</c>, its local window and what the caller may read.</summary>
public sealed record WrappedReadRequest(
    DateTime FromUtc,
    DateTime ToUtc,
    WrappedWindow Window,
    TimeZoneInfo Zone,
    WrappedAccess Access,
    Guid? ViewerSubjectId);

/// <summary>
/// Everything a story is computed from. A source the caller may not read, or whose read failed, is empty, and its
/// slides are left out.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><paramref name="Glucose"/>: canonical readings from the window's start to <see cref="WrappedMeals.AfterMealMs"/> past its end.</description></item>
/// <item><description><paramref name="Insulin"/>: boluses from <see cref="EventAnchors.BolusBeforeMealMs"/> before the window, temp basals, injections and carbs.</description></item>
/// <item><description><paramref name="ScheduledFill"/>: the basal schedule over the time no temp basal covers, empty when
/// long-acting injections were the basal; null when the basal delivered is not fully known (no <c>therapy.read</c>, a
/// failed read, or time with no schedule), which leaves out the facts that total it.</description></item>
/// <item><description><paramref name="DeviceEvents"/>: sensor and site events from <see cref="EventAnchors.SensorSessionMergeMs"/> before the window.</description></item>
/// <item><description><paramref name="Steps"/>: null when the caller may not read steps.</description></item>
/// <item><description><paramref name="Acknowledgements"/>: null when the caller may not read alerts.</description></item>
/// <item><description><paramref name="Sources"/>: each stream's records in the window by kind of record, relays included.</description></item>
/// <item><description><paramref name="FirstReadingUtc"/>: the first canonical glucose reading Nocturne holds.</description></item>
/// <item><description><paramref name="Members"/>: everyone with access but the viewer.</description></item>
/// </list>
/// </remarks>
public sealed record WrappedSources(
    IReadOnlyList<SensorGlucose> Glucose,
    InsulinDeliveryRecords? Insulin,
    IReadOnlyList<TempBasal>? ScheduledFill,
    IReadOnlyList<DeviceEvent> DeviceEvents,
    IReadOnlyList<WrappedStepSample>? Steps,
    double HeartBeats,
    int HeartDays,
    IReadOnlySet<long> HeartHours,
    IReadOnlyList<SleepSession> Sleep,
    IReadOnlyList<CompressionLowSuggestion> CompressionLows,
    IReadOnlyList<TimezoneTimelineEntry> Timeline,
    IReadOnlyList<TenantMemberRecord> Members,
    IReadOnlyList<WrappedAcknowledgement>? Acknowledgements,
    IReadOnlyList<WrappedOtherFacts.SourceSeen> Sources,
    DateTime? FirstReadingUtc);

/// <summary>
/// Reads a year of the tenant's data for the story through the request's own reader (tenant, scopes, row level
/// security), each read on its own context, and none counts a record deduplication marked a copy of another. The
/// readings, the bulk of it, are read in pieces of <see cref="WrappedLimits.ReadPieceDays"/> and pages of
/// <see cref="WrappedLimits.ReadPageRows"/>, as the partial analytics projection, and stop at
/// <see cref="WrappedLimits.MaxReadings"/>.
/// </summary>
/// <remarks>
/// Glucose and therapy reads fail the story. The other sources are extras: a failed read of one is logged and
/// leaves its slides out. The insulin records and the schedule are read first, since the insulin read fans out on
/// its own, and then the rest at most <see cref="WrappedLimits.MaxConcurrentReads"/> at a time.
/// </remarks>
public sealed class WrappedDataReader(
    ISensorGlucoseRepository glucose,
    InsulinDeliveryReader insulin,
    IDeviceEventRepository deviceEvents,
    IStepCountService steps,
    IHeartRateService heartRates,
    ISleepSessionRepository sleep,
    ICompressionLowRepository compressionLows,
    ITimezoneTimelineService timeline,
    ITenantMembershipRepository memberships,
    ITenantAccessor tenant,
    ISourceOwnedDataReader sourceData,
    INocturneDbContextFactory contexts,
    ILogger<WrappedDataReader> logger)
{
    private const int MaxSleepSessions = 2 * WrappedLimits.MaxReadSpanDays;

    private static readonly IReadOnlyCollection<DeviceEventType> KitEventTypes =
        [.. SensorSessionInference.SessionEventTypes.Union(WrappedKit.SiteChangeTypes)];

    /// <summary>
    /// Whether the window has the data a story needs
    /// (<see cref="WrappedGlucoseYear.HasEnoughData(IReadOnlyList{SensorGlucose}, WrappedWindow, TimeZoneInfo)"/>),
    /// reading a piece at a time and stopping once it has.
    /// </summary>
    public async Task<bool> HasEnoughDataAsync(
        DateTime fromUtc, DateTime toUtc, WrappedWindow window, TimeZoneInfo zone, CancellationToken ct)
    {
        var enough = false;
        await ReadGlucoseAsync(fromUtc, toUtc, rows => enough = WrappedGlucoseYear.HasEnoughData(rows, window, zone), ct);
        return enough;
    }

    public async Task<WrappedSources> ReadAsync(WrappedReadRequest request, CancellationToken ct)
    {
        var access = request.Access;
        var (from, to) = (request.FromUtc, request.ToUtc);

        var records = access.Treatments
            ? await insulin.ReadDeliveryRecordsAsync(from.AddMilliseconds(-EventAnchors.BolusBeforeMealMs), to, ct)
            : null;
        var fill = records is null ? null : await ScheduledFillAsync(records.Insulin, access, from, to, ct);

        using var gate = new SemaphoreSlim(WrappedLimits.MaxConcurrentReads);
        Task<T> Gated<T>(Func<Task<T>> read) => GatedAsync(gate, read, ct);

        var glucoseRead = Gated(() => ReadGlucoseAsync(from, to.AddMilliseconds(WrappedMeals.AfterMealMs), null, ct));
        var eventsRead = access.Devices
            ? Gated(() => Optional("device events", async () => (await deviceEvents.GetAsync(
                from.AddMilliseconds(-EventAnchors.SensorSessionMergeMs), to, null, null, int.MaxValue, 0, descending: false,
                eventTypes: KitEventTypes, ct: ct)).ToList(), new List<DeviceEvent>(), ct))
            : Task.FromResult(new List<DeviceEvent>());
        var stepsRead = access.Steps
            ? Gated(() => Optional<List<WrappedStepSample>?>("steps", async () => [.. (await steps.GetStepCountsByDateRangeAsync(from, to, cancellationToken: ct))
                .Select(WrappedTherapyRecords.StepOf).OfType<WrappedStepSample>()], null, ct))
            : Task.FromResult<List<WrappedStepSample>?>(null);
        var heartRead = access.HeartRate
            ? Gated(() => Optional("heart rate", () => ReadHeartAsync(request, ct), NoHeartRate, ct))
            : Task.FromResult(NoHeartRate);
        var sleepRead = access.Sleep
            ? Gated(() => Optional("sleep", async () => (await sleep.GetSessionsAsync(
                from, to, limit: MaxSleepSessions, descending: false, cancellationToken: ct)).ToList(), new List<SleepSession>(), ct))
            : Task.FromResult(new List<SleepSession>());
        var compressionRead = access.Glucose
            ? Gated(() => Optional("compression lows", async () => (await compressionLows.GetSuggestionsAsync(cancellationToken: ct)).ToList(),
                new List<CompressionLowSuggestion>(), ct))
            : Task.FromResult(new List<CompressionLowSuggestion>());
        var timelineRead = access.Therapy
            ? Gated(() => Optional("timezone timeline", async () => (await timeline.GetTimelineAsync(ct)).ToList(), new List<TimezoneTimelineEntry>(), ct))
            : Task.FromResult(new List<TimezoneTimelineEntry>());
        var membersRead = access.Members
            ? Gated(() => Optional("members", async () => (await memberships.ListMembersAsync(tenant.TenantId, ct))
                .Where(m => m.SubjectId != request.ViewerSubjectId).ToList(), new List<TenantMemberRecord>(), ct))
            : Task.FromResult(new List<TenantMemberRecord>());
        var acknowledgementsRead = access.Members && access.Alerts
            ? Gated(() => Optional<List<WrappedAcknowledgement>?>("alert acknowledgements", () => ReadAcknowledgementsAsync(from, to, ct), null, ct))
            : Task.FromResult<List<WrappedAcknowledgement>?>(null);
        var sourcesRead = access.Devices
            ? Gated(() => Optional("sources", () => ReadSourcesAsync(from, to, ct), new List<WrappedOtherFacts.SourceSeen>(), ct))
            : Task.FromResult(new List<WrappedOtherFacts.SourceSeen>());
        var firstRead = Gated(() => Optional<DateTime?>("first reading", () => ReadFirstReadingAsync(ct), null, ct));

        await Task.WhenAll(
            glucoseRead, eventsRead, stepsRead, heartRead, sleepRead, compressionRead, timelineRead,
            membersRead, acknowledgementsRead, sourcesRead, firstRead);
        var (beats, heartDays, heartHours) = await heartRead;

        return new WrappedSources(
            await glucoseRead,
            records,
            fill,
            await eventsRead,
            await stepsRead,
            beats,
            heartDays,
            heartHours,
            await sleepRead,
            await compressionRead,
            await timelineRead,
            await membersRead,
            await acknowledgementsRead,
            await sourcesRead,
            await firstRead);
    }

    /// <summary>
    /// The schedule over the time the records leave to it, as <c>StatisticsController</c> adds it: none when
    /// long-acting injections were delivered in the window, since a profile basal on top of them would count the
    /// basal twice. Null when the basal delivered cannot be known: no <c>therapy.read</c>, a failed read, time
    /// with no schedule (<see cref="ScheduledBasalFill.Uncounted"/>), or a window that holds both injections and
    /// pump records (a move from pens to a pump, or back), where neither rule covers the whole year.
    /// </summary>
    private async Task<IReadOnlyList<TempBasal>?> ScheduledFillAsync(
        InsulinRecords records, WrappedAccess access, DateTime from, DateTime to, CancellationToken ct)
    {
        var until = to.ToMills();
        if (StatisticsService.BasalInjectionsDeliveredWithin(records.BasalInjections, from, until).Count > 0)
            return HoldsPumpRecords(records, from, until) ? null : [];
        if (!access.Therapy)
            return null;
        var fill = await Optional<ScheduledBasalFill?>("scheduled basal", async () => await insulin.ScheduledBasalFillAsync(
            records.TempBasals, records.AlgorithmBoluses, records.Suspensions, from, to, until, ct), null, ct);
        return fill is { Uncounted: false } ? fill.Pieces : null;
    }

    private static bool HoldsPumpRecords(InsulinRecords records, DateTime from, long until)
    {
        var fromMills = from.ToMills();
        return records.AlgorithmBoluses.Any(b => b.Mills >= fromMills && b.Mills < until)
            || StatisticsService.DeliveredWithin(records.TempBasals, records.Suspensions, from, until).Any();
    }

    private static async Task<T> GatedAsync<T>(SemaphoreSlim gate, Func<Task<T>> read, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            return await read();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The canonical readings over [<paramref name="from"/>, <paramref name="to"/>] in time order, a piece and a page
    /// at a time; each page resumes after the last row read. Stops after a piece once <paramref name="enough"/> says so.
    /// </summary>
    private async Task<IReadOnlyList<SensorGlucose>> ReadGlucoseAsync(
        DateTime from, DateTime to, Func<List<SensorGlucose>, bool>? enough, CancellationToken ct)
    {
        var rows = new List<SensorGlucose>();
        var piece = TimeSpan.FromDays(WrappedLimits.ReadPieceDays);
        for (var start = from; start < to; start += piece)
        {
            var end = to - start > piece ? start + piece : to;
            while (true)
            {
                var last = rows.Count > 0 ? rows[^1] : null;
                var page = (await glucose.GetForAnalyticsAsync(
                    last is not null && last.Timestamp > start ? last.Timestamp : start, end, null, null,
                    WrappedLimits.ReadPageRows, descending: false,
                    afterTimestamp: last?.Timestamp, afterId: last?.Id, ct: ct,
                    streams: GlucoseStreams.Canonical)).ToList();
                rows.AddRange(page);
                if (rows.Count >= WrappedLimits.MaxReadings)
                {
                    logger.LogWarning("Wrapped glucose read stopped at {Rows} readings", rows.Count);
                    return rows;
                }
                if (page.Count < WrappedLimits.ReadPageRows)
                    break;
            }
            if (enough?.Invoke(rows) == true)
                return rows;
        }
        return rows;
    }

    /// <summary>The minute averages a piece at a time, added up as they arrive.</summary>
    private static readonly (double Beats, int Days, IReadOnlySet<long> Hours) NoHeartRate = (0.0, 0, new HashSet<long>());

    private async Task<(double Beats, int Days, IReadOnlySet<long> Hours)> ReadHeartAsync(WrappedReadRequest request, CancellationToken ct)
    {
        var tally = new WrappedOtherFacts.HeartbeatTally(request.Window, request.Zone);
        var piece = TimeSpan.FromDays(WrappedLimits.ReadPieceDays);
        for (var start = request.FromUtc; start < request.ToUtc; start += piece)
        {
            var end = request.ToUtc - start > piece ? start + piece : request.ToUtc;
            foreach (var minute in await heartRates.GetHeartRateMinuteAveragesByDateRangeAsync(start, end, ct))
                tally.Add(new WrappedHeartMinute(minute.Mills, minute.Bpm));
        }
        return (tally.Beats, tally.Days, tally.Hours);
    }

    private async Task<List<WrappedAcknowledgement>?> ReadAcknowledgementsAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);
        var rows = await db.AlertExcursions.AsNoTracking()
            .OfCondition()
            .Where(e => e.AcknowledgedAt >= from && e.AcknowledgedAt < to)
            .Select(e => new { e.StartedAt, e.AcknowledgedAt, e.AcknowledgedBy })
            .ToListAsync(ct);
        return [.. rows.Select(r => new WrappedAcknowledgement(r.StartedAt, r.AcknowledgedAt!.Value, r.AcknowledgedBy))];
    }

    /// <summary>A date, not a statistic, so a reading under a data exclusion span still counts.</summary>
    private async Task<DateTime?> ReadFirstReadingAsync(CancellationToken ct) =>
        (await glucose.GetTrustedAsync(null, null, 1, 0, descending: false, ct, streams: GlucoseStreams.Canonical))
        .FirstOrDefault()?.Timestamp;

    /// <summary>
    /// Every stream with a record in the window, named and classed as the connections list names its streams
    /// (<see cref="DataSourceService.DescribeStream"/>), with its records in the window of each kind, counting only the
    /// rows a read shows: no duplicate copy, and no reading of a CGM stream another stream won its minutes from; one named by a
    /// relay connector is marked so (<see cref="WrappedOtherFacts.IsRelay"/>). A reading a relay holds as the primary of its
    /// duplicate group is counted for the group's first copy from a stream that is not a relay
    /// (<see cref="WrappedOtherFacts.WithCredits"/>).
    /// </summary>
    /// <remarks>
    /// The buckets run from the window's start on; each counts apart the rows from its second bound on, which is
    /// the window's end here, so those are taken off.
    /// </remarks>
    private async Task<List<WrappedOtherFacts.SourceSeen>> ReadSourcesAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        var androidAps = (await sourceData.ApsSnapshotDevicesAsync(from, ct))
            .Where(d => DataSourceService.IsAndroidAps(d.AidAlgorithm))
            .Select(d => d.Device)
            .ToHashSet();
        var buckets = await sourceData.WriterBucketsAsync(from, to, shownOnly: true, ct);
        var relayStreams = (await sourceData.WriterBucketsAsync(from, to, shownOnly: false, ct))
            .Select(b => (b.DataSource, b.Device))
            .Distinct()
            .Where(s => WrappedOtherFacts.IsRelay(DataSourceService.DescribeStream(s.DataSource, s.Device, androidAps)))
            .Select(s => StreamKey.Of(s.DataSource, s.Device))
            .ToList();
        var credits = await sourceData.DuplicateCreditsAsync(from, to, relayStreams, ct);
        return
        [
            .. WrappedOtherFacts.WithCredits(buckets, credits)
                .GroupBy(b => (b.DataSource, b.Device, b.DataType))
                .Select(g => (Described: DataSourceService.DescribeStream(g.Key.DataSource, g.Key.Device, androidAps), Buckets: g))
                .Select(s => new WrappedOtherFacts.SourceSeen(
                    s.Described.Name, s.Described.Category, s.Buckets.Key.DataType,
                    s.Buckets.Sum(b => b.Count - b.CountLast24Hours), WrappedOtherFacts.IsRelay(s.Described)))
                .Where(s => s.Records > 0),
        ];
    }

    /// <summary>An extra source's read, or <paramref name="fallback"/> when it fails for any reason but the caller's cancellation.</summary>
    private async Task<T> Optional<T>(string source, Func<Task<T>> read, T fallback, CancellationToken ct)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Wrapped read of {Source} failed; its slides are left out", source);
            return fallback;
        }
    }
}
