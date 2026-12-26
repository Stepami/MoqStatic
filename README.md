<p align="center">
  <img src="./logo.png" width="200" height="200" alt="MoqStatic chameleon logo">
</p>

<h1 align="center">MoqStatic</h1>

<p align="center">
  <strong>Mock static methods, extension methods, and non-virtual methods in C#.</strong><br>
  Keep your sealed classes, public APIs, and production project files unchanged.
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#mock-an-extension-method-in-mongodbdriver">MongoDB example</a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="./LICENSE">MIT license</a>
</p>

## Mock a static method in C#

Suppose [`Service.NewId()`](./MoqStatic.Sample/Service.cs) calls `Guid.NewGuid()`. How do you make it return a predictable ID for one test without introducing an `IGuidProvider`?

```csharp
var service = new Service(new PriceSource());

using var ids = MoqStaticRoot.Intercept(() => Guid.NewGuid())
    .Returns(Guid.Empty);

await Assert.That(service.NewId()).IsEqualTo(Guid.Empty);
await Assert.That(Guid.NewGuid()).IsNotEqualTo(Guid.Empty);
ids.Verify();
```

**Only the service gets the fixed ID.** The direct call in the test still runs the real `Guid.NewGuid()`. When the `using` scope ends, the service goes back to generating IDs.

## Quick start

MoqStatic is a .NET mocking library in preview. Run the tests with the **.NET 10 SDK** and the **.NET 8 runtime**. No MongoDB server is required.

```sh
git clone https://github.com/Stepami/MoqStatic.git
cd MoqStatic
dotnet test
```

The examples use [the sample project](./MoqStatic.Sample) and TUnit assertions. MoqStatic itself has no test framework dependency. To run the snippets as separate async tests, import `Demo` and `MongoDB.Driver`.

### Install the preview in your own test project

Build both NuGet packages from the repository root.

```sh
dotnet pack MoqStatic.slnx -c Release -o ./artifacts/packages -p:Version=0.1.0-local
```

From your **test project** directory, replace the path below with the absolute path to that folder.

```sh
dotnet add package MoqStatic --version 0.1.0-local --source "/path/to/MoqStatic/artifacts/packages"
```

NuGet brings in `MoqStatic.Analyzers` automatically. Keep both packages in the same feed and make it available to any machine that restores the project.

Reference the project containing the calls you want to intercept with a regular `ProjectReference`. MoqStatic discovers setups from your tests. There's no target list to maintain or package to install in the production project.

## Mock an extension method in MongoDB.Driver

Trying to mock `IMongoCollection.Find` with Moq can lead to this `NotSupportedException`.

> Extension methods (here: IMongoCollectionExtensions.Find) may not be used in setup / verification expressions.

MoqStatic lets you intercept `Find` directly, including the overload that takes an `IClientSessionHandle`.

Here, [`TryAdd`](./MoqStatic.Sample/Service.cs) checks for an existing user before inserting one. Return a match and verify that the service skips the write.

```csharp
using var client = new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=500");
var users = client.GetDatabase("offline").GetCollection<User>("users");
using var session = client.StartSession();
var service = new Service(new PriceSource());
var filter = Builders<User>.Filter.Empty;
var query = users.Find(filter);

using var find = MoqStaticRoot.Intercept(() => users.Find(session, filter))
    .Returns(query);
using var first = MoqStaticRoot.Intercept(() => query.FirstOrDefaultAsync())
    .ReturnsAsync(new User());
using var insert = MoqStaticRoot.Intercept(() => users.InsertOneAsync(session, Param.Any<User>()))
    .ReturnsAsync();

var added = await service.TryAdd(users, session, filter, new User(), default);

await Assert.That(added).IsFalse();
find.Verify();
first.Verify();
insert.Verify(Attempts.Never);
```

Creating `query` builds a fluent query locally. The mock supplies the result when the service calls `FirstOrDefaultAsync()`. You can test this branch without setting up a cursor or depending on the driver's internal call sequence.

See also [async failures](./MoqStatic.Tests/AsyncSetupTests.cs) and [void extension methods](./MoqStatic.Tests/VoidInterceptionTests.cs).

## Mock a non-virtual method on a sealed class

[`PriceSource`](./MoqStatic.Sample/Service.cs) is sealed. Its `Read(int id)` method returns `id + 1`. Mock it for one instance and IDs greater than three. All other calls keep their original behavior.

```csharp
var source = new PriceSource();
var service = new Service(source);

using var prices = MoqStaticRoot.Intercept(() => source.Read(Param.Is<int>(id => id > 3)))
    .Returns(args => args.Get<int>(0) * 2);

await Assert.That(service.Price(5)).IsEqualTo(10); // Matched
await Assert.That(service.Price(3)).IsEqualTo(4);  // Original
prices.Verify(Attempts.Once);
```

## Fluent API

| What you want to do | API |
| --- | --- |
| Match arguments | `Param.Any<T>()`, `Param.Is<T>(predicate)` |
| Return a constant or compute a result | `.Returns(value)`, `.Returns(args => …)` |
| Return successive values | `.ReturnsSequence(10, 20, 30)` |
| Observe matching calls | `.Callback(action)`, `.Callback(args => …)` |
| Throw synchronously | `.Throws(exception)`, `.Throws<TException>()` |
| Complete or fault a `Task` or `ValueTask` | `.ReturnsAsync()`, `.ReturnsAsync(value)`, `.ThrowsAsync(exception)` |
| Verify call counts | `.Verify()`, `.Verify(2)`, `.Verify(Attempts.Never)`, `.Verify(Attempts.AtLeast(1))` |

`Verify()` expects exactly one matching call. Argument indexes start at zero and exclude the receiver. Calling a mock after its return sequence runs out throws `InvalidOperationException`. [Explore the API tests](./MoqStatic.Tests/FluentApiTests.cs).

## How it works

MoqStatic uses **Roslyn source generators and C# interceptors**. MSBuild compiles a separate copy of the referenced project for your tests. At each selected call site, the compiler redirects the call to generated code that checks for a matching mock. The generated code uses typed delegates without runtime reflection or IL patching. The regular production build stays unchanged.

- **Scope.** Active mocks flow across `await` and `Task.Run` through `AsyncLocal`. The `using` declaration restores the previous behavior even if the test throws. [See lifetime tests](./MoqStatic.Tests/MockLifetimeTests.cs).
- **Third-party libraries.** You can mock a call from your service to a NuGet package. Calls made inside a precompiled DLL stay untouched.
- **Supported signatures.** Use direct calls to public methods with concrete type arguments. Constructors, property access, `ref` returns, `ref`/`in`/`out` parameters, and instance methods on value types are outside the current scope.

## Support MoqStatic

If MoqStatic saved you from writing a wrapper just for a test, **[give the repository a star on GitHub](https://github.com/Stepami/MoqStatic)**. ⭐

Found a call you can't intercept? [Open an issue](https://github.com/Stepami/MoqStatic/issues/new) with the method signature, the call site, and your setup.
