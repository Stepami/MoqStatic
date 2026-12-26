using Demo;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class InterceptionTests
{
    [Test]
    public async Task StaticCall_OnlyInsideService_IsIntercepted()
    {
        var service = new Service(new PriceSource());

        using var mock = MoqStaticRoot.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty);
        await Assert.That(service.NewId()).IsEqualTo(Guid.Empty);
        await Assert.That(Guid.NewGuid()).IsNotEqualTo(Guid.Empty);
        await Assert.That(mock.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task DirectAndTransitiveProjects_ShareOneMockAndRestoreBothCallSites()
    {
        var source = new PriceSource();
        var checkout = new Checkout(source);
        var service = new Service(source);

        using (var mock = MoqStaticRoot.Intercept(() => source.Read(2)).Returns(10))
        {
            await Assert.That(checkout.Total(2, 3)).IsEqualTo(30);
            await Assert.That(service.Price(2)).IsEqualTo(10);
            await Assert.That(source.Read(2)).IsEqualTo(3);
            mock.Verify(2);
        }

        await Assert.That(checkout.Total(2, 3)).IsEqualTo(9);
        await Assert.That(service.Price(2)).IsEqualTo(3);
    }

    [Test]
    public async Task NonVirtualCall_MatchesReceiverAndArgument_AndRestoresOuterScope()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var other = new Service(new PriceSource());

        using (var outer = MoqStaticRoot.Intercept(() => source.Read(2)).Returns(20))
        {
            await Assert.That(service.Price(3)).IsEqualTo(4);
            await Assert.That(other.Price(2)).IsEqualTo(3);
            await Assert.That(source.Read(2)).IsEqualTo(3);

            using (var inner = MoqStaticRoot.Intercept(() => source.Read(2)).Returns(42))
            {
                await Assert.That(service.Price(2)).IsEqualTo(42);
                await Assert.That(inner.Calls).IsEqualTo(1);
            }

            await Assert.That(service.Price(2)).IsEqualTo(20);
            await Assert.That(outer.Calls).IsEqualTo(1);
        }

        await Assert.That(service.Price(2)).IsEqualTo(3);
    }

    [Test]
    public async Task Any_DistinguishesDefaultValueAndPreservesReceiver()
    {
        var source = new PriceSource();
        var service = new Service(source);

        using var any = MoqStaticRoot.Intercept(() => source.Read(Param.Any<int>())).Returns(42);
        using (var zero = MoqStaticRoot.Intercept(() => source.Read(0)).Returns(10))
        {
            await Assert.That(service.Price(0)).IsEqualTo(10);
            await Assert.That(service.Price(7)).IsEqualTo(42);
            await Assert.That(new Service(new PriceSource()).Price(7)).IsEqualTo(8);
            zero.Verify(Attempts.Once);
        }

        await Assert.That(service.Price(0)).IsEqualTo(42);
        any.Verify(2);
    }

    [Test]
    public async Task Verify_ReportsExpectedAndActualCounts()
    {
        var service = new Service(new PriceSource());
        using var mock = MoqStaticRoot.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty);

        mock.Verify(Attempts.Never);
        service.NewId();
        mock.Verify();

        await Assert.That(() => mock.Verify(2)).Throws<InvalidOperationException>()
            .WithMessage("Expected 2 calls to Guid.NewGuid, but received 1.");
        await Assert.That(() => mock.Verify(-1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Intercept_DoesNotExecuteFindDuringSetup()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        var filter = Builders<User>.Filter.Empty;
        var replacement = users.Find(filter);
        // The real Find overload rejects a null session synchronously.
        IClientSessionHandle missingSession = null!;
        using var find = MoqStaticRoot.Intercept(() => users.Find(missingSession, filter)).Returns(replacement);

        await Assert.That(find.Calls).IsEqualTo(0);
    }

    [Test]
    public async Task Find_ThrowsConfiguredExceptionBeforeInsert()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        using var session = client.StartSession();
        var service = new Service(new PriceSource());
        var failure = new MongoException("Query failed");

        using var find = MoqStaticRoot.Intercept(() => users.Find(session, Param.Any<FilterDefinition<User>>()))
            .Throws(failure);
        using var insert = MoqStaticRoot.Intercept(() => users.InsertOneAsync(session, Param.Any<User>()))
            .Returns(Task.CompletedTask);

        var thrown = await Assert.That(() => service.TryAdd(users, session, Builders<User>.Filter.Empty, new User(), default))
            .Throws<MongoException>();

        await Assert.That(thrown).IsSameReferenceAs(failure);
        find.Verify();
        insert.Verify(Attempts.Never);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TryAdd_FindWithSessionAndNoMatch_ReturnsInsertOutcome(bool succeeds)
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        using var session = client.StartSession();
        var filter = Builders<User>.Filter.Empty;
        var user = new User();
        var service = new Service(new PriceSource());
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var replacement = users.Find(filter);

        using var find = MoqStaticRoot.Intercept(() => users.Find(
            filter: Param.Any<FilterDefinition<User>>(), session: session)).Returns(replacement);
        using var first = MoqStaticRoot.Intercept(() => replacement.FirstOrDefaultAsync(token))
            .Returns(Task.FromResult<User>(null!));
        var setup = MoqStaticRoot.Intercept(() => users.InsertOneAsync(
            session, Param.Any<User>(), cancellationToken: Param.Any<CancellationToken>()));
        using var insert = succeeds
            ? setup.Returns(Task.CompletedTask)
            : setup.Throws(new MongoException("Simulated failure"));

        var result = await service.TryAdd(users, session, filter, user, token);

        await Assert.That(result).IsEqualTo(succeeds);
        find.Verify();
        first.Verify();
        insert.Verify();
    }
}
