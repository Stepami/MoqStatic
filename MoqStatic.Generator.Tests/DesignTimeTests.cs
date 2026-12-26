using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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

        var diagnostics = Check(service.ToMetadataReference(), """
            MoqStaticRoot.Intercept(() => service.Read(Param.Any<int>())).Returns(7);
            MoqStaticRoot.Intercept(() => service.Read(Param.Any<string>())).Returns(8);
            """);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS001");
        await Assert.That(diagnostics[0].GetMessage()).Contains("Service.Read(string)");
    }

    [Test]
    public async Task CompiledReference_RequiresInstrumentedAssembly()
    {
        var service = Compile("Service", "public class Service { public System.Guid Run() => System.Guid.NewGuid(); }");
        const string setup = "MoqStaticRoot.Intercept(() => Guid.NewGuid()).Returns(Guid.Empty);";
        await Assert.That(Check(service.ToMetadataReference(), setup).Length).IsEqualTo(0);

        using var buffer = new MemoryStream();
        await Assert.That(service.Emit(buffer).Success).IsTrue();
        var diagnostics = Check(MetadataReference.CreateFromImage(buffer.ToArray()), setup);

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo("MOQS001");
    }

    private static Diagnostic[] Check(MetadataReference service, string setup)
    {
        using var api = new StreamReader(typeof(DesignTimeTests).Assembly.GetManifestResourceStream("MoqStatic.Api.cs")!);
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
            """).AddReferences(service).AddSyntaxTrees(CSharpSyntaxTree.ParseText(api.ReadToEnd(), path: "Api.cs"));

        var errors = tests.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0) throw new InvalidOperationException(string.Join("\n", errors.Select(d => d.ToString())));
        var result = CSharpGeneratorDriver.Create(new CallGenerator()).RunGenerators(tests).GetRunResult();
        return result.Diagnostics.ToArray();
    }

    private static CSharpCompilation Compile(string name, string source) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source, path: name + ".cs")],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
