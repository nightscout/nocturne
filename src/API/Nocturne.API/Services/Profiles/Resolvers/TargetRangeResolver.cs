using Microsoft.Extensions.Logging;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Resolves the BG target range at a given time by loading the active
/// <see cref="Core.Models.V4.TargetRangeSchedule"/>. Targets are not adjusted by CCP.
/// </summary>
internal sealed class TargetRangeResolver : ITargetRangeResolver
{
    private readonly ITargetRangeScheduleRepository _repo;
    private readonly ITherapySettingsRepository _therapyRepo;
    private readonly IPatientRecordRepository _patientRecordRepo;
    private readonly IActiveProfileResolver _activeProfileResolver;
    private readonly ProfileVersionCache _versions;
    private readonly ILogger<TargetRangeResolver> _logger;

    private const double DefaultLow = GlucoseConstants.TargetBottomMgdl;
    private const double DefaultHigh = GlucoseConstants.TargetTopMgdl;

    public TargetRangeResolver(
        ITargetRangeScheduleRepository repo,
        ITherapySettingsRepository therapyRepo,
        IPatientRecordRepository patientRecordRepo,
        IActiveProfileResolver activeProfileResolver,
        ProfileVersionCache versions,
        ILogger<TargetRangeResolver> logger)
    {
        _repo = repo;
        _therapyRepo = therapyRepo;
        _patientRecordRepo = patientRecordRepo;
        _activeProfileResolver = activeProfileResolver;
        _versions = versions;
        _logger = logger;
    }

    public async Task<double> GetLowBGTargetAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var (low, _) = await ResolveRangeAsync(timeMills, specProfile, ct);
        return low;
    }

    public async Task<double> GetHighBGTargetAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var (_, high) = await ResolveRangeAsync(timeMills, specProfile, ct);
        return high;
    }

    public Task<(double Low, double High)> GetBGTargetRangeAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
        => ResolveRangeAsync(timeMills, specProfile, ct);

    public async Task<(double Low, double High)?> FindBGTargetRangeAsync(
        long timeMills, string? specProfile = null, CancellationToken ct = default) =>
        await FindBGTargetEntryAsync(timeMills, specProfile, ct) is { } entry ? (entry.Low, entry.High) : null;

    public async Task<TargetRangeEntry?> FindBGTargetEntryAsync(
        long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var schedule = await ActiveSchedule.ResolveAsync(
            timeMills, specProfile, _activeProfileResolver, _repo, _versions,
            s => s.Entries, s => s.Targets, _therapyRepo, _patientRecordRepo, ct);
        return schedule is null
            ? null
            : ScheduleResolution.FindRangeEntryAtTime(schedule.Entries, schedule.SecondsFromMidnight);
    }

    public async Task<DateTime> BGTargetHoldsUntilAsync(DateTime at, CancellationToken ct = default)
    {
        var from = at.ToMills();
        var until = from + MaxHoldMills;
        if ((await _activeProfileResolver.GetProfileSpansForRangeAsync(from, until, ct)).FirstOrDefault() is not { } span)
            return until.ToUtcDateTime();
        until = Math.Min(until, span.EndMills ?? until);

        var settings = await _versions.GetVersionsAsync(_therapyRepo, span.ProfileName, ct);
        until = FirstCut(settings, from, until);
        TargetRangeSchedule? stored = null;
        if (span.Schedules is null)
        {
            var schedules = await _versions.GetVersionsAsync(_repo, span.ProfileName, ct);
            until = FirstCut(schedules, from, until);
            stored = ProfileVersionCache.ActiveAt(schedules, from.ToUtcDateTime());
        }

        if (ActiveSchedule.EntriesOf(span.Schedules, stored, s => s.Entries, s => s.Targets) is not { Count: > 1 } entries)
            return until.ToUtcDateTime();

        var shift = ActiveSchedule.ShiftedMills(0, span.Adjustment);
        var timezone = ActiveSchedule.TimezoneAt(
            await _versions.GetPatientTimezoneAsync(_patientRecordRepo, ct), span.Schedules?.Timezone, settings, from);
        return (ScheduleResolution.RangeEntryHoldsUntil(
            entries, from + shift, until + shift, TimeZoneHelper.GetTimeZoneInfoFromId(timezone)) - shift).ToUtcDateTime();
    }

    private const long MaxHoldMills = TimeSpan.MillisecondsPerDay;

    private static long FirstCut<TRecord>(TRecord[] versions, long from, long until)
        where TRecord : class, IV4Record =>
        ProfileVersionCache.Slice(versions, from, until).Select(slice => slice.EndMills).DefaultIfEmpty(until).First();

    public async Task<TargetRangeSchedule?> FindPermanentScheduleAsync(long timeMills, CancellationToken ct = default)
    {
        var (profileName, active) = await _activeProfileResolver.GetPermanentActiveAtAsync(timeMills, ct);
        var entries = await ActiveSchedule.EntriesAsync(
            timeMills.ToUtcDateTime(), profileName, active?.Schedules, _repo, _versions, s => s.Entries, s => s.Targets, ct);
        return entries is { Count: > 0 }
            ? new TargetRangeSchedule { ProfileName = profileName, Entries = ActiveSchedule.Shifted(entries, active?.Scaling) }
            : null;
    }

    private async Task<(double Low, double High)> ResolveRangeAsync(
        long timeMills, string? specProfile, CancellationToken ct)
        => await FindBGTargetRangeAsync(timeMills, specProfile, ct) ?? (DefaultLow, DefaultHigh);
}
