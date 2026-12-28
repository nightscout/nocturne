using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// Re-resolves the schedule-derived rates of percent temp basals
/// (<see cref="ITempBasalRateReresolver.AfterProfilesChangedAsync"/>) after a change of the patient's timezone,
/// since they are read against the schedule in that zone.
/// </summary>
/// <remarks>
/// The repository announces a <see cref="PatientRecord"/> only when the timezone changed, so every
/// announcement is a change. The publisher awaits this subscriber, so the reaction finishes before the save returns.
/// </remarks>
internal sealed class PatientTimezoneChangeSubscriber(ITempBasalRateReresolver tempBasalRates)
    : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (!batch.Changes.Any(change => change.RecordType == typeof(PatientRecord)))
            return;

        await tempBasalRates.AfterProfilesChangedAsync(ct);
    }
}
