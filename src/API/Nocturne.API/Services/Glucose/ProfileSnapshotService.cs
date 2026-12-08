using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Builds the pre-resolved therapy profile that the Prelude (Android) device runs its
/// on-device <c>oref</c> prediction engine against: the next 24h of therapy flattened into
/// contiguous, absolute-time segments where every emitted scalar is constant.
/// </summary>
/// <remarks>
/// This mirrors <see cref="IPredictionService"/>'s per-instant oref profile
/// (<c>PredictionService.GetProfileAsync</c>) but resolved across the whole window rather than
/// at a single anchor. It adds no resolution logic of its own. <see cref="ITherapyTimelineResolver"/>
/// cuts the window by profile and CCP, the snapshot evaluators look up the schedules,
/// <see cref="IBasalSegmentService"/> gives the scheduled basal and <see cref="ITargetRangeResolver"/>
/// gives the targets.
/// </remarks>
public interface IProfileSnapshotService
{
    /// <summary>
    /// Builds the snapshot covering <c>[now, now + 24h)</c>, or refuses when an insulin action time or
    /// a sensitivity is not set somewhere in it, since oref has nothing to run on without them. Where
    /// no carb ratio is set the segment carries none, as the server forecasts without COB there.
    /// </summary>
    /// <param name="profileId">Optional explicit profile name. The device omits it; when null the
    /// active profile is resolved (and honors profile switches inside the window).</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ProfileSnapshotBuild> BuildAsync(string? profileId, CancellationToken ct = default);
}

/// <summary>A built snapshot, or the reason none is sent.</summary>
public sealed record ProfileSnapshotBuild
{
    private ProfileSnapshotBuild(ProfileSnapshotResponse? snapshot, MissingTherapySetting? refusal)
    {
        Snapshot = snapshot;
        Refusal = refusal;
    }

    /// <summary>The snapshot; null exactly when <see cref="Refusal"/> is set.</summary>
    public ProfileSnapshotResponse? Snapshot { get; }

    /// <summary>The setting whose absence refuses the snapshot.</summary>
    public MissingTherapySetting? Refusal { get; }

    public static ProfileSnapshotBuild Built(ProfileSnapshotResponse snapshot) => new(snapshot, null);

    public static ProfileSnapshotBuild Refused(MissingTherapySetting refusal) => new(null, refusal);
}

/// <inheritdoc />
public sealed class ProfileSnapshotService : IProfileSnapshotService
{
    private const long WindowMillis = 24L * 60 * 60 * 1000;
    private const long StepMillis = 60_000;

    private const int DefaultPeak = 75;
    private const string DefaultCurve = "rapid-acting";

    private readonly ITherapyTimelineResolver _timeline;
    private readonly IBasalSegmentService _basalSegments;
    private readonly ITargetRangeResolver _targetRange;
    private readonly IPatientInsulinRepository _insulins;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ProfileSnapshotService> _logger;

    public ProfileSnapshotService(
        ITherapyTimelineResolver timeline,
        IBasalSegmentService basalSegments,
        ITargetRangeResolver targetRange,
        IPatientInsulinRepository insulins,
        TimeProvider timeProvider,
        ILogger<ProfileSnapshotService> logger)
    {
        _timeline = timeline;
        _basalSegments = basalSegments;
        _targetRange = targetRange;
        _insulins = insulins;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<ProfileSnapshotBuild> BuildAsync(string? profileId, CancellationToken ct = default)
    {
        var nowMills = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var windowEnd = nowMills + WindowMillis;

        var bolus = await _insulins.GetPrimaryBolusInsulinAsync(ct);
        var peak = bolus is { Peak: > 0 } ? bolus.Peak : DefaultPeak;
        var curve = bolus?.Curve ?? DefaultCurve;

        var response = new ProfileSnapshotResponse { FetchedAtMills = nowMills };
        var basalSegments = await (profileId is null
                ? _basalSegments.GetSegmentsAsync(nowMills, windowEnd, ct)
                : _basalSegments.GetSegmentsAsync(nowMills, windowEnd, profileId, ct))
            .ToListAsync(ct);
        var basal = new ScheduledBasal(basalSegments, []);

        var timeline = await _timeline.BuildAsync(nowMills, windowEnd, profileId, ct);
        if (timeline.Segments.Any(s => s.Snapshot.Dia is null))
            return ProfileSnapshotBuild.Refused(MissingTherapySetting.InsulinActionTime);

        foreach (var segment in timeline.Segments)
        {
            var snap = segment.Snapshot;
            var targetCache = new Dictionary<int, Targets>();

            var t = segment.StartMills;
            while (t < segment.EndMills)
            {
                if (await ScalarsAtAsync(snap, basal, t, profileId, targetCache, ct) is not { } scalars)
                    return ProfileSnapshotBuild.Refused(MissingTherapySetting.Sensitivity);

                var stretchEnd = NextBasalChange(basalSegments, basal, t, segment.EndMills);
                var tNext = stretchEnd;
                for (var c = t + StepMillis; c < stretchEnd; c += StepMillis)
                {
                    var probe = await ScalarsAtAsync(snap, basal, c, profileId, targetCache, ct);
                    if (probe is null)
                        return ProfileSnapshotBuild.Refused(MissingTherapySetting.Sensitivity);
                    if (!probe.Value.Equals(scalars))
                    {
                        tNext = c;
                        break;
                    }
                }

                response.Segments.Add(new ProfileSnapshotSegment
                {
                    StartMills = t,
                    EndMills = tNext,
                    Dia = snap.Dia!.Value,
                    Basal = scalars.Basal,
                    Sens = scalars.Sens,
                    CarbRatio = scalars.CarbRatio,
                    MinBg = scalars.MinBg,
                    MaxBg = scalars.MaxBg,
                    DefaultTargets = scalars.DefaultTargets,
                    Peak = peak,
                    Curve = curve,
                });

                t = tNext;
            }
        }

        EnsureContiguous(response.Segments, nowMills, windowEnd);
        return ProfileSnapshotBuild.Built(response);
    }

    private readonly record struct Targets(double Low, double High, bool IsDefault);

    /// <summary>Basal is 0 where no schedule is in force, as the server's oref run takes it.</summary>
    private readonly record struct Scalars(
        double Sens, double? CarbRatio, double Basal, double MinBg, double MaxBg, bool DefaultTargets);

    /// <summary>Null where no sensitivity is set.</summary>
    private async Task<Scalars?> ScalarsAtAsync(
        TherapySnapshot snap,
        ScheduledBasal basal,
        long t,
        string? profileId,
        Dictionary<int, Targets> targetCache,
        CancellationToken ct)
    {
        if (snap.FindSensitivityAt(t) is not { } sensitivity)
            return null;

        var bucket = ScheduleEntryTime.SecondsOfDay(t + snap.CcpTimeshiftMs, snap.Timezone);
        if (!targetCache.TryGetValue(bucket, out var target))
        {
            target = await _targetRange.FindBGTargetRangeAsync(t, profileId, ct) is { } stored
                ? new Targets(stored.Low, stored.High, false)
                : DefaultTargets;
            targetCache[bucket] = target;
        }

        return new Scalars(
            sensitivity,
            snap.CarbRatioAt(t),
            basal.At(t) ?? 0,
            target.Low,
            target.High,
            target.IsDefault);
    }

    /// <summary>
    /// The first segment edge after <paramref name="t"/> where the basal sent changes, else <paramref name="limit"/>.
    /// A 0 U/h entry and no schedule both send 0, so the edge between them is not a change.
    /// </summary>
    private static long NextBasalChange(IReadOnlyList<BasalSegment> segments, ScheduledBasal basal, long t, long limit)
    {
        var rate = basal.At(t) ?? 0;
        return segments.SelectMany(s => new[] { s.StartMills, s.EndMills })
            .Where(edge => edge > t && (basal.At(edge) ?? 0) != rate)
            .Append(limit)
            .Min();
    }

    private static readonly Targets DefaultTargets =
        new(GlucoseConstants.TargetBottomMgdl, GlucoseConstants.TargetTopMgdl, true);

    private static void EnsureContiguous(IReadOnlyList<ProfileSnapshotSegment> segments, long start, long end)
    {
        if (segments.Count == 0)
            throw new InvalidOperationException("Profile snapshot produced no segments.");
        if (segments[0].StartMills != start)
            throw new InvalidOperationException(
                $"Profile snapshot must start at {start}, but started at {segments[0].StartMills}.");
        if (segments[^1].EndMills != end)
            throw new InvalidOperationException(
                $"Profile snapshot must end at {end}, but ended at {segments[^1].EndMills}.");

        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i].EndMills <= segments[i].StartMills)
                throw new InvalidOperationException(
                    $"Profile snapshot segment {i} is non-positive width ({segments[i].StartMills}..{segments[i].EndMills}).");
            if (i > 0 && segments[i].StartMills != segments[i - 1].EndMills)
                throw new InvalidOperationException(
                    $"Profile snapshot segments are not contiguous at index {i}: " +
                    $"{segments[i - 1].EndMills} != {segments[i].StartMills}.");
        }
    }
}
