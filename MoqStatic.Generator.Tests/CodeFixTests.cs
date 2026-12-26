using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using MoqStatic.CodeFixes;

namespace MoqStatic.Generator.Tests;

public class CodeFixTests
{
    private const string Setup = "MoqStaticRoot.Intercept(() => service.Read(42))";
    private const string Mock = Setup + ".Returns(7)";
    private const string VoidMock = "MoqStaticRoot.Intercept(() => service.Clear())";

    [Test]
    [Arguments("var active = " + Mock + "; active.Verify();", Mock)]
    [Arguments(Mock + ";", Mock)]
    [Arguments("_ = " + Mock + ";", Mock)]
    [Arguments("int mock = 1; " + VoidMock + ".Callback(() => { });", VoidMock + ".Callback(() => { })")]
    [Arguments("var active = " + Mock + ".Callback(() => { });", Mock + ".Callback(() => { })")]
    public async Task MissingUsing_FixesOneScopeAndPreservesTheChain(string body, string expected)
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, body);
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo("MOQS005");
        await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);

        var changed = await Apply(document, diagnostic, new MissingUsingCodeFixProvider());

        var root = await changed.GetSyntaxRootAsync();
        var declaration = root!.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Single(s => s.UsingKeyword.IsKind(SyntaxKind.UsingKeyword));
        var initializer = declaration.Declaration.Variables.Single().Initializer!.Value;
        await Assert.That(initializer.IsEquivalentTo(SyntaxFactory.ParseExpression(expected))).IsTrue();
        await Assert.That((await Diagnostics(changed)).Length).IsEqualTo(0);
    }

    [Test]
    public async Task FixAll_DroppedScopesInOneBlock_GetDistinctAvailableNames()
    {
        using var workspace = new AdhocWorkspace();
        var input = CreateDocument(workspace, $"int mock = 1;\n{Mock};\n_ = {VoidMock};");
        if (!workspace.TryApplyChanges(input.Project.Solution))
            throw new InvalidOperationException("Failed to load the test solution.");
        var document = workspace.CurrentSolution.GetDocument(input.Id)!;
        var diagnostics = await Diagnostics(document);
        await Assert.That(diagnostics.Length).IsEqualTo(2);
        await Assert.That(diagnostics.All(d => d.Id == "MOQS005")).IsTrue();

        var provider = new MissingUsingCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Document, "MOQS005",
            provider.FixableDiagnosticIds, new DocumentDiagnostics(document.Id, diagnostics), CancellationToken.None);
        var action = await provider.GetFixAllProvider().GetFixAsync(context);
        await Assert.That(action).IsNotNull();
        var changed = await Apply(document, action!);

        var root = await changed.GetSyntaxRootAsync();
        var names = root!.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Where(s => s.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
            .Select(s => s.Declaration.Variables.Single().Identifier.ValueText).ToArray();
        await Assert.That(names.Length).IsEqualTo(2);
        await Assert.That(names.Append("mock").Distinct().Count()).IsEqualTo(3);
        await Assert.That((await Diagnostics(changed)).Length).IsEqualTo(0);
    }

    [Test]
    public async Task SeparateAssignment_WarnsWithoutChangingTheAssignment()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, $"MockScope active; active = {Mock}; active.Verify();");
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo("MOQS005");
        var actions = await GetActions(document, diagnostic, new MissingUsingCodeFixProvider());
        await Assert.That(actions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ReassignedLocal_DoesNotOfferReadOnlyUsingDeclaration()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, $"var active = {Mock}; active = null!;");
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo("MOQS005");
        var actions = await GetActions(document, diagnostic, new MissingUsingCodeFixProvider());
        await Assert.That(actions.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("using var active = " + Mock + ";")]
    [Arguments("using var active = " + Mock + "; active.Callback(() => { });")]
    [Arguments("var active = " + Mock + "; using (active) { active.Verify(); }")]
    [Arguments("using (var active = " + VoidMock + ") { active.Verify(); }")]
    [Arguments("var active = " + Mock + "; active.Dispose();")]
    [Arguments("var active = " + Mock + "; active?.Dispose();")]
    [Arguments("MockScope active; active = " + Mock + "; active.Restore();")]
    [Arguments("var active = " + Mock + "; using var owner = active;")]
    [Arguments("MockScope Make() { var active = " + Mock + "; return active; } using var value = Make();")]
    [Arguments("var active = " + Mock + "; active.Restore();")]
    [Arguments("var setup = " + Setup + ";")]
    [Arguments("var setup = " + Setup + ".Callback(() => { });")]
    [Arguments("MockScope Make() => " + Mock + "; using var active = Make();")]
    public async Task SetupOrManagedLifetime_ProducesNoWarning(string body)
    {
        using var workspace = new AdhocWorkspace();
        await Assert.That((await Diagnostics(CreateDocument(workspace, body))).Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("() => { return service.Read(42); }", "MOQS001", "service.Read(42)")]
    [Arguments("() => (service.Read(42))", "MOQS001", "service.Read(42)")]
    [Arguments("() => service.Read(Param.Any<short>())", "MOQS004", "service.Read(Param.Any<int>())")]
    public async Task InterceptionFix_ProducesValidDirectCall(string lambda, string id, string expected)
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, $"using var mock = MoqStaticRoot.Intercept({lambda}).Returns(7);");
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo(id);

        var changed = await Apply(document, diagnostic, new InterceptionCodeFixProvider());

        var root = await changed.GetSyntaxRootAsync();
        var body = root!.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().Single().Body;
        await Assert.That(body.IsEquivalentTo(SyntaxFactory.ParseExpression(expected))).IsTrue();
        await Assert.That((await Diagnostics(changed)).Length).IsEqualTo(0);
    }

    [Test]
    public async Task VoidSetup_PreservesCommentsWhenRemovingTheBlock()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace,
            "using var mock = MoqStaticRoot.Intercept(() => { /* keep */ service.Clear(); });");
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo("MOQS001");

        var changed = await Apply(document, diagnostic, new InterceptionCodeFixProvider());

        await Assert.That((await changed.GetTextAsync()).ToString()).Contains("/* keep */");
        await Assert.That((await Diagnostics(changed)).Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("() => { service.Clear(); return service.Read(42); }", "MOQS001")]
    [Arguments("() => service.Read(Param.Is<short>(n => n > 0))", "MOQS004")]
    public async Task InterceptionFix_DoesNotDropSideEffectsOrChangePredicates(string lambda, string id)
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, $"using var mock = MoqStaticRoot.Intercept({lambda}).Returns(7);");
        var diagnostic = (await Diagnostics(document)).Single();
        await Assert.That(diagnostic.Id).IsEqualTo(id);
        var actions = await GetActions(document, diagnostic, new InterceptionCodeFixProvider());
        await Assert.That(actions.Count).IsEqualTo(0);
    }

    private static Document CreateDocument(AdhocWorkspace workspace, string body)
    {
        var runtime = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var service = workspace.AddProject("Service", LanguageNames.CSharp)
            .WithCompilationOptions(options).AddMetadataReference(runtime)
            .AddDocument("Service.cs", """
                public class Service
                {
                    public int Read(int id) => id;
                    public void Clear() { }
                    public int Run() { Clear(); return Read(42); }
                }
                """, filePath: "Service.cs").Project;
        using var api = new StreamReader(typeof(CodeFixTests).Assembly.GetManifestResourceStream("MoqStatic.Api.cs")!);
        var tests = service.Solution.AddProject("Tests", "Tests", LanguageNames.CSharp)
            .WithCompilationOptions(options).AddMetadataReference(runtime)
            .AddProjectReference(new ProjectReference(service.Id))
            .AddDocument("Api.cs", api.ReadToEnd(), filePath: "Api.cs").Project;
        return tests.AddDocument("Tests.cs", $$"""
            using MoqStatic.Generated;
            public class Tests
            {
                public void Run(Service service)
                {
                    {{body}}
                }
            }
            """, filePath: "Tests.cs");
    }

    private static async Task<Diagnostic[]> Diagnostics(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync())!;
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0) throw new InvalidOperationException(string.Join("\n", errors.Select(d => d.ToString())));

        var analyzer = compilation.WithAnalyzers([new MissingUsingAnalyzer(), new InterceptionAnalyzer()]);
        var warnings = await analyzer.GetAnalyzerDiagnosticsAsync();
        var generator = CSharpGeneratorDriver.Create(new CallGenerator()).RunGenerators(compilation).GetRunResult();
        return [.. warnings, .. generator.Diagnostics];
    }

    private static async Task<List<CodeAction>> GetActions(Document document, Diagnostic diagnostic, CodeFixProvider provider)
    {
        var actions = new List<CodeAction>();
        var context = new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None);
        await provider.RegisterCodeFixesAsync(context);
        return actions;
    }

    private static async Task<Document> Apply(Document document, Diagnostic diagnostic, CodeFixProvider provider)
    {
        var action = (await GetActions(document, diagnostic, provider)).Single();
        return await Apply(document, action);
    }

    private static async Task<Document> Apply(Document document, CodeAction action)
    {
        var operations = await action.GetOperationsAsync(CancellationToken.None);
        return operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
    }

    private sealed class DocumentDiagnostics(DocumentId id, IEnumerable<Diagnostic> diagnostics)
        : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken token) =>
            Task.FromResult(document.Id == id ? diagnostics : Enumerable.Empty<Diagnostic>());

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken token) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken token) =>
            Task.FromResult(project.Id == id.ProjectId ? diagnostics : Enumerable.Empty<Diagnostic>());
    }
}
