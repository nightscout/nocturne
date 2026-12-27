using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the <c>eventType</c> a treatment was uploaded with onto a bolus or carb intake it
/// decomposes into, beside <see cref="TreatmentClientId"/>, so it is served back as Nightscout
/// stores it: an insulin-only Meal Bolus is a Meal Bolus, not the Correction Bolus a bolus reads as
/// on its own.
/// </summary>
/// <remarks>
/// Kept only where it differs from what the record is served as without it, so the many records
/// uploaded under that default carry nothing.
/// </remarks>
public static class TreatmentUploadedEventType
{
    public const string Field = "eventType";

    /// <summary>
    /// <paramref name="record"/> with the event type of <paramref name="treatment"/> added, or
    /// unchanged when it carries none or carries <paramref name="servedWithout"/>.
    /// </summary>
    public static Dictionary<string, object?>? AddTo(
        Dictionary<string, object?>? record, Treatment treatment, string servedWithout) =>
        KeptField.Add(
            record,
            Field,
            string.IsNullOrWhiteSpace(treatment.EventType)
            || string.Equals(treatment.EventType, servedWithout, StringComparison.Ordinal)
                ? null
                : treatment.EventType);

    /// <summary>The uploaded event type a record's additional properties hold, or null.</summary>
    public static string? Of(IReadOnlyDictionary<string, object?>? record) => KeptField.String(record, Field);

    /// <summary>
    /// The uploaded event type that <paramref name="record"/>, <paramref name="bolus"/> or the carbs of its meal, holds.
    /// Null when it calls the bolus automatic and a person has since said that it is not: a client that sends it back
    /// would make the bolus automatic again.
    /// </summary>
    public static string? For(Bolus bolus, IReadOnlyDictionary<string, object?>? record)
    {
        var uploaded = Of(record);
        return !bolus.Automatic
            && (string.Equals(uploaded, TreatmentTypes.Smb, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uploaded, TreatmentTypes.AutomaticBolus, StringComparison.OrdinalIgnoreCase))
            ? null
            : uploaded;
    }
}
