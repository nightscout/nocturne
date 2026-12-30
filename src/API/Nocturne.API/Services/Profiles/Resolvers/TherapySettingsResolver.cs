using Microsoft.Extensions.Logging;
using Nocturne.API.Services.ProfileActivations;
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
    private bool? _takesNoInsulin;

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
        var timed = bolusInsulins.FirstOrDefault(i => SetDia(i.Dia) is not null);
        return timed is not null
            ? new InsulinActionTime(source, hours, timed.Name, InsulinNotPrimary: true)
            : new InsulinActionTime(source, hours, bolusInsulins.FirstOrDefault()?.Name);
    }

    /// <summary>The primary bolus insulin is returned only when the chain reached it.</summary>
    /// <remarks>
    /// Schedules an activation was uploaded with come from an AID that manages the profile, so their
    /// DIA stands as an externally managed profile's does. A switch recorded in Nocturne
    /// (<see cref="ProfileActivationSource.IsNative"/>) holds a copy of its profile's DIA, which ranks as that
    /// profile's: below a recorded insulin, and read only when the store no longer holds the profile, whose
    /// place another profile then takes in <see cref="ProfileStoreTimeline.StoreFor"/>.
    /// </remarks>
    private async Task<(InsulinActionTimeSource Source, double? Hours, PatientInsulin? PrimaryBolus)> ResolveDiaAsync(
        long timeMills, string? specProfile, CancellationToken ct)
    {
        var (profileName, active) = await ActiveOrNamedAsync(timeMills, specProfile, ct);
        var snapshotDia = active?.Schedules is { } snapshot ? SnapshotDia(snapshot) : null;
        var recorded = active is not null && ProfileActivationSource.IsNative(active.Activation);
        if (snapshotDia is not null && !recorded)
            return (InsulinActionTimeSource.ExternalProfile, snapshotDia, null);

        var timestamp = timeMills.ToUtcDateTime();
        var settings = await GetCachedSettingsAsync(profileName, timestamp, ct);
        var copyStands = recorded && active!.Schedules is not null
            && (settings is null || !string.Equals(profileName, active.ProfileName, StringComparison.Ordinal));

        // An AID that manages the profile owns the DIA, so it outranks a recorded insulin.
        if (!copyStands && settings is { IsExternallyManaged: true } && SetDia(settings.Dia) is { } externalDia)
            return (InsulinActionTimeSource.ExternalProfile, externalDia, null);

        // A recorded insulin applies before any therapy settings exist.
        var primaryBolus = await _insulinRepo.GetPrimaryBolusInsulinAsync(ct);
        if (SetDia(primaryBolus?.Dia) is { } insulinDia)
            return (InsulinActionTimeSource.PrimaryInsulin, insulinDia, primaryBolus);

        return (copyStands ? snapshotDia : SetDia(settings?.Dia)) is { } profileDia
            ? (InsulinActionTimeSource.Profile, profileDia, primaryBolus)
            : (InsulinActionTimeSource.Unset, null, primaryBolus);
    }

    /// <summary>
    /// The DIA an activation was uploaded with: its insulin's, else its own, or null when neither is
    /// set (<see cref="SetDia"/>).
    /// </summary>
    internal static double? SnapshotDia(ProfileActivationSnapshot snapshot) =>
        SetDia(snapshot.Insulin?.Dia) ?? SetDia(snapshot.Dia);

    /// <summary>A zero or negative DIA is not set, nor is one past <see cref="ValueLimits.InsulinActionHours"/>.</summary>
    private static double? SetDia(double? hours) =>
        hours is > 0 and <= ValueLimits.InsulinActionHours ? hours : null;

    public async Task<double?> GetCarbAbsorptionRateAsync(long timeMills, string? specProfile = null, CancellationToken ct = default)
    {
        var (profileName, active) = await ActiveOrNamedAsync(timeMills, specProfile, ct);
        if (SetCarbsHr(active?.Schedules?.CarbsHr) is { } snapshotRate)
            return snapshotRate;

        var timestamp = timeMills.ToUtcDateTime();
        var settings = await GetCachedSettingsAsync(profileName, timestamp, ct);

        return SetCarbsHr(settings?.CarbsHr) ?? SetCarbsHr(await _patientRecordRepo.GetCarbAbsorptionRateAsync(ct));
    }

    /// <summary>A zero or negative rate is not set, nor is one past <see cref="ValueLimits.Grams"/> an hour.</summary>
    internal static double? SetCarbsHr(double? rate) => rate is > 0 and <= ValueLimits.Grams ? rate : null;

    public async Task<bool> TakesNoInsulinAsync(CancellationToken ct = default) =>
        _takesNoInsulin ??= await _patientRecordRepo.GetFactsAsync(withTherapy: true, ct) is { Therapy: TherapyType.NoInsulin };

    /// <remarks>The order is <see cref="ScheduleTimeHelper.TimezoneOf"/>'s.</remarks>
    public async Task<string?> GetTimezoneAsync(string? specProfile = null, CancellationToken ct = default)
    {
        var patientTimezone = await _versions.GetPatientTimezoneAsync(_patientRecordRepo, ct);
        if (!string.IsNullOrEmpty(patientTimezone))
            return patientTimezone;

        var timeMills = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var (profileName, active) = await ActiveOrNamedAsync(timeMills, specProfile, ct);
        var settings = await GetCachedSettingsAsync(
            profileName, timeMills.ToUtcDateTime(), ct);
        return ScheduleTimeHelper.TimezoneOf(null, active?.Schedules?.Timezone, settings?.Timezone);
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

    /// <summary>What is in force at the time; a named profile is read from the store, without the activation.</summary>
    private async Task<ActiveProfileAt> ActiveOrNamedAsync(long timeMills, string? specProfile, CancellationToken ct) =>
        specProfile is null
            ? (await _activeProfileResolver.GetActiveAtAsync([timeMills], ct))[0]
            : new ActiveProfileAt(specProfile, null);

    private Task<Core.Models.V4.TherapySettings?> GetCachedSettingsAsync(
        string profileName, DateTime timestamp, CancellationToken ct) =>
        _versions.GetActiveAtAsync(_repo, profileName, timestamp, ct);
}
