using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Nocturne.Core.Models;

/// <summary>
/// Helpers for presenting record identifiers as 24-character hex MongoDB ObjectIds on the
/// legacy V1/V3 API surface. AAPS validates every record id with a strict <c>[0-9a-f]{24}</c>
/// check and, on failure, falls back to parsing the id as a <c>Long</c> — a Nocturne UUID
/// (36 chars) satisfies neither and crashes the sync with <c>NumberFormatException</c>.
///
/// <para>The conversion is deterministic and reversible enough to round-trip: a UUID maps to
/// the first 24 hex chars of its canonical form, which <see cref="TryGetGuidPrefixRange"/>
/// turns back into a uuid range for lookup. A real incoming ObjectId is preserved verbatim.</para>
/// </summary>
public static class MongoObjectId
{
    /// <summary>The characters of an ObjectId.</summary>
    public const int Length = 24;

    /// <summary>
    /// The 24-character lowercase-hex shape AAPS's <c>isObjectId()</c> accepts. For an id Nocturne
    /// puts on the wire or sends upstream; an upstream id of another case is matched with
    /// <see cref="IsObjectIdAnyCase"/>.
    /// </summary>
    public static bool IsObjectId(string? value) => IsHex24(value, lowerOnly: true);

    /// <summary>
    /// The 24-character hex shape in either case, for matching an id an upstream Nightscout or an
    /// imported document holds, which may be upper or mixed case. An id sent to AAPS is held to
    /// <see cref="IsObjectId"/>.
    /// </summary>
    public static bool IsObjectIdAnyCase(string? value) => IsHex24(value, lowerOnly: false);

    private static bool IsHex24(string? value, bool lowerOnly)
    {
        if (value is null || value.Length != 24)
            return false;

        foreach (var c in value)
        {
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f' || (!lowerOnly && c is >= 'A' and <= 'F');
            if (!isHex)
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether the document <paramref name="id"/> names was stored before the one <paramref name="than"/> names. False
    /// when either is no ObjectId a MongoDB driver made, so that the order is not known.
    /// </summary>
    /// <remarks>
    /// Such an id begins with the second it was made in and ends with a counter. The other ids of its shape
    /// (<see cref="FromGuid"/>, <see cref="NewObjectId"/>, <see cref="Derive"/>) begin with something else, which mostly
    /// reads as a time before MongoDB existed or after <paramref name="now"/>.
    /// </remarks>
    public static bool IsOlder(string? id, string? than, DateTimeOffset now) =>
        IsMade(id, now) && IsMade(than, now) && string.Compare(id, than, StringComparison.OrdinalIgnoreCase) < 0;

    private static bool IsMade(string? id, DateTimeOffset now)
    {
        if (!IsObjectIdAnyCase(id))
            return false;

        var made = uint.Parse(id.AsSpan(0, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return made >= FirstMongoDbRelease && made <= (now + TimeSpan.FromDays(1)).ToUnixTimeSeconds();
    }

    /// <summary>1 January 2009, in Unix seconds.</summary>
    private const uint FirstMongoDbRelease = 1_230_768_000;

    /// <summary>
    /// The first 24 hex chars of a UUID's canonical (dashless) form. Reversible to a uuid range
    /// via <see cref="TryGetGuidPrefixRange"/>.
    /// </summary>
    public static string FromGuid(Guid id) => id.ToString("N").Substring(0, 24);

    /// <summary>
    /// A fresh uuid whose <see cref="FromGuid"/> is what <paramref name="id"/> is served as (<see cref="Coerce"/>), for
    /// a row that keeps no legacy id: it is found by the id it was uploaded with as by its own
    /// (<see cref="TryGetUploadedIdRange"/>).
    /// </summary>
    public static Guid NewRowId(string id) =>
        Guid.ParseExact(Coerce(id) + RandomNumberGenerator.GetHexString(8, lowercase: true), "N");

    /// <summary>The uuid range that holds each <see cref="NewRowId"/> of <paramref name="id"/>. False for an empty id.</summary>
    public static bool TryGetUploadedIdRange(string? id, out Guid low, out Guid high) =>
        TryGetGuidPrefixRange(Coerce(id), out low, out high);

    /// <summary>
    /// A fresh ObjectId for a record uploaded without an id. Stored as its legacy id, it is the id
    /// every surface puts on the wire verbatim, so later lookups and write-back resolve it directly.
    /// </summary>
    /// <remarks>
    /// The UUID v7 version nibble is zeroed so the id fails <see cref="IsGuidPrefixShaped"/>: it names
    /// no stored uuid, so the uuid range lookup that shape gates would only ever miss.
    /// </remarks>
    public static string NewObjectId() => string.Create(24, Guid.CreateVersion7(), static (chars, guid) =>
    {
        FromGuid(guid).AsSpan().CopyTo(chars);
        chars[12] = '0';
    });

    /// <summary>
    /// The ObjectId a record uploaded without an id is stored under when every upload of the same
    /// record must land on the same id, in any process and on any replica: the first 24 hex chars of
    /// the SHA-256 of <paramref name="key"/>, its version nibble zeroed as <see cref="NewObjectId"/>
    /// zeroes it.
    /// </summary>
    /// <remarks>
    /// <see cref="string.GetHashCode()"/> is seeded per process, so an id built from it names another
    /// record after a restart.
    /// </remarks>
    public static string Derive(string key) => string.Create(24, key, static (chars, key) =>
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        Convert.ToHexStringLower(hash.AsSpan(0, 12)).AsSpan().CopyTo(chars);
        chars[12] = '0';
    });

    /// <summary>
    /// Coerces any identifier into a 24-hex ObjectId for the wire:
    /// an existing ObjectId passes through, a UUID becomes its 24-hex prefix, and anything else
    /// (e.g. a synthetic or non-UUID legacy id) is hashed deterministically to 24 hex.
    /// Null/empty is returned unchanged so callers can keep their own null handling.
    /// </summary>
    public static string? Coerce(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return id;

        if (IsObjectId(id))
            return id;

        if (Guid.TryParse(id, out var guid))
            return FromGuid(guid);

        // Any other id hashes to a stable 24-hex value so the wire is always AAPS-safe.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        return Convert.ToHexStringLower(hash.AsSpan(0, Length / 2));
    }

    /// <summary>
    /// <see cref="Coerce"/> of <paramref name="id"/> where that does not turn back into the id, so a record is found by
    /// it only where it is stored beside the key; otherwise null. A hash never turns back, nor does the prefix of a
    /// uuid that is not <see cref="IsGuidPrefixShaped"/> or that is written another way than a legacy id is stored.
    /// </summary>
    public static string? HashOf(string? id)
    {
        if (string.IsNullOrEmpty(id) || IsObjectId(id))
            return null;

        var wireId = Coerce(id);
        return LegacyIdCase.IsUuidShaped(id) && IsGuidPrefixShaped(wireId) ? null : wireId;
    }

    /// <summary>
    /// Whether an ObjectId has the shape <see cref="FromGuid"/> produces: a UUID's version nibble at
    /// index 12 and its RFC 4122 variant at index 16. A cheap filter ahead of a uuid range lookup;
    /// most real ObjectIds fail it, since those positions are a per-process random value.
    /// </summary>
    public static bool IsGuidPrefixShaped(string? objectId)
        => IsObjectId(objectId)
           && objectId![12] is >= '1' and <= '8'
           && objectId[16] is '8' or '9' or 'a' or 'b';

    /// <summary>
    /// Whether <paramref name="id"/> names a row by its version 7 uuid, in canonical form or as what <see cref="FromGuid"/>
    /// gives it. Such an id begins with a time in milliseconds, <c>01</c> until the year 2039, where one a MongoDB driver
    /// made since 2009 begins with its seconds, so no upload of such a driver has this shape.
    /// </summary>
    public static bool IsStoredRowId(string? id)
    {
        var prefix = Guid.TryParse(id, out var uuid) && id == uuid.ToString() ? FromGuid(uuid) : id;
        return IsGuidPrefixShaped(prefix) && prefix![12] == '7' && prefix.StartsWith("01", StringComparison.Ordinal);
    }

    /// <summary>
    /// Turns a 24-hex ObjectId derived from a UUID back into the uuid range that contains the
    /// source record: <c>[objectId + "00000000", objectId + "ffffffff"]</c>. Postgres orders
    /// <c>uuid</c> byte-wise (= hex-prefix order), so a range query selects the source UUID.
    /// Returns false when the input is not a valid ObjectId.
    /// </summary>
    public static bool TryGetGuidPrefixRange(string? objectId, out Guid low, out Guid high)
    {
        low = default;
        high = default;
        if (!IsObjectId(objectId))
            return false;

        low = Guid.ParseExact(objectId + "00000000", "N");
        high = Guid.ParseExact(objectId + "ffffffff", "N");
        return true;
    }

    /// <summary>
    /// The uuid range a record's own id can be named by on the wire, where the record carries no
    /// legacy id: its uuid in canonical form (a single-uuid range), or the 24-hex prefix
    /// <see cref="FromGuid"/> derives from it. False for any other id, including an ObjectId without
    /// the <see cref="IsGuidPrefixShaped"/> shape and a uuid in any non-canonical spelling, since
    /// neither is a form Nocturne puts on the wire.
    /// </summary>
    public static bool TryGetOwnIdRange(string? id, out Guid low, out Guid high)
    {
        if (Guid.TryParse(id, out var uuid) && id == uuid.ToString())
        {
            low = high = uuid;
            return true;
        }

        if (IsGuidPrefixShaped(id))
            return TryGetGuidPrefixRange(id, out low, out high);

        low = high = default;
        return false;
    }
}
