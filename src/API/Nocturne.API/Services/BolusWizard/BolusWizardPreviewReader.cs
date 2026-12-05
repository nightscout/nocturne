using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.BolusWizard;

/// <summary>
/// Reads the bolus wizard preview now: resolves the tenant's therapy at the reading's time and runs
/// <see cref="IBolusWizardService"/> on it, so every surface that serves a preview shares one answer.
/// </summary>
public interface IBolusWizardPreviewReader
{
    /// <param name="lastSgv">The newest reading, Nightscout's <c>_.last(sbx.data.sgvs)</c>.</param>
    /// <param name="iobCob">The IOB and carbs the preview reads; null when they could not be read.</param>
    /// <param name="totalBasal">The rate the temp basal adjustment is a percentage of.</param>
    /// <param name="now">The preview's time in Unix milliseconds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<BolusWizardResult> ReadAsync(
        Entry? lastSgv,
        IobCobReading? iobCob,
        double totalBasal,
        long now,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc />
/// <remarks>
/// A sensitivity or target the profile does not give is 0, Nightscout's falsy value, so the wizard
/// reports the missing fields rather than estimate a bolus from the resolvers' defaults.
/// </remarks>
public sealed class BolusWizardPreviewReader(
    ITherapySettingsResolver therapySettings,
    ISensitivityResolver sensitivity,
    ITargetRangeResolver targetRange,
    IBolusWizardService bolusWizard) : IBolusWizardPreviewReader
{
    /// <inheritdoc />
    public async Task<BolusWizardResult> ReadAsync(
        Entry? lastSgv,
        IobCobReading? iobCob,
        double totalBasal,
        long now,
        CancellationToken cancellationToken = default)
    {
        BwpProfile? profile = null;
        if (await therapySettings.HasDataAsync(cancellationToken))
        {
            var targets = await targetRange.FindBGTargetRangeAsync(now, ct: cancellationToken);
            profile = new BwpProfile(
                await sensitivity.FindSensitivityAsync(now, ct: cancellationToken) ?? 0,
                targets?.Low ?? 0,
                targets?.High ?? 0,
                totalBasal);
        }

        return bolusWizard.Calculate(new BwpSandbox(
            now,
            lastSgv,
            iobCob?.Iob is { Iob: not null } iob ? iob : null,
            iobCob?.Inputs.CarbIntakes ?? [],
            profile));
    }
}
