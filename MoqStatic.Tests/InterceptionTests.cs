namespace MoqStatic.Tests;

using Demo;
using MongoDB.Driver;
using MoqStaticGenerated;

public class InterceptionTests
{
    [Test]
    public async Task StaticCall_OnlyInsideService_IsIntercepted()
    {
        var service = new Service(new PriceSource());

        using (var mock = MoqStatic.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty))
        {
            await Assert.That(service.NewId()).IsEqualTo(Guid.Empty);
            await Assert.That(Guid.NewGuid()).IsNotEqualTo(Guid.Empty);
            await Assert.That(mock.Calls).IsEqualTo(1);
        }

        await Assert.That(service.NewId()).IsNotEqualTo(Guid.Empty);
    }

    [Test]
    public async Task NonVirtualCall_MatchesReceiverAndArgument_AndRestoresOuterScope()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var other = new Service(new PriceSource());

        using (var outer = MoqStatic.Intercept(() => source.Read(2)).Returns(20))
        {
            await Assert.That(service.Price(3)).IsEqualTo(4);
            await Assert.That(other.Price(2)).IsEqualTo(3);
            await Assert.That(source.Read(2)).IsEqualTo(3);

            using (var inner = MoqStatic.Intercept(() => source.Read(2)).Returns(42))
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
    public async Task ConcurrentScopes_KeepTheirOwnValuesAcrossAwait()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<int> ReadAsync(int value)
        {
            using var mock = MoqStatic.Intercept(() => source.Read(1)).Returns(value);
            await release.Task;
            return service.Price(1);
        }

        var first = ReadAsync(11);
        var second = ReadAsync(22);
        var outside = service.Price(1);
        release.SetResult();

        await Assert.That(outside).IsEqualTo(2);
        await Assert.That(await first).IsEqualTo(11);
        await Assert.That(await second).IsEqualTo(22);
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
        using var find = MoqStatic.Intercept(() => users.Find(missingSession, filter)).Returns(replacement);

        await Assert.That(find.Calls).IsEqualTo(0);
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
        var outcome = succeeds ? Task.CompletedTask : Task.FromException(new MongoException("Simulated failure"));

        using var find = MoqStatic.Intercept(() => users.Find(session, filter)).Returns(replacement);
        using var first = MoqStatic.Intercept(() => replacement.FirstOrDefaultAsync(token))
            .Returns(Task.FromResult<User>(null!));
        using var insert = MoqStatic.Intercept(() => users.InsertOneAsync(session, user, cancellationToken: token))
            .Returns(outcome);

        var result = await service.TryAdd(users, session, filter, user, token);

        await Assert.That(result).IsEqualTo(succeeds);
        await Assert.That(find.Calls).IsEqualTo(1);
        await Assert.That(first.Calls).IsEqualTo(1);
        await Assert.That(insert.Calls).IsEqualTo(1);
    }
}
