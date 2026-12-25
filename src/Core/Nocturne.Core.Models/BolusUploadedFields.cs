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

    /// <summary>
    /// What <paramref name="stored"/> keeps, for an edit that gives it <paramref name="duration"/>. One that takes the
    /// duration away leaves the length it had, by which <see cref="Restore"/> tells it from a bolus that never had one.
    /// </summary>
    public static Dictionary<string, object?>? AfterEdit(Bolus stored, double? duration) =>
        duration is null && stored.Duration is > 0
            ? KeptField.Add(stored.AdditionalProperties is { } kept ? new(kept) : null, StateSpanMetadataExtensions.UploadedDurationKey, stored.Duration)
            : stored.AdditionalProperties;

    /// <summary>
    /// Marks <paramref name="model"/>, the write of a bolus over <paramref name="stored"/>, as one that keeps all it was
    /// sent with when the write leaves out a Combo Bolus field the stored one has: it took the field away.
    /// </summary>
    public static void MarkTakenAway(Bolus model, Bolus? stored)
    {
        string[] fields = [EnteredInsulin, SplitNow, SplitExt, Relative];
        if (fields.Any(field => KeptField.Value(stored?.AdditionalProperties, field) is not null
                && KeptField.Value(model.AdditionalProperties, field) is null))
            model.AdditionalProperties = UploadedRest.KeepNoMore(model.AdditionalProperties);
    }

    /// <summary>
    /// Marks <paramref name="model"/>, the write of a bolus that takes away its extended <paramref name="part"/>, as
    /// <see cref="AfterEdit"/> and <see cref="MarkTakenAway"/> do one that loses its length and its split.
    /// </summary>
    public static void MarkPartTakenAway(Bolus model, TempBasal part) =>
        model.AdditionalProperties = UploadedRest.KeepNoMore(KeptField.Add(
            model.AdditionalProperties, StateSpanMetadataExtensions.UploadedDurationKey,
            (part.EndMills - part.StartMills) / 60_000.0));

    public static void Restore(Treatment treatment, Bolus bolus)
    {
        UploadedPumpFields.Restore(treatment, bolus.AdditionalProperties, bolus.PumpRecordId);
        UploadedAppFields.RestoreAll(treatment, bolus.AdditionalProperties, bolus.App, bolus.Device);
        treatment.Duration = bolus.Duration;
        treatment.DurationIsNotKept = bolus.Duration is null
            && KeptField.Double(bolus.AdditionalProperties, StateSpanMetadataExtensions.UploadedDurationKey) is not > 0;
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
