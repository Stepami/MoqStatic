using Demo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class VoidInterceptionTests
{
    [Test]
    public async Task AdvanceOperationTime_SuppressesOnlyMatchingCallsAndRestoresOriginal()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        using var session = client.StartSession();
        var first = new BsonTimestamp(1);
        var second = new BsonTimestamp(2);

        using (var mock = MoqStaticRoot.Intercept(() => session.AdvanceOperationTime(second)))
        {
            session.AdvanceTo(first);
            mock.Verify(Attempts.Never);
            session.AdvanceTo(second);
            mock.Verify();
            await Assert.That(session.OperationTime).IsEqualTo(first);
        }

        session.AdvanceTo(second);
        await Assert.That(session.OperationTime).IsEqualTo(second);
    }

    [Test]
    public void InsertDocuments_InterceptsUserDefinedExtensionBeforeDriverCall()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<BsonDocument>("users");
        var documents = new[] { new BsonDocument("id", 1), new BsonDocument("id", 2) };
        using var driver = MoqStaticRoot.Intercept(() => users.InsertOne(Param.Any<BsonDocument>()));

        using (var insert = MoqStaticRoot.Intercept(() => users.InsertDocument(Param.Any<BsonDocument>())))
        {
            users.InsertDocuments(documents);

            insert.Verify(2);
            driver.Verify(Attempts.Never);
        }

        users.InsertDocuments(documents);
        driver.Verify(2);
    }

    [Test]
    public async Task InsertOne_CountsThrownCallsAndRestoresWildcard()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<BsonDocument>("users");
        var document = new BsonDocument("id", 1);
        var failure = new MongoException("Insert failed");
        using var fallback = MoqStaticRoot.Intercept(() =>
            users.InsertOne(Param.Any<BsonDocument>(), cancellationToken: Param.Any<CancellationToken>()));

        using (var rejected = MoqStaticRoot.Intercept(() => users.InsertOne(document)).Throws(failure))
        {
            users.InsertDocument(document, new CancellationToken(true));
            rejected.Verify(0);
            var thrown = await Assert.That(() => users.InsertDocument(document, default))
                .Throws<MongoException>();
            await Assert.That(thrown).IsSameReferenceAs(failure);
            rejected.Verify();
        }

        users.InsertDocument(document, default);
        fallback.Verify(2);
    }
}
