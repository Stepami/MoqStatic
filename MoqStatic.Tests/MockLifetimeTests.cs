using Demo;

namespace MoqStatic.Tests;

public class MockLifetimeTests
{
    [Test]
    public async Task ParallelBranches_KeepMocksAcrossAwaitWithoutChangingParent()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<int> ReadAsync(int value)
        {
            using var mock = MoqStaticRoot.Intercept(() => source.Read(1)).Returns(value);
            await release.Task;
            var result = await Task.Run(() => service.Price(1));
            mock.Verify();
            return result;
        }

        var first = ReadAsync(11);
        var second = ReadAsync(22);
        var parent = service.Price(1);
        release.SetResult();

        await Assert.That(parent).IsEqualTo(2);
        await Assert.That(await first).IsEqualTo(11);
        await Assert.That(await second).IsEqualTo(22);
    }

    [Test]
    public async Task Continuation_AfterScopeEnds_CallsOriginal()
    {
        var source = new PriceSource();
        var service = new Service(source);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> lateRead;

        using (var mock = MoqStaticRoot.Intercept(() => source.Read(1)).Returns(42))
        {
            lateRead = ReadLaterAsync();
            await Assert.That(await Task.Run(() => service.Price(1))).IsEqualTo(42);
            mock.Verify();
        }

        resume.SetResult();
        await Assert.That(await lateRead.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(2);

        async Task<int> ReadLaterAsync()
        {
            await resume.Task;
            return service.Price(1);
        }
    }

    [Test]
    public async Task ExceptionAfterAwait_RestoresOriginal()
    {
        var source = new PriceSource();
        var service = new Service(source);

        try
        {
            using var mock = MoqStaticRoot.Intercept(() => source.Read(1))
                .Throws(new InvalidOperationException("Simulated failure"));
            await Task.Yield();
            service.Price(1);
            Assert.Fail("Expected the mocked call to throw.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Simulated failure")
        {
            await Assert.That(service.Price(1)).IsEqualTo(2);
        }
    }
}
