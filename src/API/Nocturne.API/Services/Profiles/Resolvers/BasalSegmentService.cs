using System.Runtime.CompilerServices;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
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
        var patientTimezone = await _versions.GetPatientTimezoneAsync(_patientRecordRepo, ct);
        var schedules = await _versions.GetVersionsByProfileAsync(_scheduleRepo, spans, ct);
        var settings = await _versions.GetVersionsByProfileAsync(_therapyRepo, spans, ct);
        var result = new List<ScheduleAssignment>();
        foreach (var span in spans)
        {
            foreach (var slice in ActiveSchedule.EntriesOver(
                span, window.EndMills, schedules[span.ProfileName], s => s.Entries, s => s.Basal))
            {
                foreach (var zone in ActiveSchedule.TimezonesOver(
                    patientTimezone, span.Schedules?.Timezone, settings[span.ProfileName], slice.StartMills, slice.EndMills))
                    result.Add(ActiveSchedule.AssignmentOf(span.ProfileName, zone, slice.Entries, span.Adjustment));
            }
        }

        return result;
    }
}
