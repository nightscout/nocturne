namespace Nocturne.Core.Models;

/// <summary>
/// Carries the length a treatment was uploaded with, as <c>duration</c> and <c>durationInMilliseconds</c>, into the
/// record it is stored as, so AAPS reads both back as it sent them. It takes the milliseconds before the minutes.
/// </summary>
public static class UploadedLength
{
    /// <summary>The key a record keeps the exact length its uploader sent under.</summary>
    public const string ExactKey = "durationInMilliseconds";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment)
    {
        record = KeptField.Add(
            record, StateSpanMetadataExtensions.UploadedDurationKey, StateSpanMetadataExtensions.UploadedDurationOf(treatment));
        return KeptField.Add(record, ExactKey, treatment.ExactDuration);
    }

    public static long? ExactOf(IReadOnlyDictionary<string, object?>? record) => KeptField.Long(record, ExactKey);

    /// <summary>
    /// Keeps the length of carbs eaten over a time. The carb intake has no column for it, so the record keeps one no
    /// uploader sent too, whole (<see cref="Treatment.DisownDuration"/>). A length sent beside insulin is the bolus's.
    /// </summary>
    public static Dictionary<string, object?>? KeepOfCarbs(Dictionary<string, object?>? record, Treatment treatment)
    {
        if (treatment.LengthInMilliseconds == 0 || treatment.Insulin is > 0)
            return record;

        record = Keep(record, treatment);
        return treatment.HasSetDuration && StateSpanMetadataExtensions.UploadedDurationOf(treatment) is null
            ? KeptField.Add(record, StateSpanMetadataExtensions.UploadedDurationKey, treatment.DurationOnWire)
            : record;
    }

    /// <summary>Serves what <see cref="KeepOfCarbs"/> kept.</summary>
    public static void RestoreOfCarbs(Treatment treatment, IReadOnlyDictionary<string, object?>? record)
    {
        treatment.DurationInMilliseconds = ExactOf(record);
        treatment.Duration = KeptField.Double(record, StateSpanMetadataExtensions.UploadedDurationKey)
            ?? treatment.DurationInMilliseconds / 60_000.0;
        treatment.DurationIsUploaded = KeptField.Value(record, StateSpanMetadataExtensions.UploadedDurationKey) is not null;
    }
}
