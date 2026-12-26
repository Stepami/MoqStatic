using Demo;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class AsyncSetupTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TryAdd_WithNoMatch_AwaitsInsertOutcome(bool succeeds)
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        using var session = client.StartSession();
        var service = new Service(new PriceSource());
        var filter = Builders<User>.Filter.Empty;
        var query = users.Find(filter);
        var user = new User();

        using var find = MoqStaticRoot.Intercept(() => users.Find(session, filter)).Returns(query);
        using var first = MoqStaticRoot.Intercept(() => query.FirstOrDefaultAsync()).ReturnsAsync(null);
        var setup = MoqStaticRoot.Intercept(() => users.InsertOneAsync(session, user));
        using var insert = succeeds ? setup.ReturnsAsync() : setup.ThrowsAsync(new MongoException("Write failed"));

        var result = await service.TryAdd(users, session, filter, user, default);

        await Assert.That(result).IsEqualTo(succeeds);
        find.Verify();
        first.Verify();
        insert.Verify();
    }

    [Test]
    public async Task TryAdd_FaultedQuery_PropagatesSameExceptionAndSkipsInsert()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        using var session = client.StartSession();
        var service = new Service(new PriceSource());
        var filter = Builders<User>.Filter.Empty;
        var query = users.Find(filter);
        var failure = new MongoException("Read failed");

        using var find = MoqStaticRoot.Intercept(() => users.Find(session, filter)).Returns(query);
        using var first = MoqStaticRoot.Intercept(() => query.FirstOrDefaultAsync()).ThrowsAsync(failure);
        using var insert = MoqStaticRoot.Intercept(() => users.InsertOneAsync(session, Param.Any<User>())).ReturnsAsync();

        var thrown = await Assert.That(() => service.TryAdd(users, session, filter, new User(), default))
            .Throws<MongoException>();

        await Assert.That(thrown).IsSameReferenceAs(failure);
        first.Verify();
        insert.Verify(Attempts.Never);
    }
}
