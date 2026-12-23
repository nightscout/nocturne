using Microsoft.Extensions.Logging;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Profiles.Resolvers;

/// <summary>
/// Resolves scalar therapy settings (DIA, carb absorption rate, timezone, units) from the active
/// <see cref="Core.Models.V4.TherapySettings"/> record, with DIA priority chain considering
/// <see cref="Core.Models.V4.PatientInsulin"/> overrides.
/// </summary>
internal sealed class TherapySettingsResolver : ITherapySettingsResolver
{
    private readonly ITherapySettingsRepository _repo;
    private readonly IPatientInsulinRepository _insulinRepo;
    private readonly IPatientRecordRepository _patientRecordRepo;
    private readonly IActiveProfileResolver _activeProfileResolver;
    private readonly ProfileVersionCache _versions;
    private readonly TimeProvider _time;
    private readonly ILogger<TherapySettingsResolver> _logger;

    private bool? _hasData;

    public TherapySettingsResolver(
        ITherapySettingsRepository repo,
        IPatientInsulinRepository insulinRepo,
        IPatientRecordRepository patientRecordRepo,
        IActiveProfileResolver activeProfileResolver,
        ProfileVersionCache versions,
        TimeProvider timeProvider,
        ILogger<TherapySettingsResolver> logger)
    {
        _repo = repo;
        _insulinRepo = insulinRepo;
        _patientRecordRepo = patientRecordRepo;
        _activeProfileResolver = activeProfileResolver;
        _versions = versions;
        _time = timeProvider;
        _logger = logger;
    }

    public async Task<double?> GetDIAAsync(long timeMills, string? specProfile = null, CancellationToken ct = default) =>
        (await ResolveDiaAsync(timeMills, specProfile, ct)).Hours;

    public async Task<InsulinActionTime> GetActionTimeAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var (source, hours, primaryBolus) = await ResolveDiaAsync(timeMills, specProfile, ct);
        var named = primaryBolus ?? await _insulinRepo.GetPrimaryBolusInsulinAsync(ct);
        if (named is not null || source != InsulinActionTimeSource.Unset)
            return new InsulinActionTime(source, hours, named?.Name);

        var bolusInsulins = (await _insulinRepo.GetCurrentAsync(ct))
            .Where(i => i.Role is InsulinRole.Bolus or InsulinRole.Both)
            .ToList();
        var timed = bolusInsulins.FirstOrDefault(i => i.Dia > 0);
        return timed is not null
            ? new InsulinActionTime(source, hours, timed.Name, InsulinNotPrimary: true)
            : new InsulinActionTime(source, hours, bolusInsulins.FirstOrDefault()?.Name);
    }

    /// <summary>The primary bolus insulin is returned only when the chain reached it.</summary>
    /// <remarks>
    /// Schedules an activation was uploaded with come from an AID that manages the profile, so their
    /// DIA stands as an externally managed profile's does.
    /// </remarks>
    private async Task<(InsulinActionTimeSource Source, double? Hours, PatientInsulin? PrimaryBolus)> ResolveDiaAsync(
        long timeMills, string? specProfile, CancellationToken ct)
    {
        var (profileName, snapshot) = await StoreAndSnapshotAsync(timeMills, specProfile, ct);
        if (snapshot is not null && SnapshotDia(snapshot) is { } snapshotDia)
            return (InsulinActionTimeSource.ExternalProfile, snapshotDia, null);

        var timestamp = timeMills.ToUtcDateTime();
        var settings = await GetCachedSettingsAsync(profileName, timestamp, ct);

        // An AID that manages the profile owns the DIA, so it outranks a recorded insulin.
        if (settings is { IsExternallyManaged: true, Dia: > 0 })
            return (InsulinActionTimeSource.ExternalProfile, settings.Dia, null);

        // A recorded insulin applies before any therapy settings exist.
        var primaryBolus = await _insulinRepo.GetPrimaryBolusInsulinAsync(ct);
        if (primaryBolus is { Dia: > 0 })
            return (InsulinActionTimeSource.PrimaryInsulin, primaryBolus.Dia, primaryBolus);

        return settings is { Dia: > 0 }
            ? (InsulinActionTimeSource.Profile, settings.Dia, primaryBolus)
            : (InsulinActionTimeSource.Unset, null, primaryBolus);
    }

    /// <summary>
    /// The DIA an activation was uploaded with: its insulin's, else its own, or null when neither is
    /// set. A zero or negative value is not set.
    /// </summary>
    internal static double? SnapshotDia(ProfileActivationSnapshot snapshot) =>
        snapshot.Insulin?.Dia is > 0 and var insulinDia ? insulinDia
        : snapshot.Dia is > 0 and var dia ? dia
        : null;

    public async Task<double?> GetCarbAbsorptionRateAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var (profileName, snapshot) = await StoreAndSnapshotAsync(timeMills, specProfile, ct);
        if (snapshot is { CarbsHr: > 0 })
            return snapshot.CarbsHr!.Value;

        var timestamp = timeMills.ToUtcDateTime();
        var settings = await GetCachedSettingsAsync(profileName, timestamp, ct);

        return settings?.CarbsHr is > 0 and var carbsHr
            ? carbsHr
            : await _patientRecordRepo.GetCarbAbsorptionRateAsync(ct) is > 0 and var ownRate ? ownRate : null;
    }

    public Task<string?> GetTimezoneAsync(string? specProfile = null, CancellationToken ct = default) =>
        GetTimezoneAtAsync(_time.GetUtcNow().ToUnixTimeMilliseconds(), specProfile, ct);

    /// <remarks>The order is <see cref="ScheduleTimeHelper.TimezoneOf"/>'s.</remarks>
    public async Task<string?> GetTimezoneAtAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var patientTimezone = await _versions.GetPatientTimezoneAsync(_patientRecordRepo, ct);
        if (!string.IsNullOrEmpty(patientTimezone))
            return patientTimezone;

        var (profileName, snapshot) = await StoreAndSnapshotAsync(timeMills, specProfile, ct);
        var settings = await GetCachedSettingsAsync(
            profileName, timeMills.ToUtcDateTime(), ct);
        return ScheduleTimeHelper.TimezoneOf(null, snapshot?.Timezone, settings?.Timezone);
    }

    public async Task<string?> GetUnitsAsync(string? specProfile = null, CancellationToken ct = default)
    {
        var profileName = specProfile
            ?? await _activeProfileResolver.GetDefaultProfileNameAsync(_time.GetUtcNow().ToUnixTimeMilliseconds(), ct);
        var settings = await GetCachedSettingsAsync(profileName, _time.GetUtcNow().UtcDateTime, ct);
        return settings?.Units;
    }

    public async Task<bool> HasDataAsync(CancellationToken ct = default)
    {
        // Scoped resolver: the memo lives for one request and never crosses tenants.
        return _hasData ??= await _repo.CountAsync(null, null, null, null, ct) > 0;
    }

    /// <summary>The stored profile and the activation's own schedules to read; a named profile reads no activation.</summary>
    private async Task<(string ProfileName, ProfileActivationSnapshot? Snapshot)> StoreAndSnapshotAsync(
        long timeMills, string? specProfile, CancellationToken ct)
    {
        if (specProfile is not null)
            return (specProfile, null);

        var inForce = await ActiveSchedule.InForceAsync(_activeProfileResolver, timeMills, null, ct);
        return (inForce.ProfileName, inForce.Schedules);
    }

    private Task<Core.Models.V4.TherapySettings?> GetCachedSettingsAsync(
        string profileName, DateTime timestamp, CancellationToken ct) =>
        _versions.GetActiveAtAsync(_repo, profileName, timestamp, ct);
}
