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

    /// <summary>
    ///     The doses a <paramref name="document"/> holds that no treatment could be read from at all. An amount of 0 is
    ///     none, but a rate of 0 is one: the pump then gives less than its schedule, unless the length is 0 too, a cancel.
    /// </summary>
    public static UnreadDoses HeldBy(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object)
            return UnreadDoses.None;

        bool Holds(string name) => Given(document, name) is { } value && !IsZero(value);
        return (Holds("insulin") || Holds("amount") ? UnreadDoses.Insulin : UnreadDoses.None)
            | (Holds("carbs") ? UnreadDoses.Carbs : UnreadDoses.None)
            | (HoldsRate() ? UnreadDoses.Rate : UnreadDoses.None);

        bool HoldsRate() =>
            !(Given(document, "duration") is { } length && IsZero(length))
            && (Given(document, "absolute") is not null || Given(document, "rate") is not null || Holds("percent"));
    }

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

    private static readonly HashSet<string> DoseFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "insulin", "amount", "carbs", "absolute", "percent", "rate", "duration", "durationInMilliseconds",
    };

    /// <summary>
    /// Keeps the dose fields of <paramref name="document"/>, which <paramref name="treatment"/> was read from or changed
    /// by, that are no number (<see cref="Treatment.UnreadDosesAsSent"/>).
    /// </summary>
    /// <param name="treatment">The treatment.</param>
    /// <param name="document">The document.</param>
    /// <param name="isRefused">
    /// Whether the reader that refused the document refuses this field of it. It reads fewer forms of a number than this
    /// does, and the first of two fields with one name is enough for it.
    /// </param>
    public static void KeepSent(Treatment treatment, JsonElement document, Func<JsonProperty, bool>? isRefused = null)
    {
        Dictionary<string, JsonElement>? sent = null;
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.EnumerateObject())
        {
            if (NameOf(property) is not { } name || !DoseFields.Contains(name) || refused.Contains(name))
                continue;
            if (isRefused?.Invoke(property) == true)
                refused.Add(name);
            if (refused.Contains(name) || IsNoNumber(property.Value))
            {
                (sent ??= new(StringComparer.OrdinalIgnoreCase))[name] = property.Value.Clone();
                read.Remove(name);
            }
            else if (IsGiven(property.Value))
            {
                sent?.Remove(name);
                read.Add(name);
            }
        }

        treatment.UnreadDosesAsSent = sent is { Count: > 0 } ? sent : null;
        treatment.ReadDosesAsSent = read;
    }

    /// <summary>
    /// The doses <see cref="KeepSent"/> kept of <paramref name="treatment"/> that no other field of the same write gives, as
    /// <see cref="LeftOut"/> words them. A write that changes a stored treatment is judged by this: what it could not read is
    /// not missing from the treatment, which holds the stored value. Of one that was <paramref name="refused"/> whole the
    /// other fields gave nothing either.
    /// </summary>
    public static IReadOnlyList<string> LostOfSent(Treatment treatment, bool refused = false)
    {
        if (treatment.UnreadDosesAsSent is not { } unread)
            return [];

        var isTempBasal = TreatmentTypes.IsTempBasal(treatment.EventType);
        List<string> lost = [];
        if (IsLost("insulin", "amount") && !(isTempBasal && IsRead(RateFields)))
            lost.Add("insulin");
        if (IsLost("carbs"))
            lost.Add("carbs");
        if (isTempBasal && IsLost(RateFields))
            lost.Add("basal rate");
        if (isTempBasal && IsLost("duration", "durationInMilliseconds"))
            lost.Add("duration");
        return lost;

        bool IsLost(params string[] fields) => fields.Any(unread.ContainsKey) && !IsRead(fields);
        bool IsRead(string[] fields) => !refused && fields.Any(field => treatment.ReadDosesAsSent.Contains(field, StringComparer.OrdinalIgnoreCase));
    }

    private static readonly string[] RateFields = ["absolute", "rate", "percent"];

    /// <summary>The name of <paramref name="property"/>, or null for one with half a surrogate pair, which cannot be read.</summary>
    private static string? NameOf(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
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
    /// Marks the rate of a temp basal whose insulin turned out to be a dose stored beside it, when the rate it was sent is
    /// no number. As it was read, that insulin still gave it one, so <see cref="LacksSentRate"/> did not.
    /// A pulled document has <see cref="UnreadDoses.Rate"/> for it, and keeps the fingerprint it was read with.
    /// </summary>
    public static void MarkRateBesideDose(Treatment treatment)
    {
        if (treatment is { InsulinIsDoseBesideTempBasal: true, Rate: null, Percent: null, UnreadDosesAsSent: { } unread }
            && !treatment.UnreadDoses.HasFlag(UnreadDoses.Rate)
            && RateFields.Any(unread.ContainsKey))
            treatment.Rate = double.NaN;
    }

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
