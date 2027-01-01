using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Mappers;

/// <summary>
/// Mapper for converting TempBasal domain model records to Treatment objects for V1-V3 API compatibility.
/// This replaces the StateSpan-based mapping with direct TempBasal-to-Treatment conversion.
/// </summary>
public static class TempBasalToTreatmentMapper
{
    /// <summary>
    /// Converts a TempBasal to a Treatment for V1-V3 API compatibility.
    /// </summary>
    /// <param name="tempBasal">The TempBasal to convert</param>
    /// <returns>A Treatment representation of the TempBasal</returns>
    public static Treatment ToTreatment(TempBasal tempBasal)
    {
        if (tempBasal.ExtendedBolusRate is not null)
            return ToComboBolus(tempBasal);

        var rate = tempBasal.DeliveredRate();
        // A Nightscout client takes absolute over percent, so a relative temp serves none
        var relative = tempBasal.Percent is not null && tempBasal.Origin != TempBasalOrigin.Suspended;
        var durationMs = tempBasal.EndMills.HasValue ? tempBasal.EndMills.Value - tempBasal.StartMills : 0;
        var exact = UploadedLength.ExactOf(tempBasal.AdditionalProperties) is { } sent && sent == durationMs ? durationMs : (long?)null;
        // The upload truncates its duration to whole milliseconds when it sets the end, so a match is within 1 ms.
        // One sent beside the exact length was cut to whole minutes and still says the same length.
        var uploadedMinutes = TempBasalUploadedFields.UploadedDuration(tempBasal.AdditionalProperties)
            is { } minutes && (exact is not null || Math.Abs(minutes * 60_000 - durationMs) <= 1)
            ? minutes
            : (double?)null;
        var durationMinutes = uploadedMinutes ?? durationMs / (1000.0 * 60.0);

        var treatment = new Treatment
        {
            Id = ServedId(tempBasal.Id, tempBasal.LegacyId),
            LegacyId = tempBasal.LegacyId,
            RecordId = tempBasal.Id,
            Mills = tempBasal.StartMills,
            SrvCreated = tempBasal.CreatedAt.ToMills(),
            SrvModified = tempBasal.ModifiedAt.ToMills(),
            EventType = TreatmentTypes.TempBasal,
            Duration = durationMinutes,
            DurationIsUploaded = uploadedMinutes is not null,
            // The whole minutes of a computed length say nothing this short, and its insulin is rate times length
            DurationInMilliseconds = exact ?? (uploadedMinutes is null && tempBasal.IsMomentary ? durationMs : null),
            Absolute = relative ? null : rate,
            Rate = relative && tempBasal.RateFromSchedule ? null : rate,
            DeliveredRate = rate,
            Percent = tempBasal.Percent,
            Temp = relative ? null : "absolute",
            UtcOffset = tempBasal.UtcOffset,
            DataSource = tempBasal.DataSource,
            Automatic = TempBasalAutomaticFlag.Of(tempBasal.AdditionalProperties),
            AdditionalProperties = TreatmentClientId.ToTreatment(tempBasal.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(tempBasal.AdditionalProperties),
        };

        TempBasalUploadedFields.Restore(treatment, tempBasal);
        UploadedRest.Restore(treatment, tempBasal.AdditionalProperties, UploadedRest.DoseOf(tempBasal));

        // TreatmentDecomposer reads the origin and its evidence back when an edit re-decomposes;
        // the rest is for display
        treatment.AdditionalProperties ??= new Dictionary<string, object>();
        treatment.AdditionalProperties[TempBasalOriginProvenance.OriginField] = tempBasal.Origin.ToString();
        treatment.AdditionalProperties[TempBasalOriginProvenance.EvidenceField] =
            TempBasalOriginProvenance.EvidenceOf(tempBasal).ToString();
        if (tempBasal.ScheduledRate.HasValue)
            treatment.AdditionalProperties[ScheduledRateField] = tempBasal.ScheduledRate.Value;

        return treatment;
    }

    private const string ScheduledRateField = "scheduledRate";

    /// <summary>
    /// Takes the scheduled rate off a treatment served to a public share: it is a therapy setting, and no share is given
    /// those, though the record of a temp basal can hold it.
    /// </summary>
    public static void WithholdScheduledRate(Treatment? treatment) =>
        treatment?.AdditionalProperties?.Remove(ScheduledRateField);

    /// <summary>The Combo Bolus of an extended bolus given with nothing at once, as uploaded.</summary>
    private static Treatment ToComboBolus(TempBasal extended)
    {
        var treatment = new Treatment
        {
            Id = extended.Id.ToString(),
            LegacyId = extended.LegacyId,
            RecordId = extended.Id,
            Mills = extended.StartMills,
            SrvCreated = extended.CreatedAt.ToMills(),
            SrvModified = extended.ModifiedAt.ToMills(),
            EventType = TreatmentUploadedEventType.Of(extended.AdditionalProperties) ?? TreatmentTypes.ComboBolus,
            PreBolus = TreatmentUploadedPreBolus.Of(extended.AdditionalProperties),
            UtcOffset = extended.UtcOffset,
            DataSource = extended.DataSource,
            AdditionalProperties = TreatmentClientId.ToTreatment(extended.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(extended.AdditionalProperties),
        };
        TempBasalUploadedFields.Restore(treatment, extended);
        ExtendedBolusPart.Restore(treatment, extended);
        UploadedRest.Restore(treatment, extended.AdditionalProperties, UploadedRest.DoseOf(extended));
        return treatment;
    }

    /// <summary>
    /// The id the temp basal of row <paramref name="id"/> is served under. A caller-supplied ObjectId
    /// round-trips via <paramref name="legacyId"/>; otherwise it is the UUID, which serializes to a
    /// range-resolvable ObjectId. Update paths re-key to the stored legacy id before re-decomposing, so a
    /// PATCH updates in place.
    /// </summary>
    public static string ServedId(Guid id, string? legacyId) =>
        MongoObjectId.IsObjectId(legacyId) ? legacyId! : id.ToString();

    /// <summary>
    /// Converts multiple TempBasals to Treatments.
    /// </summary>
    /// <param name="tempBasals">The TempBasals to convert</param>
    /// <returns>Collection of Treatment objects</returns>
    public static IEnumerable<Treatment> ToTreatments(IEnumerable<TempBasal> tempBasals)
    {
        return tempBasals.Select(ToTreatment);
    }
}
