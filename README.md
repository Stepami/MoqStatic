<p align="center">
  <img src="./logo.png" width="200" height="200" alt="MoqStatic chameleon logo">
</p>

# MoqStatic

**Mock static methods, extension methods, and non-virtual methods in C#.** Keep your sealed classes, public APIs, and production project files unchanged.

[NuGet](https://www.nuget.org/packages/MoqStatic) · [Quick start](#quick-start) · [MongoDB example](#mock-an-extension-method-in-mongodbdriver) · [How it works](#how-it-works) · [MIT license](https://github.com/Stepami/MoqStatic/blob/master/LICENSE)

## Quick start

Install **[MoqStatic from NuGet](https://www.nuget.org/packages/MoqStatic)** in your **test project** using the .NET 10 SDK. Choose one of the following options.

### .NET CLI

Run this command from the directory containing your test project's `.csproj` to install the latest stable version.

```sh
dotnet package add MoqStatic
```

### PackageReference

To pin a specific version, add this item group to your test project's `.csproj`.

```xml
<ItemGroup>
  <PackageReference Include="MoqStatic" Version="1.0.0" PrivateAssets="all" />
</ItemGroup>
```

### Central Package Management

If you manage versions centrally, put the version in `Directory.Packages.props`.

```xml
<ItemGroup>
  <PackageVersion Include="MoqStatic" Version="1.0.0" />
</ItemGroup>
```

Then reference the package in the test project's `.csproj` without a version.

```xml
<ItemGroup>
  <PackageReference Include="MoqStatic" PrivateAssets="all" />
</ItemGroup>
```

NuGet installs [MoqStatic.Analyzers](https://www.nuget.org/packages/MoqStatic.Analyzers) and its code fixes automatically. `PrivateAssets="all"` keeps the dependency local to your test project.

Reference your application from the test project as usual. MoqStatic discovers setups in your tests and intercepts calls in direct and transitive C# project references resolved by the .NET SDK. For example, with `Tests → Application → Domain`, you can mock calls in `Domain` without adding a direct reference or installing MoqStatic in either production project.

The examples below use [the sample project](https://github.com/Stepami/MoqStatic/tree/master/MoqStatic.Sample) and TUnit assertions. MoqStatic itself has no test framework dependency. To run the snippets as separate async tests, import `Demo` and `MongoDB.Driver`.

## Mock a static method in C#

Suppose [`Service.NewId()`](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Sample/Service.cs) calls `Guid.NewGuid()`. How do you make it return a predictable ID for one test without introducing an `IGuidProvider`?

```csharp
var service = new Service(new PriceSource());

using var ids = MoqStaticRoot.Intercept(() => Guid.NewGuid())
    .Returns(Guid.Empty);

await Assert.That(service.NewId()).IsEqualTo(Guid.Empty);
await Assert.That(Guid.NewGuid()).IsNotEqualTo(Guid.Empty);
ids.Verify();
```

**Only the service gets the fixed ID.** The direct call in the test still runs the real `Guid.NewGuid()`. When the `using` scope ends, the service goes back to generating IDs.

## Mock an extension method in MongoDB.Driver

Trying to mock `IMongoCollection.Find` with Moq can lead to this `NotSupportedException`.

> Extension methods (here: IMongoCollectionExtensions.Find) may not be used in setup / verification expressions.

MoqStatic lets you intercept `Find` directly, including the overload that takes an `IClientSessionHandle`.

Here, [`TryAdd`](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Sample/Service.cs) checks for an existing user before inserting one. Return an existing user and verify both extension calls.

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

var added = await service.TryAdd(users, session, filter, new User(), default);

await Assert.That(added).IsFalse();
find.Verify();
first.Verify();
```

Creating `query` builds a fluent query locally. The mock supplies the result when the service calls `FirstOrDefaultAsync()`. You can test this branch without setting up a cursor or depending on the driver's internal call sequence.

See also [async failures](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Tests/AsyncSetupTests.cs) and [void extension methods](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Tests/VoidInterceptionTests.cs).

## Mock a non-virtual method on a sealed class

[`PriceSource`](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Sample/Service.cs) is sealed. Its `Read(int id)` method returns `id + 1`. Mock it for one instance and IDs greater than three. All other calls keep their original behavior.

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

`Verify()` expects exactly one matching call. Argument indexes start at zero and exclude the receiver. Calling a mock after its return sequence runs out throws `InvalidOperationException`. [Explore the API tests](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Tests/FluentApiTests.cs).

## How it works

MoqStatic uses **Roslyn source generators and C# interceptors**. MSBuild compiles a separate copy of each eligible project for your tests. The .NET SDK resolves shared dependencies and rejects circular project references. At each selected call site, the compiler redirects the call to generated code that checks for a matching mock. The generated code uses typed delegates without runtime reflection or IL patching. The regular production build stays unchanged.

- **Discovery.** Before the tests compile, the generator compares setup syntax with method symbols in each project. It filters by name, receiver form, argument count, parameter names, explicit generic arguments and known argument types. If a test expression is ambiguous, multiple candidates may get interceptors. The test compiler selects the overload that the mock binds to.
- **Scope.** Active mocks flow across `await` and `Task.Run` through `AsyncLocal`. The `using` declaration restores the previous behavior even if the test throws. [See lifetime tests](https://github.com/Stepami/MoqStatic/blob/master/MoqStatic.Tests/MockLifetimeTests.cs).
- **Third-party libraries.** You can mock a call from your service to a NuGet package. Calls made inside a precompiled DLL stay untouched.
- **Supported methods.** Mock public static methods, extension methods and non-overridable instance methods on reference types. Sealed overrides and overrides declared in sealed classes are supported. Extensions on interfaces such as `IMongoCollection<T>.Find` are static calls.
- **Unsupported calls.** Direct calls to interface instance methods (including default implementations), abstract methods and overridable methods produce `MOQS002`. For example, use an interface mock for `IMongoCollection<T>.InsertOneAsync`.
- **Signatures.** Use public, closed types. Constructors, properties, indexers, `ref` returns, `ref`/`in`/`out` parameters, ref-like types and instance methods on value types are outside the current scope.

## Support MoqStatic

If MoqStatic saved you from writing a wrapper just for a test, **[give the repository a star on GitHub](https://github.com/Stepami/MoqStatic)**. ⭐

Found a call you can't intercept? [Open an issue](https://github.com/Stepami/MoqStatic/issues/new) with the method signature, the call site, and your setup.

## Local development and package testing

To build MoqStatic from source, use the .NET 10 SDK and the .NET 8 runtime for the test suite. No MongoDB server is required.

```sh
git clone https://github.com/Stepami/MoqStatic.git
cd MoqStatic
dotnet test
```

To try unpublished changes in another project, build both NuGet packages from the repository root.

```sh
dotnet pack MoqStatic.slnx -c Release -o ./artifacts/packages -p:Version=0.1.0-local
```

Keep both packages in the same folder. From the consuming test project, point the CLI at that folder using its absolute path.

```sh
dotnet package add MoqStatic --version 0.1.0-local --source "/path/to/MoqStatic/artifacts/packages"
```

Use a new local version for each build to avoid reusing a cached package.
