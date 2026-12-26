using Demo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace MoqStatic.Tests;

public class FluentApiTests
{
    [Test]
    public async Task Predicates_FilterActualCalls_BeforeCallbacksAndFactory()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var events = new List<string>();
        var threshold = 3;

        using var fallback = MoqStaticRoot.Intercept(() => source.Read(Param.Any<int>())).Returns(-1);
        using var mock = MoqStaticRoot.Intercept(() => source.Read(Param.Is<int>(id => id > threshold)))
            .Callback(args => events.Add($"read {args.Get<int>(0)}"))
            .Returns(args => args.Get<int>(0) * 2)
            .Callback(() => events.Add("matched"));

        await Assert.That(service.Price(3)).IsEqualTo(-1);
        await Assert.That(service.Price(5)).IsEqualTo(10);
        threshold = 7;
        await Assert.That(service.Price(5)).IsEqualTo(-1);
        await Assert.That(events.SequenceEqual(["read 5", "matched"])).IsTrue();
        mock.Verify(Attempts.Once);
        fallback.Verify(Attempts.Exactly(2));
    }

    [Test]
    public async Task ExtensionCallback_UsesParameterOrderAndSkipsTheReceiver()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        var users = client.GetDatabase("offline").GetCollection<BsonDocument>("users");
        var document = new BsonDocument("id", 1);
        var token = new CancellationToken(true);
        var observed = new List<CallArguments>();

        using var mock = MoqStaticRoot.Intercept(() => users.InsertDocument(
                token: Param.Is<CancellationToken>(t => t.IsCancellationRequested),
                document: Param.Is<BsonDocument>(d => d.Contains("id"))))
            .Callback(observed.Add);

        users.InsertDocuments([document], token);

        mock.Verify();
        var args = observed.Single();
        await Assert.That(args.Count).IsEqualTo(2);
        await Assert.That(args.Get<BsonDocument>(0)).IsSameReferenceAs(document);
        await Assert.That(args.Get<CancellationToken>(1)).IsEqualTo(token);
        await Assert.That(() => args.Get<int>(2)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GenericThrows_InvokesCallbackAndCountsFailure()
    {
        var service = new Service(new PriceSource());
        var called = false;
        using var mock = MoqStaticRoot.Intercept(() => Guid.NewGuid())
            .Callback(() => called = true)
            .Throws<InvalidOperationException>();

        await Assert.That(() => service.NewId()).Throws<InvalidOperationException>();
        await Assert.That(called).IsTrue();
        mock.Verify();
    }

    [Test]
    public async Task VoidGenericThrows_RestoresOriginalOnDispose()
    {
        using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
        using var session = client.StartSession();
        var time = new BsonTimestamp(11);

        using (var mock = MoqStaticRoot.Intercept(() => session.AdvanceOperationTime(time))
            .Throws<InvalidOperationException>())
        {
            await Assert.That(() => session.AdvanceTo(time)).Throws<InvalidOperationException>();
            mock.Verify();
        }

        session.AdvanceTo(time);
        await Assert.That(session.OperationTime).IsEqualTo(time);
    }

    [Test]
    public async Task Sequence_ConsumesMatchesOnlyAndFailsWhenExhausted()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var setup = MoqStaticRoot.Intercept(() => source.Read(1));
        await Assert.That(() => setup.ReturnsSequence()).Throws<ArgumentException>();

        using var mock = setup.ReturnsSequence(7, 9);
        await Assert.That(service.Price(1)).IsEqualTo(7);
        await Assert.That(service.Price(2)).IsEqualTo(3);
        await Assert.That(service.Price(1)).IsEqualTo(9);
        mock.Verify(Attempts.AtLeast(2));
        mock.Verify(Attempts.AtMost(2));
        await Assert.That(() => mock.Verify(Attempts.AtLeast(3))).Throws<InvalidOperationException>();
        await Assert.That(() => mock.Verify(Attempts.AtMost(1))).Throws<InvalidOperationException>();
        await Assert.That(() => mock.Verify(Attempts.Exactly(1))).Throws<InvalidOperationException>();
        await Assert.That(() => Attempts.AtMost(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => service.Price(1)).Throws<InvalidOperationException>()
            .WithMessage("The return sequence for PriceSource.Read is exhausted.");
        mock.Verify(3);
    }

    [Test]
    public async Task ConcurrentCalls_ShareOneSequenceWithinTheScope()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var values = Enumerable.Range(10, 32).ToArray();
        using var mock = MoqStaticRoot.Intercept(() => source.Read(0)).ReturnsSequence(values);

        var results = await Task.WhenAll(values.Select(_ => Task.Run(() => service.Price(0))));

        await Assert.That(results.Order().SequenceEqual(values)).IsTrue();
        mock.Verify(Attempts.Exactly(values.Length));
    }
}
