using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Nocturne.API.Services.Migration;

/// <summary>
/// A place in a MongoDB collection read in the order of its <c>_id</c>: the <c>_id</c> of the last document
/// taken, as text a checkpoint can hold.
/// </summary>
/// <remarks>
/// A collection can hold <c>_id</c>s of several types, as where one uploader sent text and another left the
/// ObjectId to the server. MongoDB sorts them all, by type and then by value, but <c>$gt</c> matches only the type
/// it is given, so the types that sort after it are asked for by name.
/// </remarks>
internal static class MongoIdPosition
{
    private const string Id = "_id";

    /// <summary>
    /// MongoDB's sort order of the types an <c>_id</c> can have; the types of one row compare by value. An array, a
    /// regular expression and an undefined value are refused as an <c>_id</c>, and naming the array here would make
    /// the query read the whole index.
    /// </summary>
    private static readonly BsonType[][] s_sortOrder =
    [
        [BsonType.MinKey],
        [BsonType.Null],
        [BsonType.Double, BsonType.Int32, BsonType.Int64, BsonType.Decimal128],
        [BsonType.String, BsonType.Symbol],
        [BsonType.Document],
        [BsonType.Binary],
        [BsonType.ObjectId],
        [BsonType.Boolean],
        [BsonType.DateTime],
        [BsonType.Timestamp],
        [BsonType.JavaScript],
        [BsonType.JavaScriptWithScope],
        [BsonType.MaxKey],
    ];

    /// <summary>The position after <paramref name="document"/>. BSON, so every type and value reads back as it was.</summary>
    public static string Of(BsonDocument document) =>
        Convert.ToBase64String(new BsonDocument(Id, document[Id]).ToBson());

    /// <summary>The filter for the documents that sort after <paramref name="position"/>; every document for null.</summary>
    public static BsonDocument After(string? position)
    {
        if (position is null)
            return [];

        var last = BsonSerializer.Deserialize<BsonDocument>(Convert.FromBase64String(position))[Id];

        // NaN sorts below every other number, and no number is $gt it.
        var isNaN = last.IsNumeric && double.IsNaN(last.ToDouble());
        var after = new BsonArray
        {
            new BsonDocument(Id, isNaN ? new BsonDocument("$gte", double.NegativeInfinity) : new BsonDocument("$gt", last)),
        };

        var laterTypes = s_sortOrder.SkipWhile(types => !types.Contains(last.BsonType)).Skip(1)
            .SelectMany(types => types).Select(type => (BsonValue)(int)type).ToList();
        if (laterTypes.Count > 0)
            after.Add(new BsonDocument(Id, new BsonDocument("$type", new BsonArray(laterTypes))));

        return new BsonDocument("$or", after);
    }
}
