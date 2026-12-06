using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries an uploader's own ids for a record between a <see cref="Treatment"/> and the V4 records it
/// decomposes into: the lowercase <c>id</c> (Trio's CoreData UUID), so the projected treatment still
/// answers the <c>DELETE /api/v1/treatments?find[id][$eq]=…</c> Trio edits and deletes with,
/// NSClient's <c>NSCLIENT_ID</c>, which Nightscout's socket <c>dbAdd</c> finds a re-sent record by,
/// and xDrip+'s <c>uuid</c>; <see cref="TreatmentFallbackKey"/> matches a re-send by each of them.
/// </summary>
/// <remarks>
/// Legacy Nightscout keeps each as a plain, non-unique field, and so must we: none is an identity
/// (<see cref="Treatment.Id"/>). Trio stamps every carb equivalent of one fat/protein entry with the
/// same <c>id</c>, so keying the upsert on it would collapse them into one record. A content-derived
/// identity hashes them beside the content, so two client records with the same content keep two
/// records; for rows stored before it did, see <see cref="IsDifferentRecord"/>.
/// </remarks>
public static class TreatmentClientId
{
    public const string Field = "id";

    public const string NsClientIdField = "NSCLIENT_ID";

    public const string UuidField = "uuid";

    /// <summary>The client id fields, in the order <see cref="AllOf(Treatment)"/> reads them.</summary>
    public static IReadOnlyList<string> Fields { get; } = [Field, NsClientIdField, UuidField];

    public static Dictionary<string, object?>? ToRecord(Treatment treatment)
    {
        var sent = KeptField.Nullable(treatment.AdditionalProperties);
        Dictionary<string, object?>? record = null;
        foreach (var field in Fields)
            record = KeptField.Add(record, field, KeptField.Value(sent, field));
        return record;
    }

    public static Dictionary<string, object>? ToTreatment(IReadOnlyDictionary<string, object?>? record)
    {
        Dictionary<string, object>? kept = null;
        foreach (var field in Fields)
        {
            if (KeptField.Value(record, field) is { } id)
                (kept ??= new())[field] = id;
        }
        return kept;
    }

    public static void KeepInMetadata(IDictionary<string, object> metadata, Treatment treatment) =>
        KeptField.CopyInto(metadata, ToRecord(treatment));

    public static void RestoreFromMetadata(Treatment treatment, IDictionary<string, object>? metadata) =>
        Restore(treatment, ToTreatment(KeptField.OfMetadata(metadata)));

    /// <summary>
    /// Gives <paramref name="update"/> each client id <paramref name="stored"/> holds that the update
    /// names none of, so a replace that omits one does not strand the record from its client.
    /// </summary>
    public static void KeepStored(Treatment update, Treatment stored)
    {
        // NIGHTSCOUT-COMPAT: Nightscout's PUT replaces the whole document and drops a client id the
        // new one omits. Trio edits and deletes a record by its id, so dropping it strands the record.
        var sent = ToTreatment(ToRecord(update));
        foreach (var (field, id) in ToTreatment(ToRecord(stored)) ?? [])
        {
            if (sent?.ContainsKey(field) != true)
                (update.AdditionalProperties ??= new())[field] = id;
        }
    }

    /// <summary>
    /// The client ids <paramref name="treatment"/> carries as JSON strings, by field. Nightscout purifies
    /// every document it stores, so a stored id is cleaned as any other stored string is.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> TextIds(Treatment treatment)
    {
        foreach (var field in Fields)
        {
            if (treatment.AdditionalProperties?.GetValueOrDefault(field)
                    is string or JsonElement { ValueKind: JsonValueKind.String }
                && KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), field) is { Length: > 0 } text)
                yield return new(field, text);
        }
    }

    /// <summary>
    /// Replaces the client id <paramref name="field"/> names with <paramref name="text"/> when it
    /// differs. False when <paramref name="field"/> is not a client id.
    /// </summary>
    public static bool SetTextId(Treatment treatment, string field, string? text)
    {
        if (!Fields.Contains(field))
            return false;

        if (treatment.AdditionalProperties is { } extra
            && KeptField.AnyKindAsText(KeptField.Nullable(extra), field) != text)
            extra[field] = text ?? string.Empty;
        return true;
    }

    /// <summary>The <c>NSCLIENT_ID</c> <paramref name="treatment"/> carries, as text whatever its kind, or null.</summary>
    public static string? NsClientIdOf(Treatment treatment) =>
        KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), NsClientIdField);

    /// <summary>The <c>uuid</c> <paramref name="treatment"/> carries, as text whatever its kind, or null.</summary>
    public static string? UuidOf(Treatment treatment) =>
        KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), UuidField);

    private static void Restore(Treatment treatment, Dictionary<string, object>? kept)
    {
        foreach (var (field, id) in kept ?? [])
            (treatment.AdditionalProperties ??= new())[field] = id;
    }

    /// <summary>The client id <paramref name="treatment"/> carries, or null.</summary>
    public static string? Of(Treatment treatment) =>
        KeptField.AnyKindAsText(KeptField.Nullable(treatment.AdditionalProperties), Field);

    /// <summary>
    /// Each client id <paramref name="treatment"/> carries as text, by <see cref="Fields"/>, null where
    /// it carries none or an empty one.
    /// </summary>
    public static IReadOnlyList<string?> AllOf(Treatment treatment)
    {
        var sent = KeptField.Nullable(treatment.AdditionalProperties);
        return [.. Fields.Select(field => NonEmpty(KeptField.AnyKindAsText(sent, field)))];
    }

    /// <summary>
    /// As <see cref="AllOf(Treatment)"/>, inside a serialized object that holds them as a record's
    /// additional properties or a span's metadata do.
    /// </summary>
    public static IReadOnlyList<string?> AllOf(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return None;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return None;

        return [.. Fields.Select(field => doc.RootElement.TryGetProperty(field, out var id)
            ? NonEmpty(KeptField.AnyKindAsText(id))
            : null)];
    }

    /// <summary>A null at each of <see cref="Fields"/>: what a record that keeps no client ids holds.</summary>
    public static IReadOnlyList<string?> None { get; } = [.. Fields.Select(_ => (string?)null)];

    private static string? NonEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>Marks a legacy id the decomposer derived from a treatment's content.</summary>
    public const string SyntheticIdPrefix = "syn-";

    /// <summary>Whether <paramref name="legacyId"/> was derived from a treatment's content rather than sent by its client.</summary>
    public static bool IsSynthetic(string legacyId) =>
        legacyId.StartsWith(SyntheticIdPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Whether two records that share <paramref name="legacyId"/> are nonetheless different client
    /// records: some client id (<see cref="AllOf(Treatment)"/>) is on both with other text. A synthetic
    /// id hashes the client ids, so only rows stored under the content alone, before it did
    /// (<c>TreatmentDecomposer.ContentId</c>), share one across client records: a Trio edit, which
    /// re-uploads under a fresh <c>id</c> with the deleted entry's time and values, or another record
    /// with the same content. A user tombstone or a stored row there must not swallow it. An
    /// <c>_id</c> or <c>syncIdentifier</c> is the uploader naming the record, and the user's delete of
    /// it stands. A side without a client id (a row stored before it was kept, an uploader that sends
    /// none) is taken to be the same record.
    /// </summary>
    public static bool IsDifferentRecord(string legacyId, IReadOnlyList<string?> incoming, IReadOnlyList<string?> stored) =>
        IsSynthetic(legacyId)
        && incoming.Zip(stored).Any(pair =>
            pair.First is not null && pair.Second is not null
            && !string.Equals(pair.First, pair.Second, StringComparison.Ordinal));
}
