using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.SetupHub;

/// <inheritdoc />
/// <remarks>
/// Reads the settings in force now through the same resolvers the calculations use, so a gap here is
/// one they meet.
/// </remarks>
public class TherapySettingGapReader(
    INocturneDbContextFactory contexts,
    ITherapySettingsResolver therapySettings,
    ICarbRatioResolver carbRatios,
    ISensitivityResolver sensitivities,
    ITargetRangeResolver targetRanges,
    IConfiguration configuration,
    TimeProvider time) : ITherapySettingGapReader
{
    public async Task<IReadOnlyList<TherapySettingGap>> ReadAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var since = (now - ITherapySettingGapReader.Window).UtcDateTime;
        bool hasInsulin, hasCarbs, loopUploadsIob, loopUploadsCob;
        await using (var db = await contexts.CreateAsync(ct))
        {
            hasInsulin = await db.Boluses.AnyAsync(b => b.Timestamp >= since, ct)
                || await db.TempBasals.AnyAsync(t => t.Timestamp >= since, ct);
            hasCarbs = await db.CarbIntakes.AnyAsync(c => c.Timestamp >= since, ct);
            loopUploadsIob = await db.ApsSnapshots.AnyAsync(s => s.Timestamp >= since && s.Iob != null, ct)
                || await db.PumpSnapshots.AnyAsync(p => p.Timestamp >= since && p.Iob != null, ct);
            loopUploadsCob = await db.ApsSnapshots.AnyAsync(s => s.Timestamp >= since && s.Cob != null, ct);
        }

        var nowMills = now.ToUnixTimeMilliseconds();
        var missing = new List<MissingTherapySetting>();
        if (hasInsulin && await therapySettings.GetDIAAsync(nowMills, ct: ct) is null)
            missing.Add(MissingTherapySetting.InsulinActionTime);
        if (hasCarbs && await carbRatios.GetCarbRatioAsync(nowMills, ct: ct) is null
            && !await therapySettings.TakesNoInsulinAsync(ct))
            missing.Add(MissingTherapySetting.CarbRatio);
        if (hasCarbs && await therapySettings.GetCarbAbsorptionRateAsync(nowMills, ct: ct) is null)
            missing.Add(MissingTherapySetting.AbsorptionRate);
        if (hasInsulin && await sensitivities.FindSensitivityAsync(nowMills, ct: ct) is null)
            missing.Add(MissingTherapySetting.Sensitivity);
        // Only the forecast run here reads the targets; an uploaded one is the loop's own.
        if (hasInsulin && PredictionOptions.ResolveSource(configuration) == PredictionSource.OrefWasm
            && await targetRanges.FindBGTargetEntryAsync(nowMills, ct: ct) is null)
            missing.Add(MissingTherapySetting.Targets);

        return [.. missing.Select(m => TherapySettingGap.Of(m, hasCarbs, loopUploadsIob, loopUploadsCob))];
    }
}
