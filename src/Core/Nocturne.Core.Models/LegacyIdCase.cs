namespace Nocturne.Core.Models;

/// <summary>
/// The one case rule for legacy ids: a uuid-shaped id, 36-char dashed or 32-char dashless hex in
/// either case, is stored, read and compared in lower case; any other id (an ObjectId, free text) is
/// kept exactly as sent.
/// </summary>
/// <remarks>
/// One stored form lets every uuid lookup be an exact match, which the <c>(tenant_id, legacy_id)</c>
/// indexes serve. An upstream Nightscout keeps the case its uploader sent, so a comparison with an
/// upstream copy goes through <see cref="NamesUpstream"/> or <see cref="UpstreamForms"/> instead.
/// </remarks>
public static class LegacyIdCase
{
    /// <summary><see cref="IsUuidShaped"/> as a POSIX regular expression, for SQL that finds what <see cref="Stored"/> would change.</summary>
    public const string UuidShapedPattern = "^(" + UuidPatternBody + ")$";

    private const string UuidPatternBody =
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}";

    /// <summary>Whether <paramref name="id"/> is a uuid in the dashed or dashless form, in either case.</summary>
    public static bool IsUuidShaped(string? id) => id?.Length switch
    {
        36 => IsDashedUuid(id),
        32 => IsHex(id),
        _ => false,
    };

    /// <summary>
    /// <paramref name="id"/> as it is stored, read and compared: what a client sent becomes this at the
    /// documents it arrives in, and a row becomes this when it is saved or read.
    /// </summary>
    public static string? Stored(string? id) => IsUuidShaped(id) ? id!.ToLowerInvariant() : id;

    /// <summary>
    /// <see cref="UuidShapedPattern"/> for a key that is the document id alone or the document id and a
    /// <c>:</c> and a store name (<see cref="DocumentKey"/>), for SQL that finds what <see cref="StoredDocumentKey"/> would change.
    /// </summary>
    public const string DocumentKeyPattern = "^(" + UuidPatternBody + ")(:.*)?$";

    /// <summary>The key a profile document's row is stored under: <paramref name="documentId"/> under <see cref="Stored"/>, a <c>:</c>, then <paramref name="store"/> as it is.</summary>
    public static string DocumentKey(string documentId, string store) => Stored(documentId) + ":" + store;

    /// <summary>
    /// <paramref name="key"/> as a profile table stores it: a <see cref="DocumentKey"/> with its document id (the part
    /// before the first colon) under <see cref="Stored"/>, and its store name as it is; any other key under <see cref="Stored"/>.
    /// </summary>
    public static string? StoredDocumentKey(string? key) =>
        key?.IndexOf(':') is >= 0 and var colon ? Stored(key[..colon]) + key[colon..] : Stored(key);

    /// <summary>The document id of a profile row keyed <paramref name="key"/>: the part before the first colon, or all of it.</summary>
    public static string DocumentIdOf(string key) => key.IndexOf(':') is >= 0 and var colon ? key[..colon] : key;

    /// <summary>The values a query matches the legacy id column against for <paramref name="id"/>.</summary>
    /// <remarks>
    /// The upper-case form finds the rows the legacy id backfill job has not lower-cased: those that a version which stores
    /// an id as sent wrote, until the next run of the job, and a row in upper case whose id a row of another source holds in lower case.
    /// It can go, and this return <see cref="Stored"/> alone, once an instance can have neither.
    /// </remarks>
    public static IReadOnlyList<string> LookupForms(string id) =>
        IsUuidShaped(id) ? [id.ToLowerInvariant(), id.ToUpperInvariant()] : [id];

    /// <inheritdoc cref="LookupForms(string)"/>
    public static string[] LookupForms(IEnumerable<string> ids) =>
        [.. ids.SelectMany(LookupForms).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The values a query matches a key built from the legacy id <paramref name="id"/> against:
    /// <paramref name="derive"/> of each of <see cref="LookupForms(string)"/>, the stored form first.
    /// <paramref name="derive"/> builds the key from a legacy id as given, without <see cref="Stored"/>.
    /// </summary>
    public static IReadOnlyList<string> DerivedLookupForms(string id, Func<string, string> derive) =>
        [.. LookupForms(id).Select(derive).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The values a query matches a profile row's key against: <see cref="LookupForms(string)"/> of a key that is a
    /// document id alone, and, of a <see cref="DocumentKey"/>, the stored form and the one with its document id in upper case.
    /// </summary>
    public static IReadOnlyList<string> DocumentKeyLookupForms(string key) =>
        key.IndexOf(':') is >= 0 and var colon
            ? DerivedLookupForms(key[..colon], document => document + key[colon..])
            : LookupForms(key);

    /// <inheritdoc cref="DocumentKeyLookupForms(string)"/>
    public static string[] DocumentKeyLookupForms(IEnumerable<string> keys) =>
        [.. keys.SelectMany(DocumentKeyLookupForms).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// <see cref="UuidShapedPattern"/> after an optional <paramref name="prefix"/>: the keys a uuid legacy id
    /// becomes by prefixing it, which are stored in lower case as the id is.
    /// </summary>
    /// <param name="prefix">Lower case, with no character a POSIX regular expression reads as an operator.</param>
    public static string UuidShapedPatternAfter(string prefix) => "^(" + prefix + ")?" + UuidShapedPattern[1..];

    /// <summary>Whether an upstream copy's id <paramref name="upstream"/> names the stored <paramref name="legacyId"/>.</summary>
    public static bool NamesUpstream(string? upstream, string legacyId) =>
        upstream is not null && Stored(upstream) == Stored(legacyId);

    /// <summary>The spellings of <paramref name="legacyId"/> an upstream copy may be held under.</summary>
    public static IReadOnlyList<string> UpstreamForms(string legacyId) =>
        IsUuidShaped(legacyId)
            ? [.. new[] { legacyId, legacyId.ToLowerInvariant(), legacyId.ToUpperInvariant() }.Distinct(StringComparer.Ordinal)]
            : [legacyId];

    private static bool IsDashedUuid(string id)
    {
        for (var i = 0; i < id.Length; i++)
        {
            var dash = i is 8 or 13 or 18 or 23;
            if (dash ? id[i] != '-' : !char.IsAsciiHexDigit(id[i]))
                return false;
        }

        return true;
    }

    private static bool IsHex(string id)
    {
        foreach (var c in id)
        {
            if (!char.IsAsciiHexDigit(c))
                return false;
        }

        return true;
    }
}
