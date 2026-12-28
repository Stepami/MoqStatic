using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MoqStatic.Generator.Tests;

public class DesignTimeTests
{
    [Test]
    public async Task LiveProject_MatchesOnlyTheCalledOverload()
    {
        var service = Compile("Service", """
            public class Service
            {
                public int Read(int id) => id;
                public int Read(string id) => id.Length;
                public int Run() => Read(42);
            }
            """);

        var diagnostics = await Check(service.ToMetadataReference(), """
            MoqStaticRoot.Intercept(() => service.Read(Param.Any<int>())).Returns(7);
            MoqStaticRoot.Intercept(() => service.Read(Param.Is<int>(id => id > 0))).Returns(9);
            MoqStaticRoot.Intercept(() => service.Read(Param.Any<string>())).Returns(8);
            """);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS003");
        await Assert.That(diagnostics[0].GetMessage()).Contains("Service.Read(string)");
    }

    [Test]
    [Arguments("MoqStaticRoot.Intercept(() => service.Read(1) + 1);", "MOQS001")]
    [Arguments("int id = 0; MoqStaticRoot.Intercept(() => service.Update(ref id));", "MOQS002")]
    [Arguments("int id = 0; MoqStaticRoot.Intercept(() => service.Update(ref id, Param.Any<int>()));", "MOQS002")]
    [Arguments("MoqStaticRoot.Intercept(() => service.Read(Param.Is<int>(id => id > 0) + 1));", "MOQS004")]
    [Arguments("_ = Param.Any<int>();", "MOQS004")]
    [Arguments("_ = Param.Is<int>(id => id > 0);", "MOQS004")]
    public async Task LiveProject_InvalidSetup_ReportsOnlyTheExpectedError(string setup, string expectedId)
    {
        var service = Compile("Service", """
            public class Service
            {
                public int Read(int id) => id;
                public void Update(ref int id) => id++;
                public void Update(ref int id, int value) => id = value;
                public int Run() { int id = 0; Update(ref id); return Read(id); }
            }
            """);

        var diagnostics = await Check(service.ToMetadataReference(), setup);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo(expectedId);
        await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostics[0].Location.SourceTree?.FilePath).IsEqualTo("Tests.cs");
    }

    [Test]
    [Arguments("service.Source.Read()")]
    [Arguments("service.Source.DefaultRead()")]
    [Arguments("service.Load()")]
    [Arguments("service.Read()")]
    [Arguments("service.Get()")]
    public async Task LiveProject_InterfaceAndOverridableCalls_ReportOnlyUnsupportedSignature(string call)
    {
        var service = Compile("Service", """
            public interface ISource
            {
                int Read();
                int DefaultRead() => 1;
            }
            public class Base { public virtual int Get() => 0; }
            public abstract class Service : Base
            {
                public ISource Source => null!;
                public abstract int Load();
                public virtual int Read() => 1;
                public override int Get() => 2;
                public int Run() => Source.Read() + Source.DefaultRead() + Load() + Read() + Get();
            }
            """);

        var diagnostics = await Check(service.ToMetadataReference(),
            $"MoqStaticRoot.Intercept(() => {call}).Returns(7);");

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS002");
        await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
        await Assert.That(diagnostics[0].Location.SourceTree?.GetText().ToString(diagnostics[0].Location.SourceSpan))
            .IsEqualTo(call);
    }

    [Test]
    public async Task LiveProject_StaticExtensionNonVirtualAndSealedCalls_AreSupported()
    {
        var service = Compile("Service", """
            public interface ISource { }
            public static class Extensions { public static int Read(this ISource source) => 1; }
            public class Base { public virtual int Get() => 0; }
            public sealed class Closed : Base { public override int Get() => 1; }
            public class Service : Base
            {
                public static int Create() => 1;
                public int Read() => 2;
                public sealed override int Get() => 3;
                public int Run(ISource source, Closed other) =>
                    Create() + source.Read() + Read() + Get() + other.Get();
            }
            """);

        var diagnostics = await Check(service.ToMetadataReference(), """
            ISource source = null!;
            var other = new Closed();
            MoqStaticRoot.Intercept(() => Service.Create()).Returns(7);
            MoqStaticRoot.Intercept(() => source.Read()).Returns(7);
            MoqStaticRoot.Intercept(() => service.Read()).Returns(7);
            MoqStaticRoot.Intercept(() => service.Get()).Returns(7);
            MoqStaticRoot.Intercept(() => other.Get()).Returns(7);
            """);

        await Assert.That(diagnostics.Length).IsEqualTo(0);
    }

    [Test]
    public async Task LiveProject_SharedTransitiveDependency_ReportsOnlyTheMissingCall()
    {
        var leaf = Compile("Domain", "public class Entity { public System.Guid Id() => System.Guid.NewGuid(); }");
        var left = Compile("Left", "").AddReferences(leaf.ToMetadataReference());
        var right = Compile("Right", "").AddReferences(leaf.ToMetadataReference());
        var service = Compile("Service", "public class Service {}")
            .AddReferences(left.ToMetadataReference(), right.ToMetadataReference());

        var diagnostics = await Check(service.ToMetadataReference(), """
            MoqStaticRoot.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty);
            MoqStaticRoot.Intercept(() => Guid.Parse("missing")).Returns(Guid.Empty);
            """);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS003");
        await Assert.That(diagnostics[0].GetMessage()).Contains("Guid.Parse");
    }

    [Test]
    public async Task CompiledReference_RequiresInstrumentedAssembly()
    {
        var service = Compile("Service", "public class Service { public System.Guid Run() => System.Guid.NewGuid(); }");
        const string setup = "MoqStaticRoot.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty);";
        await Assert.That((await Check(service.ToMetadataReference(), setup)).Length).IsEqualTo(0);

        using var buffer = new MemoryStream();
        await Assert.That(service.Emit(buffer).Success).IsTrue();
        var diagnostics = await Check(MetadataReference.CreateFromImage(buffer.ToArray()), setup);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS003");
    }

    [Test]
    public async Task LinkedApi_CaptureVoidIsUnavailableToConsumers()
    {
        var tests = Compile("Tests", """
            using MoqStatic.Generated;
            public class Tests
            {
                public void Run() => MoqStaticRoot.CaptureVoid(() => { });
            }
            """).AddSyntaxTrees(ReadApi());

        var errors = tests.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors.Length).IsEqualTo(1);
        await Assert.That(errors[0].Id).IsEqualTo("CS0117");
    }

    private static SyntaxTree ReadApi()
    {
        using var api = new StreamReader(typeof(DesignTimeTests).Assembly.GetManifestResourceStream("MoqStatic.Api.cs")!);
        return CSharpSyntaxTree.ParseText(api.ReadToEnd(), path: "Api.cs");
    }

    private static async Task<Diagnostic[]> Check(MetadataReference service, string setup)
    {
        var tests = Compile("Tests", $$"""
            using System;
            using MoqStatic.Generated;
            public class Tests
            {
                public void Run(Service service)
                {
                    {{setup}}
                }
            }
            """).AddReferences(service).AddSyntaxTrees(ReadApi());

        var errors = tests.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0) throw new InvalidOperationException(string.Join("\n", errors.Select(d => d.ToString())));
        var result = CSharpGeneratorDriver.Create(new CallGenerator()).RunGenerators(tests).GetRunResult();
        var diagnostics = await tests.WithAnalyzers([new InterceptionAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        return [.. result.Diagnostics, .. diagnostics];
    }

    private static CSharpCompilation Compile(string name, string source) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source, path: name + ".cs")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
