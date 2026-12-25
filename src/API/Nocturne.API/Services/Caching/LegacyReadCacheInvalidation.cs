using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// Clears the cache families a written model type feeds: <see cref="TenantCacheFamily.Entries"/>
/// for the glucose tables, <see cref="TenantCacheFamily.Treatments"/> for every table of
/// <see cref="LegacyTreatmentTables.All"/> and for the <see cref="TreatmentFood"/> breakdown a carb
/// intake is served with (<see cref="CarbFoodIndex"/>) and for the <see cref="Food"/> whose name that
/// breakdown reads, and for the <see cref="SitePlacement"/> a device event is served with. Every state
/// span category clears treatments, though only the categories of
/// <see cref="LegacyTreatmentTables.StateSpanTables"/> are served as one.
/// The five profile-scoped schedule models clear <see cref="TenantCacheFamily.ProfileVersions"/>, and
/// <see cref="ProfileActivation"/> clears <see cref="TenantCacheFamily.ProfileActivations"/>, and a
/// <see cref="PatientRecord"/> whose timezone changed clears <see cref="TenantCacheFamily.PatientRecord"/>. All
/// seven then clear <see cref="MadeFromSchedule"/>.
/// </summary>
internal sealed class LegacyReadCacheInvalidation(
    ITenantCache cache, ILogger<LegacyReadCacheInvalidation> logger) : ILegacyReadCacheInvalidation
{
    private static readonly Type[] ProfileScopedModels =
    [
        typeof(TherapySettings), typeof(BasalSchedule), typeof(CarbRatioSchedule),
        typeof(SensitivitySchedule), typeof(TargetRangeSchedule),
    ];

    /// <summary>The models that decide which schedule is in force at a time.</summary>
    private static readonly Type[] ScheduleModels =
        [.. ProfileScopedModels, typeof(ProfileActivation), typeof(PatientRecord)];

    /// <summary>
    /// The families whose basal is read from the schedule in force. Cleared after every other family: a value made from
    /// another family's kept value between the two clears would otherwise stay.
    /// </summary>
    internal static readonly string[] MadeFromSchedule = [TenantCacheFamily.Statistics, TenantCacheFamily.Wrapped];

    internal static readonly IReadOnlyDictionary<Type, string[]> FamiliesByModel =
        LegacyTreatmentTables.All.Select(table => table.Model)
            .Append(typeof(TreatmentFood))
            .Append(typeof(Food))
            .Append(typeof(SitePlacement))
            .Select(model => (Model: model, Family: TenantCacheFamily.Treatments))
            .Concat(new[] { typeof(SensorGlucose), typeof(MeterGlucose), typeof(Calibration) }
                .Select(model => (Model: model, Family: TenantCacheFamily.Entries)))
            .Concat(ProfileScopedModels
                .Select(model => (Model: model, Family: TenantCacheFamily.ProfileVersions)))
            .Append((Model: typeof(ProfileActivation), Family: TenantCacheFamily.ProfileActivations))
            .Append((Model: typeof(PatientRecord), Family: TenantCacheFamily.PatientRecord))
            .Concat(ScheduleModels.SelectMany(_ => MadeFromSchedule, (model, family) => (Model: model, Family: family)))
            .GroupBy(pair => pair.Model)
            .ToDictionary(g => g.Key, g => g.Select(pair => pair.Family).Distinct().ToArray());

    public async Task WrittenAsync(IReadOnlyCollection<Type> models)
    {
        var families = models
            .SelectMany(model => FamiliesByModel.GetValueOrDefault(model) ?? [])
            .Distinct()
            .OrderBy(MadeFromSchedule.Contains);
        foreach (var family in families)
        {
            try
            {
                await cache.RemoveFamilyAsync(family, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to clear the {Family} cache after a write", family);
            }
        }
    }
}
