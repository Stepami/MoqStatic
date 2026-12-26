using MongoDB.Bson;
using MongoDB.Driver;

namespace Demo;

public static class MongoExtensions
{
    public static void AdvanceTo(this IClientSessionHandle session, BsonTimestamp time)
        => session.AdvanceOperationTime(time);

    public static void InsertDocument(this IMongoCollection<BsonDocument> users, BsonDocument document,
        CancellationToken token = default)
        => users.InsertOne(document, cancellationToken: token);

    public static void InsertDocuments(this IMongoCollection<BsonDocument> users, IEnumerable<BsonDocument> documents,
        CancellationToken token = default)
    {
        foreach (var document in documents)
            users.InsertDocument(document, token);
    }
}
