using System.Runtime.CompilerServices;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Builds the per-tenant <see cref="ScheduleAssignment"/> timeline for a query window by combining
/// the profile activations, schedule-version history, percentage and timeshift, and timezone, then delegates the
/// segment math to the pure <see cref="BasalCalculator"/>.
/// </summary>
/// <remarks>
/// Sub-divides each activation's stretch at every <see cref="BasalSchedule"/> version boundary so
/// mid-window schedule edits are reflected (matching the per-instant behavior of <see cref="IBasalRateResolver"/>),
/// and at every <see cref="TherapySettings"/> version whose timezone differs from the one before it.
/// An activation that carries its own schedules is one assignment per timezone. Every other stretch
/// reads the store <see cref="IActiveProfileResolver.GetProfileSpansForRangeAsync"/> names for it,
/// sub-divided by schedule version. A stretch with no schedule yields no segment, as
/// <see cref="IBasalSegmentService"/> states; <see cref="BasalCalculator"/> renders no entries as nothing.
/// The versions are read through <see cref="ProfileVersionCache"/>, as every profile resolver reads them.
/// A named profile is read with neither percentage nor timeshift, as <see cref="ActiveSchedule"/> reads one.
/// </remarks>
internal sealed class BasalSegmentService : IBasalSegmentService
{
    private readonly IActiveProfileResolver _activeProfileResolver;
    private readonly IBasalScheduleRepository _scheduleRepo;
    private readonly ITherapySettingsRepository _therapyRepo;
    private readonly IPatientRecordRepository _patientRecordRepo;
    private readonly ProfileVersionCache _versions;

    public BasalSegmentService(
        IActiveProfileResolver activeProfileResolver,
        IBasalScheduleRepository scheduleRepo,
        ITherapySettingsRepository therapyRepo,
        IPatientRecordRepository patientRecordRepo,
        ProfileVersionCache versions)
    {
        _activeProfileResolver = activeProfileResolver;
        _scheduleRepo = scheduleRepo;
        _therapyRepo = therapyRepo;
        _patientRecordRepo = patientRecordRepo;
        _versions = versions;
    }

    public IAsyncEnumerable<BasalSegment> GetSegmentsAsync(
        long fromMills,
        long toMills,
        CancellationToken ct = default) =>
        SegmentsAsync(fromMills, toMills, null, ct);

    public IAsyncEnumerable<BasalSegment> GetSegmentsAsync(
        long fromMills,
        long toMills,
        string specProfile,
        CancellationToken ct = default) =>
        SegmentsAsync(fromMills, toMills, specProfile, ct);

    private async IAsyncEnumerable<BasalSegment> SegmentsAsync(
        long fromMills,
        long toMills,
        string? specProfile,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (toMills <= fromMills)
            yield break;

        var window = new BasalWindow(fromMills, toMills);
        var assignments = await BuildAssignmentsAsync(window, specProfile, ct);

        foreach (var seg in BasalCalculator.BuildSegments(window, assignments))
        {
            ct.ThrowIfCancellationRequested();
            yield return seg;
        }
    }

    private async Task<IReadOnlyList<ScheduleAssignment>> BuildAssignmentsAsync(
        BasalWindow window,
        string? specProfile,
        CancellationToken ct)
    {
        var active = await _activeProfileResolver.GetProfileSpansForRangeAsync(window.StartMills, window.EndMills, ct);
        IReadOnlyList<ProfileSpan> spans = specProfile is null
            ? active
            : [.. active.Select(s => s with { ProfileName = specProfile, Adjustment = null, Schedules = null })];

        // Sequential: see INocturneDbContextFactory.
        var patientTimezone = (await _patientRecordRepo.GetAsync(ct))?.Timezone;
        var byProfile = new Dictionary<string, ProfileResources>(StringComparer.Ordinal);
        foreach (var name in spans.Select(s => s.ProfileName).Distinct(StringComparer.Ordinal))
        {
            byProfile[name] = new ProfileResources(
                await _versions.GetVersionsAsync(_scheduleRepo, name, ct),
                await _versions.GetVersionsAsync(_therapyRepo, name, ct),
                patientTimezone);
        }

        var result = new List<ScheduleAssignment>();
        foreach (var span in spans)
        {
            var (percentage, timeshiftMs) = span.Adjustment is { } adjustment
                ? (adjustment.Percentage, adjustment.TimeshiftMs)
                : (100, 0L);
            var resources = byProfile[span.ProfileName];
            var spanEnd = span.EndMills ?? window.EndMills;
            if (span.Schedules is { } snapshot)
            {
                foreach (var zone in resources.ZonesOver(span.StartMills, spanEnd, snapshot.Timezone))
                    result.Add(new ScheduleAssignment(
                        zone.StartMills, zone.EndMills, span.ProfileName, snapshot.Basal ?? [], percentage, timeshiftMs,
                        zone.TimeZoneId));
                continue;
            }

            foreach (var slice in ProfileVersionCache.Slice(resources.Schedules, span.StartMills, spanEnd, BeforeFirstVersion.Newest))
            {
                foreach (var zone in resources.ZonesOver(slice.StartMills, slice.EndMills))
                    result.Add(new ScheduleAssignment(
                        zone.StartMills, zone.EndMills, span.ProfileName, slice.Version.Entries, percentage, timeshiftMs,
                        zone.TimeZoneId));
            }
        }

        return result;
    }

    /// <param name="Schedules">The profile's schedule versions, newest first.</param>
    /// <param name="Settings">The profile's settings versions, newest first.</param>
    /// <param name="PatientTimezone">The patient's own timezone, which takes precedence over a switch's and the settings'.</param>
    private sealed record ProfileResources(BasalSchedule[] Schedules, TherapySettings[] Settings, string? PatientTimezone)
    {
        /// <summary>
        /// <c>[fromMills, toMills)</c> cut wherever a settings version changes the timezone the schedule is
        /// read in, each stretch with that timezone.
        /// </summary>
        public IEnumerable<(long StartMills, long EndMills, string? TimeZoneId)> ZonesOver(
            long fromMills, long toMills, string? switchTimezone = null)
        {
            var start = fromMills;
            var zone = TimeZoneAt(fromMills, switchTimezone);
            foreach (var slice in ProfileVersionCache.Slice(Settings, fromMills, toMills).Skip(1))
            {
                var next = TimeZoneAt(slice.StartMills, switchTimezone);
                if (string.Equals(next, zone, StringComparison.Ordinal))
                    continue;
                yield return (start, slice.StartMills, zone);
                (start, zone) = (slice.StartMills, next);
            }

            yield return (start, toMills, zone);
        }

        private string? TimeZoneAt(long mills, string? switchTimezone) =>
            ScheduleTimeHelper.TimezoneOf(
                PatientTimezone,
                switchTimezone,
                ProfileVersionCache.ActiveAt(Settings, mills.ToUtcDateTime())?.Timezone);
    }
}
