using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// The <c>_id</c> a profile or a food goes upstream under, and back to the record it names.
/// </summary>
/// <remarks>
/// <para>
/// Nightscout finds both by an ObjectId <c>_id</c> alone. 15.0.9 refuses any other with a 400; up to 15.0.6 a
/// POST stores one as a string no v1 write can change, a profile PUT of one fails, and a food PUT of one stores
/// another food each time. So a record under another id goes under the ObjectId every read of Nocturne serves for it,
/// with its own id as <c>identifier</c>, which every version stores as sent.
/// </para>
/// <para>
/// A copy an earlier POST left under the string stays upstream. The one beside it is the newer, and Nightscout serves
/// it as the current profile also when both start at one time: 15.0.9 sorts equal starts by <c>_id</c>, an
/// ObjectId above a string, and 15.0.6 reads the <c>startDate</c> index backwards, the last stored first. A
/// read of the site takes the newer (<see cref="NightscoutDocumentReader{T}"/>), and so does an import of its database.
/// </para>
/// </remarks>
public static class UpstreamObjectId
{
    public static string? Of(string? id) =>
        MongoObjectId.IsObjectIdAnyCase(id) ? id!.ToLowerInvariant() : MongoObjectId.Coerce(id);

    /// <summary>
    /// The id of the record write-back sent as a document under <paramref name="upstreamId"/> with
    /// <paramref name="identifier"/>; null for a document another writer made, whose <c>identifier</c> does not
    /// become its <c>_id</c>.
    /// </summary>
    public static string? RecordOf(string? upstreamId, string? identifier) =>
        !string.IsNullOrEmpty(identifier) && identifier != upstreamId && Of(identifier) == upstreamId
            ? LegacyIdCase.Stored(identifier)
            : null;
}
