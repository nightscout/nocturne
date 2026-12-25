using System.Globalization;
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
        if (ExtendedBolusPart.IsComboBolus(treatment.EventType))
            return ExtendedBolusPart.Of(treatment) is null && HoldsUnreadExtendedPart(document, treatment);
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

    /// <summary>
    ///     Whether a Combo Bolus gave insulin over time, or may have, and its rate or its length cannot be read. One that
    ///     says nothing of either, or a length of zero, has no such part.
    /// </summary>
    private static bool HoldsUnreadExtendedPart(JsonElement document, Treatment treatment)
    {
        var length = treatment.DurationInMilliseconds is null or 0 ? Given(document, "duration") : null;
        if ((length is null && treatment.DurationInMilliseconds is null or 0) || (length is { } sent && IsZero(sent)))
            return false;
        JsonElement?[] amounts = [Given(document, "relative"), Given(document, "enteredinsulin")];
        return amounts.Any(a => a is { } amount && !IsRead(amount))
            || (length is { } unread && !IsRead(unread) && amounts.Any(a => a is { } amount && !IsZero(amount)));
    }

    private static bool IsRead(JsonElement value) => value.Deserialize<double?>(NumberOptions) is not null;

    /// <summary>
    ///     The field <paramref name="name"/> in any case, as the models bind it, or null when the document has none, or
    ///     holds a null or blank text there.
    /// </summary>
    private static JsonElement? Given(JsonElement document, string name)
    {
        foreach (var property in document.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.Null
                && !(property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString())))
                return property.Value;
        }

        return null;
    }

    private static bool IsZero(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble() == 0,
        JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number == 0,
        _ => false,
    };
}
