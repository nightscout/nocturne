using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Contracts.SetupHub;

/// <summary>The setup hub's therapy settings item: review what arrived, or enter it by hand.</summary>
public interface ITherapySetupService
{
    /// <summary>
    /// The default profile the calculations read now, or <see cref="TherapySource.Unresolved"/> with no
    /// values when it has no stored settings while other profiles do.
    /// </summary>
    Task<TherapyReview> GetReviewAsync(CancellationToken ct);

    /// <summary>
    /// Records that the synced or imported profile under review matches the owner's app. The
    /// confirmation holds for those values only; a newer profile, or other values in the same one, are reviewed afresh.
    /// </summary>
    /// <param name="revision">The <see cref="TherapyReview.Revision"/> of the values the owner checked.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConflictRefusedException">
    /// There is no synced or imported profile to confirm, or its values are no longer those of
    /// <paramref name="revision"/>.
    /// </exception>
    Task<TherapyReview> ConfirmAsync(string revision, CancellationToken ct);

    /// <summary>
    /// Writes a hand-entered profile as the tenant's default. Sensitivity and target values are in
    /// <paramref name="glucoseUnits"/> and stored in mg/dL. A schedule left wholly blank is not written.
    /// <paramref name="carbsHr"/>, the carbs absorbed per hour in grams, goes to the tenant's own rate
    /// (<see cref="V4.Repositories.IPatientRecordRepository.SetCarbAbsorptionRateAsync"/>), never the profile;
    /// null leaves it unset. With no schedule entered, only that rate is written.
    /// </summary>
    /// <exception cref="ConflictRefusedException">A therapy profile already exists.</exception>
    /// <exception cref="InputRefusedException">The entry is incomplete or malformed; the message says how.</exception>
    Task<TherapyReview> EnterAsync(
        string glucoseUnits,
        IReadOnlyList<TherapyEntryInput> basal,
        IReadOnlyList<TherapyEntryInput> carbRatio,
        IReadOnlyList<TherapyEntryInput> sensitivity,
        IReadOnlyList<TargetEntryInput> targetRange,
        int? carbsHr,
        CancellationToken ct);
}
