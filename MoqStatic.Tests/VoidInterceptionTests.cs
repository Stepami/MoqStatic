using Demo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class VoidInterceptionTests
{
    [Test]
    public void InsertDocuments_InterceptsUserDefinedExtensionBeforeDriverCall()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<BsonDocument>("users");
        var documents = new[] { new BsonDocument("id", 1), new BsonDocument("id", 2) };
        using var insert = MoqStaticRoot.Intercept(() => users.InsertDocument(Param.Any<BsonDocument>()));

        users.InsertDocuments(documents);

        insert.Verify(2);
    }

    [Test]
    public async Task InsertDocument_CountsThrownCallsAndRestoresWildcard()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<BsonDocument>("users");
        var document = new BsonDocument("id", 1);
        var failure = new MongoException("Insert failed");
        using var fallback = MoqStaticRoot.Intercept(() =>
            users.InsertDocument(Param.Any<BsonDocument>(), Param.Any<CancellationToken>()));

        using (var rejected = MoqStaticRoot.Intercept(() => users.InsertDocument(document)).Throws(failure))
        {
            users.InsertDocuments([document], new CancellationToken(true));
            rejected.Verify(Attempts.Never);
            fallback.Verify();

            var thrown = await Assert.That(() => users.InsertDocuments([document])).Throws<MongoException>();
            await Assert.That(thrown).IsSameReferenceAs(failure);
            rejected.Verify();
        }

        users.InsertDocuments([document]);
        fallback.Verify(2);
    }
}
