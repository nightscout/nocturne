namespace Nocturne.Core.Models;

/// <summary>
/// Carries the length a treatment was uploaded with, as <c>duration</c> and <c>durationInMilliseconds</c>, into the
/// record it is stored as, so AAPS reads both back as it sent them.
/// </summary>
public static class UploadedLength
{
    /// <summary>The key a record keeps the exact length its uploader sent under.</summary>
    public const string ExactKey = "durationInMilliseconds";

    public static Dictionary<string, object?>? Keep(Dictionary<string, object?>? record, Treatment treatment)
    {
        var minutes = StateSpanMetadataExtensions.UploadedDurationOf(treatment);
        if (minutes is { } sent && treatment.DurationInMilliseconds is > 0 and var exact && Disagree(exact, sent))
            minutes = Math.Round(exact / 60_000.0);
        record = KeptField.Add(record, StateSpanMetadataExtensions.UploadedDurationKey, minutes);
        return KeptField.Add(record, ExactKey, treatment.DurationInMilliseconds);
    }

    /// <summary>
    /// Whether the two say different lengths, a minute or more apart, which only an edit that did not know the
    /// milliseconds leaves. Two that both end past every date agree: AAPS cuts each at a limit of its own
    /// (<see cref="SentDuration.EndOf(Treatment)"/>).
    /// </summary>
    public static bool Disagree(long exact, double minutes) =>
        Math.Abs(exact / 60_000.0 - minutes) >= 1
        && (SentDuration.EndOf(0, minutes) is not null || SentDuration.EndOf(0, exact / 60_000.0) is not null);

    public static long? ExactOf(IReadOnlyDictionary<string, object?>? record) => KeptField.Long(record, ExactKey);

    /// <summary>
    /// Keeps the length of carbs eaten over a time. The carb intake has no column for it, so the record keeps one no
    /// uploader sent too, whole (<see cref="Treatment.DisownDuration"/>). A length sent beside insulin is the bolus's, and one
    /// with an extended part (<see cref="ExtendedBolusPart"/>) is that part's.
    /// </summary>
    public static Dictionary<string, object?>? KeepOfCarbs(Dictionary<string, object?>? record, Treatment treatment)
    {
        if (treatment.LengthInMilliseconds == 0 || treatment.Insulin is > 0 || ExtendedBolusPart.Of(treatment) is not null)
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
