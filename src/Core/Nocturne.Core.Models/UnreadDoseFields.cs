using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Core.Models;

/// <summary>Finds the dose fields of a document that its <see cref="Treatment"/> could not take.</summary>
public static class UnreadDoseFields
{
    /// <summary>The <see cref="Treatment.UnreadDoses"/> of a <paramref name="treatment"/> read from <paramref name="document"/>.</summary>
    public static UnreadDoses Of(JsonElement document, Treatment treatment) =>
        (HoldsUntakenInsulin(document, treatment) ? UnreadDoses.Insulin : UnreadDoses.None)
        | (treatment.Carbs is null && Given(document, "carbs") is not null ? UnreadDoses.Carbs : UnreadDoses.None)
        | (HoldsUnreadRate(document, treatment) ? UnreadDoses.Rate : UnreadDoses.None);

    /// <summary>
    /// The fields of <paramref name="treatment"/> that say how much was delivered or eaten and were sent as something that
    /// is no number, so it is stored without them. Empty when none of its dose is lost.
    /// </summary>
    public static IReadOnlyList<string> LeftOut(Treatment treatment)
    {
        var unread = treatment.UnreadDoses;
        var isTempBasal = TreatmentTypes.IsTempBasal(treatment.EventType);
        List<string> fields = [];
        if (unread.HasFlag(UnreadDoses.Insulin))
            fields.Add("insulin");
        if (unread.HasFlag(UnreadDoses.Carbs))
            fields.Add("carbs");
        if (unread.HasFlag(UnreadDoses.Rate)
            || (isTempBasal && treatment is { RateIsUnread: true, Rate: null, Percent: null }))
            fields.Add("basal rate");
        if (isTempBasal && treatment is { DurationIsUnread: true, DurationInMilliseconds: not > 0 })
            fields.Add("duration");
        return fields;
    }

    private static readonly string[] DoseFields =
        ["insulin", "amount", "carbs", "absolute", "percent", "rate", "duration", "durationInMilliseconds"];

    /// <summary>
    /// Keeps the dose fields of <paramref name="document"/>, which <paramref name="treatment"/> was read from or changed
    /// by, that are no number (<see cref="Treatment.UnreadDosesAsSent"/>).
    /// </summary>
    public static void KeepSent(Treatment treatment, JsonElement document)
    {
        Dictionary<string, JsonElement>? sent = null;
        foreach (var property in document.EnumerateObject())
        {
            if (IsDoseField(property) && IsNoNumber(property.Value))
                (sent ??= new(StringComparer.Ordinal))[property.Name] = property.Value.Clone();
        }

        treatment.UnreadDosesAsSent = sent;
    }

    /// <remarks>By its raw name, since the name of another field may hold half a surrogate pair, which cannot be read.</remarks>
    private static bool IsDoseField(JsonProperty property)
    {
        foreach (var field in DoseFields)
        {
            if (Ascii.EqualsIgnoreCase(JsonMarshal.GetRawUtf8PropertyName(property), field))
                return true;
        }

        return false;
    }

    private static bool IsNoNumber(JsonElement value)
    {
        try
        {
            return IsGiven(value) && !IsRead(value);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>Whether a temp basal read with no rate and no percent was sent one, or the insulin to work it out from, that is no number.</summary>
    public static bool LacksSentRate(JsonElement document, Treatment treatment) =>
        TreatmentTypes.IsTempBasal(treatment.EventType) && treatment.Rate is null && treatment.Percent is null
        && (Given(document, "absolute") is not null || Given(document, "percent") is not null
            || (treatment.Insulin is null && Given(document, "insulin") is not null));

    /// <summary>
    ///     A temp basal is stored by its rate, or its percent of the scheduled one, so it loses insulin only when it
    ///     has neither.
    /// </summary>
    private static bool HoldsUntakenInsulin(JsonElement document, Treatment treatment)
    {
        if (treatment.Insulin is not null)
            return false;
        if (TreatmentTypes.IsTempBasal(treatment.EventType))
            return treatment.Rate is null && treatment.Percent is null && Given(document, "insulin") is not null;

        return Given(document, "insulin") is not null || (Given(document, "amount") is { } amount && !IsZero(amount));
    }

    /// <remarks>
    ///     The document is asked, since <see cref="Treatment.Absolute"/> and <see cref="Treatment.Rate"/> stand in for each
    ///     other. A temp basal sent with a length of zero is a cancel, which delivers nothing at any rate, and one whose
    ///     length cannot be read delivers an unknown amount at any rate.
    /// </remarks>
    private static bool HoldsUnreadRate(JsonElement document, Treatment treatment)
    {
        if (!TreatmentTypes.IsTempBasal(treatment.EventType))
            return false;
        var duration = treatment.DurationInMilliseconds is null or 0 ? Given(document, "duration") : null;
        if (duration is { } length)
        {
            if (IsZero(length))
                return false;
            if (treatment.DurationInMilliseconds is null && !IsRead(length))
                return true;
        }

        if (Given(document, "absolute") is { } absolute)
            return !IsRead(absolute);
        if (treatment.Percent is not null)
            return false;

        return Given(document, "rate") is { } rate ? !IsRead(rate) : Given(document, "percent") is not null;
    }

    private static readonly JsonSerializerOptions NumberOptions = new() { Converters = { new FlexibleNullableDoubleConverter() } };

    private static bool IsRead(JsonElement value) => value.Deserialize<double?>(NumberOptions) is not null;

    /// <summary>
    ///     The field <paramref name="name"/> in any case, as the models bind it, or null when the document has none, or
    ///     holds a null or blank text there.
    /// </summary>
    private static JsonElement? Given(JsonElement document, string name)
    {
        foreach (var property in document.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && IsGiven(property.Value))
                return property.Value;
        }

        return null;
    }

    private static bool IsGiven(JsonElement value) =>
        value.ValueKind != JsonValueKind.Null
        && !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()));

    private static bool IsZero(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble() == 0,
        JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number == 0,
        _ => false,
    };
}
