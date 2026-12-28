using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace MoqStatic.Generator.Tests;

public class ServiceGenerationTests
{
    [Test]
    [Arguments("collection.Find(session, filter)")]
    [Arguments("collection.Find(filter: filter, session: session)")]
    [Arguments("Queries.Find(collection, session, filter)")]
    public async Task Find_OnlyEmitsTheExtensionAndKeepsBothCallSites(string expression)
    {
        var hooks = Generate("""
            using System.Collections.Generic;
            public interface ICollectionSource { }
            public static class Queries
            {
                public static int Find(this ICollectionSource collection, int session, string filter, int limit = 1) => 1;
                public static int Find(this ICollectionSource collection) => 2;
            }
            public class Service
            {
                public int Run(ICollectionSource collection, List<int> list)
                {
                    list.Find(x => x > 0);
                    collection.Find();
                    return collection.Find(0, "x") + Queries.Find(collection, 1, "y", 5);
                }
            }
            """, expression);

        await Assert.That(hooks.Length).IsEqualTo(1);
        await Assert.That(hooks[0].ContainingType.Name).IsEqualTo("Hooks_Service");
        await Assert.That(hooks[0].Parameters.Length).IsEqualTo(4);
        await Assert.That(hooks[0].GetAttributes().Length).IsEqualTo(2);
    }

    [Test]
    public async Task UnsupportedDispatch_EmitsNoHooksForMatchingNames()
    {
        var hooks = Generate("""
            public interface IStore { int Read(); }
            public abstract class Store { public abstract int Read(); }
            public class Cache : Store { public override int Read() => 1; }
            public class Service
            {
                public int Run(IStore store, Store other, Cache cache) =>
                    store.Read() + other.Read() + cache.Read();
            }
            """, "store.Read()");

        await Assert.That(hooks.Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("service.Read(1)", "byte,int,long")]
    [Arguments("service.Read(256)", "int,long")]
    [Arguments("service.Read(-1)", "int,long")]
    [Arguments("service.Read(1L)", "long")]
    [Arguments("service.Read((long)value)", "long")]
    [Arguments("service.Read(null)", "string")]
    [Arguments("service.Read(Param.Any<int>())", "int")]
    [Arguments("service.Read(Param.Is<string>(s => true))", "string")]
    [Arguments("service.Read(value)", "byte,int,long,string")]
    [Arguments("service.Read(default)", "byte,int,long,string")]
    public async Task Overloads_KeepPossibleConversionsAndUnknownValues(string expression, string expected)
    {
        var hooks = Generate("""
            public class Service
            {
                public int Read(byte value) => 1;
                public int Read(int value) => 2;
                public int Read(long value) => 3;
                public int Read(string value) => 4;
                public int Run() => Read((byte)1) + Read(2) + Read(3L) + Read("x");
            }
            """, expression);

        var kept = hooks.Select(h => h.Parameters[1].Type.ToDisplayString()).Order(StringComparer.Ordinal);
        await Assert.That(string.Join(",", kept)).IsEqualTo(expected);
    }

    [Test]
    public async Task GenericArguments_UseExplicitArityAndKnownTypesButAllowInference()
    {
        const string source = """
            public static class Service
            {
                public static int Get<T>(T value) => 1;
                public static int Get<T, U>(System.Tuple<T, U> value) => 2;
                public static int Run() => Get(0) + Get("text") + Get<int, int>(System.Tuple.Create(1, 2));
            }
            """;
        var explicitType = Generate(source, "Service.Get<string>(value)");
        await Assert.That(explicitType.Length).IsEqualTo(1);
        await Assert.That(explicitType[0].Parameters[0].Type.SpecialType).IsEqualTo(SpecialType.System_String);
        await Assert.That(Generate(source, "Service.Get<Alias>(value)").Length).IsEqualTo(2);
        await Assert.That(Generate(source, "Service.Get(value)").Length).IsEqualTo(3);
    }

    [Test]
    [Arguments("source.Write()", 0)]
    [Arguments("source.Write(1)", 1)]
    [Arguments("source.Write(extra: 1)", 0)]
    [Arguments("source.Write(extra: 1, id: 2)", 1)]
    [Arguments("source.Write(1, 2, 3)", 0)]
    [Arguments("source.Write(1, enabled: true)", 0)]
    [Arguments("source.Write(1, id: 2)", 0)]
    [Arguments("source.Write(id: 1, 2)", 1)]
    public async Task NamedAndOptionalArguments_RespectRequiredSlots(string expression, int count)
    {
        var hooks = Generate("""
            public sealed class Service
            {
                public void Write(int id, int extra = 2) { }
                public void Run() => Write(extra: 3, id: 1);
            }
            """, expression);

        await Assert.That(hooks.Length).IsEqualTo(count);
    }

    [Test]
    [Arguments("Log.Write()", 1)]
    [Arguments("Log.Write(1, 2, 3)", 1)]
    [Arguments("Log.Write(values: new int[] { 1, 2 })", 1)]
    [Arguments("Log.Write(1, true)", 0)]
    [Arguments("Log.Write(1, (int[])values)", 0)]
    public async Task Params_AcceptExpandedAndNormalForm(string expression, int count)
    {
        var hooks = Generate("""
            public static class Log
            {
                public static void Write(params int[] values) { }
                public static void Run() => Write(1);
            }
            """, expression);

        await Assert.That(hooks.Length).IsEqualTo(count);
    }

    [Test]
    public async Task NoEligibleCalls_SkipsTheEntireBridge()
    {
        var hooks = Generate("""
            public class Service
            {
                public static void Log(bool value) { }
                public void Run() => Log(true);
            }
            """, "Service.Log(123)");

        await Assert.That(hooks.Length).IsEqualTo(0);
    }

    [Test]
    public async Task MultipleSetups_KeepUnionAndImplicitConversions()
    {
        var hooks = Generate("""
            public struct Key
            {
                public static implicit operator Key(int id) => default;
            }
            public class Service
            {
                public int Read(Key key) => 1;
                public int Read(string key) => 2;
                public int Read(bool key) => 3;
                public int Run() => Read(new Key()) + Read("x") + Read(true);
            }
            """, "service.Read(42)", "service.Read(\"text\")");

        await Assert.That(hooks.Length).IsEqualTo(2);
        await Assert.That(hooks.Any(h => h.Parameters[1].Type.Name == "Key")).IsTrue();
        await Assert.That(hooks.Any(h => h.Parameters[1].Type.SpecialType == SpecialType.System_String)).IsTrue();
    }

    [Test]
    [Arguments("service.Read(Param.Any<List<int>>())")]
    [Arguments("service.Read(global::MoqStatic.Generated.Param.Is<List<int>>(items => true))")]
    public async Task ExactMatchers_RejectOtherGenericShapes(string expression)
    {
        var hooks = Generate("""
            using System.Collections.Generic;
            public class Service
            {
                public int Read(List<int> values) => 1;
                public int Read(List<string> values) => 2;
                public int Read(IEnumerable<int> values) => 3;
                public int Run() => Read(new List<int>()) + Read(new List<string>()) + Read(new int[1]);
            }
            """, expression);

        await Assert.That(hooks.Length).IsEqualTo(1);
        await Assert.That(hooks[0].Parameters[1].Type.ToDisplayString()).IsEqualTo("System.Collections.Generic.List<int>");
    }

    [Test]
    [Arguments("using Param = TestHelpers;", "")]
    [Arguments("", "foreach (var Param in helpers)")]
    [Arguments("", "if (input is Helper Param)")]
    public async Task ShadowedParam_DoesNotAssumeMatcherSemantics(string imports, string statement)
    {
        var hooks = GenerateFromText("""
            public class Service
            {
                public int Read(long value) => 1;
                public int Run() => Read(0L);
            }
            """, $$"""
            {{imports}}
            class Tests
            {
                void Test(Service service, Helper[] helpers, object input)
                {
                    {{statement}}
                        MoqStaticRoot.Intercept(() => service.Read(Param.Any<int>()));
                }
            }
            """);
        await Assert.That(hooks.Length).IsEqualTo(1);
    }

    [Test]
    public async Task ExplicitReceiver_ExcludesUnrelatedStaticAndKeepsConditionalAccess()
    {
        var hooks = Generate("""
            public class Service
            {
                public int Read() => 42;
                public int? Run(Service other) => other?.Read() + Another.Read();
            }
            public static class Another { public static int Read() => 1; }
            """, "new Service().Read()");

        await Assert.That(hooks.Length).IsEqualTo(1);
        await Assert.That(hooks[0].Parameters[0].Type.Name).IsEqualTo("Service");
    }

    [Test]
    public async Task ExtensionThroughAlias_ConsidersExplicitReceiverEvenWhenArityIsAmbiguous()
    {
        var hooks = GenerateFromText("""
            public static class Extensions
            {
                public static int Read(this string text, int index) => index;
                public static int Run() => "x".Read(0);
            }
            """, """
            using E = Extensions;
            class Tests
            {
                void Test(string s, int i) => MoqStaticRoot.Intercept(() => E.Read(s, i));
            }
            """);
        await Assert.That(hooks.Length).IsEqualTo(1);
    }

    private static IMethodSymbol[] Generate(string source, params string[] expressions) =>
        GenerateFromText(source, string.Join("\n", expressions.Select(e => $"MoqStaticRoot.Intercept(() => {e});")));

    private static IMethodSymbol[] GenerateFromText(string source, string tests)
    {
        var options = CSharpParseOptions.Default.WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "MoqStatic.Generated")]);
        var service = CSharpCompilation.Create("Service",
            [CSharpSyntaxTree.ParseText(source, options, "Service.cs")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create([new CallGenerator().AsSourceGenerator()],
            [new File("MoqStatic.sources", "Tests.cs"), new File("Tests.cs", tests)], options);
        driver.RunGeneratorsAndUpdateCompilation(service, out var output, out var diagnostics);
        var errors = diagnostics.Concat(output.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0) throw new InvalidOperationException(string.Join("\n", errors.Select(d => d.ToString())));

        var hooks = output.GetTypeByMetadataName("MoqStatic.Generated.Hooks_Service");
        if (hooks == null) return [];

        var members = hooks.GetMembers();
        var methods = members.OfType<IMethodSymbol>().Where(m => m.Name.StartsWith("Intercept")).ToArray();
        if (methods.Length == 0 ||
            members.OfType<IFieldSymbol>().Count(f => f.Name.StartsWith("Key")) != methods.Length ||
            members.OfType<IFieldSymbol>().Count(f => f.Name.StartsWith("Slot")) != methods.Length)
            throw new InvalidOperationException("Expected one key and slot per interceptor and no empty bridges.");
        return methods;
    }

    private sealed class File(string path, string contents) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(contents, Encoding.UTF8);
    }
}
