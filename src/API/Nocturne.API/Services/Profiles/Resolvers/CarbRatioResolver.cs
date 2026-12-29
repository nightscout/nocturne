using Microsoft.Extensions.Logging;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Resolves the insulin-to-carb ratio at a given time by loading the active
/// <see cref="Core.Models.V4.CarbRatioSchedule"/> and applying the active activation's percentage and timeshift (<see cref="ScheduleShift"/>).
/// </summary>
internal sealed class CarbRatioResolver : ICarbRatioResolver
{
    private readonly ICarbRatioScheduleRepository _repo;
    private readonly ITherapySettingsRepository _therapyRepo;
    private readonly IPatientRecordRepository _patientRecordRepo;
    private readonly IActiveProfileResolver _activeProfileResolver;
    private readonly ProfileVersionCache _versions;
    private readonly ILogger<CarbRatioResolver> _logger;

    public CarbRatioResolver(
        ICarbRatioScheduleRepository repo,
        ITherapySettingsRepository therapyRepo,
        IPatientRecordRepository patientRecordRepo,
        IActiveProfileResolver activeProfileResolver,
        ProfileVersionCache versions,
        ILogger<CarbRatioResolver> logger)
    {
        _repo = repo;
        _therapyRepo = therapyRepo;
        _patientRecordRepo = patientRecordRepo;
        _activeProfileResolver = activeProfileResolver;
        _versions = versions;
        _logger = logger;
    }

    public async Task<double?> GetCarbRatioAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var schedule = await ActiveSchedule.ResolveAsync(
            timeMills, specProfile, _activeProfileResolver, _repo, _versions,
            s => s.Entries, s => s.CarbRatio, _therapyRepo, _patientRecordRepo, ct);
        if (schedule is null
            || ScheduleResolution.FindValueAtTime(schedule.Entries, schedule.SecondsFromMidnight) is not { } value
            || value <= 0)
            return null;

        return schedule.Adjustment is { } adjustment
            ? ScheduleShift.Inverse(value, adjustment.Percentage)
            : value;
    }
}
