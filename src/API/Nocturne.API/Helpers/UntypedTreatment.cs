using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.API.Helpers;

internal static class UntypedTreatment
{
    /// <summary>The event type a treatment is stored under: its own, or for one sent with none, that of the doses it holds.</summary>
    internal static string TypeOf(Treatment treatment) =>
        !string.IsNullOrWhiteSpace(treatment.EventType)
            ? treatment.EventType
            : (treatment.Insulin.HasValue, treatment.Carbs.HasValue) switch
            {
                (true, true) => TreatmentTypes.MealBolus,
                (true, false) => TreatmentTypes.CorrectionBolus,
                (false, true) => TreatmentTypes.CarbCorrection,
                _ => TreatmentTypes.Note,
            };
}
