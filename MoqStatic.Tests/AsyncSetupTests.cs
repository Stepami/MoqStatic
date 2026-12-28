using Demo;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class AsyncSetupTests
{
    [Test]
    public async Task TryAdd_ExistingUser_ReturnsFalse()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<User>("users");
        using var session = client.StartSession();
        var service = new Service(new PriceSource());
        var filter = Builders<User>.Filter.Empty;
        var query = users.Find(filter);
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;

        using var find = MoqStaticRoot.Intercept(() => users.Find(
            filter: Param.Any<FilterDefinition<User>>(), session: session)).Returns(query);
        using var first = MoqStaticRoot.Intercept(() => query.FirstOrDefaultAsync(token)).ReturnsAsync(new User());

        var result = await service.TryAdd(users, session, filter, new User(), token);

        await Assert.That(result).IsFalse();
        find.Verify();
        first.Verify();
    }

    [Test]
    public async Task TryAdd_FaultedQuery_PropagatesSameException()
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

        var thrown = await Assert.That(() => service.TryAdd(users, session, filter, new User(), default))
            .Throws<MongoException>();

        await Assert.That(thrown).IsSameReferenceAs(failure);
        find.Verify();
        first.Verify();
    }

    [Test]
    public async Task WaitAsync_OverridesCancelledDelayWithCompletedOrFaultedTask()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var delay = new RetryDelay(cancellation);
        var setup = MoqStaticRoot.Intercept(() => Task.Delay(10, cancellation.Token));

        using (var completed = setup.ReturnsAsync())
        {
            await delay.WaitAsync(10);
            completed.Verify();
        }

        var failure = new TimeoutException();
        using var faulted = setup.ThrowsAsync(failure);
        var task = delay.WaitAsync(10);
        var thrown = await Assert.That(() => task).Throws<TimeoutException>();
        await Assert.That(thrown).IsSameReferenceAs(failure);
        faulted.Verify();
    }
}
