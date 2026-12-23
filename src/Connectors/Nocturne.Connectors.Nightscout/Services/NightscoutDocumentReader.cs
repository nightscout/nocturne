using System.Globalization;
using System.Text.Json;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

/// <summary>
///     One read of a Nightscout collection, by the connector or by an import: every document it serves is
///     taken through <see cref="Read"/>, page by page, so both callers read a document the same way. A number
///     or a boolean in a string is read as the value, a <c>null</c> number as zero or absent, an
///     <c>identifier</c> into <see cref="ProcessableDocumentBase.UpstreamIdentifier"/>, and a treatment's
///     insulin from <c>insulin</c> alone (<see cref="UpstreamIdentityJson.ReadOptions"/>). A profile or a food
///     write-back sent has the id of its record.
/// </summary>
/// <remarks>It holds every <c>_id</c> the read has served, so one reader serves one read of one collection.</remarks>
public sealed class NightscoutDocumentReader<T>
    where T : class
{
    private readonly IdentifierCopies _copies = new();

    /// <summary>
    ///     Reads a page's documents, each on its own, so one that cannot be read costs no other. What an
    ///     unreadable document means is the caller's to decide.
    /// </summary>
    /// <param name="documents">The page as Nightscout served it.</param>
    /// <param name="takes">
    ///     Whether the caller takes a document it can read. One it turns away does not count as served, since a copy
    ///     left out for it (<see cref="Applies"/>) would leave the record out altogether. Null takes every document.
    /// </param>
    public NightscoutDocumentPage<T> Read(IReadOnlyList<JsonElement> documents, Func<T, bool>? takes = null)
    {
        var read = new List<T>(documents.Count);
        var unreadable = new List<UnreadableDocument>();
        var sent = new HashSet<T>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < documents.Count; i++)
        {
            string? path = null;
            try
            {
                if (documents[i].Deserialize<T>(UpstreamIdentityJson.ReadOptions) is { } document)
                {
                    if (document is Entry entry)
                        TakeEditedReading(entry);
                    if (document is Treatment treatment)
                        treatment.UnreadDoses = UnreadDoseFields.Of(documents[i], treatment);
                    if (TakeRecordId(document, documents[i]))
                        sent.Add(document);
                    read.Add(document);
                    continue;
                }
            }
            catch (JsonException ex)
            {
                path = ex.Path ?? "$";
            }

            unreadable.Add(new UnreadableDocument(i, RawIdOf(documents[i]), path));
            _copies.Serve(UpstreamText.Of(documents[i], "_id"));
        }

        _copies.Read(read.Where(d => takes is null || takes(d)).OfType<ProcessableDocumentBase>());
        if (sent.Count > 0)
        {
            var records = sent.Select(UpsertedId).ToHashSet(StringComparer.Ordinal);
            read.RemoveAll(document => !sent.Contains(document) && records.Contains(LegacyIdCase.Stored(UpsertedId(document))));
        }

        return new NightscoutDocumentPage<T>([.. read], unreadable);
    }

    /// <summary>
    ///     Gives a profile or a food write-back sent the id of its record
    ///     (<see cref="UpstreamObjectId.RecordOf"/>), so it is read as that record and not as a second one.
    /// </summary>
    /// <returns>Whether it is one. The page then leaves out an older copy under the record's id itself.</returns>
    private static bool TakeRecordId(T document, JsonElement source)
    {
        if (document is not (Profile or Food)
            || UpstreamObjectId.RecordOf(UpsertedId(document), UpstreamText.Of(source, "identifier")) is not { } recordId)
            return false;

        if (document is Profile profile)
        {
            profile.Id = recordId;
            profile.ExtensionData?.Remove("identifier");
        }
        else if (document is Food food)
        {
            food.Id = recordId;
        }

        return true;
    }

    private static string? UpsertedId(T document) => document switch
    {
        Profile profile => profile.Id,
        Food food => food.Id,
        _ => null,
    };

    /// <summary>
    ///     Whether <paramref name="document"/> is the copy of its record that counts: false for one that names
    ///     the record by its <c>identifier</c> once this read has served the record's own <c>_id</c>
    ///     (<see cref="IdentifierCopies"/>). The <c>_id</c> of a document that could not be read counts as served.
    /// </summary>
    public bool Applies(T document) => document is not ProcessableDocumentBase identified || !_copies.Shadows(identified);

    /// <summary>
    ///     The <c>_id</c> of the record <paramref name="document"/> names by its <c>identifier</c>, while this read
    ///     has not served it; null for any other document. A caller that can still be served that record keeps the
    ///     document back, since a copy stored before its record is a second one.
    /// </summary>
    public string? AwaitedRecord(T document) =>
        document is ProcessableDocumentBase identified && IdentifierCopies.NamesAnother(identified) && !_copies.Shadows(identified)
            ? identified.UpstreamIdentifier
            : null;

    /// <summary>Counts <paramref name="id"/> as served: the source is known to hold it, though this read has not come to it.</summary>
    public void Serve(string id) => _copies.Serve(id);

    private static string? RawIdOf(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object
        && document.TryGetProperty("_id", out var id)
        && id.ValueKind != JsonValueKind.Null
            ? id.GetRawText()
            : null;

    /// <summary>
    ///     Reads an entry's value from the field Nightscout shows and edits. Write-back sends that value as
    ///     <c>mgdl</c> too, which Nightscout keeps as sent when the <c>sgv</c> or <c>mbg</c> is changed there.
    /// </summary>
    private static void TakeEditedReading(Entry entry)
    {
        if ((entry.Type == "mbg" ? entry.Mbg : entry.Sgv) is > 0 and var shown && entry.Mgdl != 0)
            entry.Mgdl = shown;
    }
}

/// <summary>What <see cref="NightscoutDocumentReader{T}.Read"/> made of a page: the documents it read, and those it could not.</summary>
public sealed record NightscoutDocumentPage<T>(T[] Documents, IReadOnlyList<UnreadableDocument> Unreadable);

/// <summary>A document that could not be read. It names where the document sat and nothing of its body, which is health data.</summary>
/// <param name="Index">Its position on the page.</param>
/// <param name="RawId">Its <c>_id</c> as JSON text, or null when it has none.</param>
/// <param name="Path">The JSON path that could not be read, or null when the document was null.</param>
public sealed record UnreadableDocument(int Index, string? RawId, string? Path);

/// <summary>Finds the dose fields of a document that its <see cref="Treatment"/> could not take.</summary>
internal static class UnreadDoseFields
{
    /// <summary>The <see cref="Treatment.UnreadDoses"/> of a <paramref name="treatment"/> read from <paramref name="document"/>.</summary>
    public static UnreadDoses Of(JsonElement document, Treatment treatment) =>
        (HoldsUntakenInsulin(document, treatment) ? UnreadDoses.Insulin : UnreadDoses.None)
        | (treatment.Carbs is null && Given(document, "carbs") is not null ? UnreadDoses.Carbs : UnreadDoses.None)
        | (HoldsUnreadRate(document, treatment) ? UnreadDoses.Rate : UnreadDoses.None);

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

    private static bool IsRead(JsonElement value) => value.Deserialize<double?>(UpstreamIdentityJson.ReadOptions) is not null;

    /// <summary>The field <paramref name="name"/>, or null when the document has none, or holds a null or blank text there.</summary>
    private static JsonElement? Given(JsonElement document, string name) =>
        document.TryGetProperty(name, out var value)
        && value.ValueKind != JsonValueKind.Null
        && !(value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))
            ? value
            : null;

    private static bool IsZero(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble() == 0,
        JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number == 0,
        _ => false,
    };
}

/// <summary>A field of a document as Nightscout served it, read without the document's model.</summary>
internal static class UpstreamText
{
    /// <summary>The text of <paramref name="name"/>, or null when the document has none or it is not text.</summary>
    public static string? Of(JsonElement document, string name) =>
        document.ValueKind == JsonValueKind.Object
        && document.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
