using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the fields AAPS sends on a bolus and reads back (those of <see cref="UploadedAppFields"/>
/// and <see cref="UploadedPumpFields"/>, and <c>isBasalInsulin</c>) into the V4 bolus, and those the Care Portal
/// sends on a Combo Bolus, so the projected treatment returns them as uploaded.
/// </summary>
/// <remarks>
/// The duration is the bolus's own (<see cref="Bolus.Duration"/>). The one it was uploaded with is kept only to tell
/// whether that is still it, and so served to the fraction (<see cref="Treatment.DurationIsUploaded"/>).
/// </remarks>
public static class BolusUploadedFields
{
    private const string IsBasalInsulin = "isBasalInsulin";
    private const string EnteredInsulin = "enteredinsulin";
    private const string SplitNow = "splitNow";
    private const string SplitExt = "splitExt";
    private const string Relative = "relative";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment)
    {
        record = UploadedPumpFields.Keep(record, treatment);
        record = UploadedAppFields.KeepAll(record, treatment);
        // The row of the extended part keeps what describes it.
        if (ExtendedBolusPart.Of(treatment) is not null)
            return KeptField.Add(record, IsBasalInsulin, treatment.IsBasalInsulin);
        record = KeptField.Add(record, StateSpanMetadataExtensions.UploadedDurationKey, StateSpanMetadataExtensions.UploadedDurationOf(treatment));
        record = KeptField.Add(record, EnteredInsulin, treatment.EnteredInsulin);
        record = KeptField.Add(record, SplitNow, treatment.SplitNow);
        record = KeptField.Add(record, SplitExt, treatment.SplitExt);
        record = KeptField.Add(record, Relative, treatment.SetRelative);
        return KeptField.Add(record, IsBasalInsulin, treatment.IsBasalInsulin);
    }

    /// <summary>Has a bolus copied from another server serve its duration whole, as Nocturne's own.</summary>
    public static void DisownDuration(Bolus bolus) =>
        bolus.AdditionalProperties?.Remove(StateSpanMetadataExtensions.UploadedDurationKey);

    public static void Restore(Treatment treatment, Bolus bolus)
    {
        UploadedPumpFields.Restore(treatment, bolus.AdditionalProperties, bolus.PumpRecordId);
        UploadedAppFields.RestoreAll(treatment, bolus.AdditionalProperties, bolus.App, bolus.Device);
        treatment.Duration = bolus.Duration;
        treatment.DurationIsUploaded = bolus.Duration is not null
            && KeptField.Double(bolus.AdditionalProperties, StateSpanMetadataExtensions.UploadedDurationKey) == bolus.Duration;
        treatment.EnteredInsulin = KeptField.Double(bolus.AdditionalProperties, EnteredInsulin);
        treatment.SplitNow = KeptField.Double(bolus.AdditionalProperties, SplitNow);
        treatment.SplitExt = KeptField.Double(bolus.AdditionalProperties, SplitExt);
        treatment.Relative = KeptField.Double(bolus.AdditionalProperties, Relative);
        treatment.IsBasalInsulin = KeptField.Bool(bolus.AdditionalProperties, IsBasalInsulin);
        UploadedRest.Restore(treatment, bolus.AdditionalProperties, UploadedRest.DoseOf(bolus));
        // A mark of an automatic bolus goes for the reason TreatmentUploadedEventType.For gives.
        if (!bolus.Automatic && string.Equals(treatment.BolusType, TreatmentTypes.Smb, StringComparison.OrdinalIgnoreCase))
            treatment.BolusType = null;
    }
}
