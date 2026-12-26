using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace MoqStatic;

[Generator(LanguageNames.CSharp)]
public sealed class CallGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidTarget = new(
        "MOQS001", "Invalid interception target", "{0}", "MoqStatic", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var sources = context.AdditionalTextsProvider.Where(static file =>
            Path.GetFileName(file.Path) == "MoqStatic.sources" || file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));

        var calls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax,
            static (ctx, token) =>
            {
                var call = (InvocationExpressionSyntax)ctx.Node;
                var operation = ctx.SemanticModel.GetOperation(call, token) as IInvocationOperation;
                var location = ctx.SemanticModel.GetInterceptableLocation(call, token);
                return operation == null || location == null ? null :
                    new Call(call, operation.TargetMethod, location);
            }).Where(static call => call != null).Select(static (call, _) => call!);

        context.RegisterSourceOutput(context.CompilationProvider.Combine(calls.Collect()).Combine(sources.Collect()),
            static (ctx, input) =>
            {
                var (compilation, invocations) = input.Left;
                var manifest = input.Right.FirstOrDefault(f => Path.GetFileName(f.Path) == "MoqStatic.sources");
                if (manifest == null)
                    EmitTests(ctx, compilation, invocations);
                else
                    EmitService(ctx, compilation, invocations, manifest, input.Right);
            });
    }

    private sealed class Call(InvocationExpressionSyntax syntax, IMethodSymbol method, InterceptableLocation location)
    {
        internal InvocationExpressionSyntax Syntax { get; } = syntax;
        internal IMethodSymbol Method { get; } = method;
        internal string Attribute => location.GetInterceptsLocationAttributeSyntax();
    }

    private static InvocationExpressionSyntax? Body(InvocationExpressionSyntax setup) =>
        setup.ArgumentList.Arguments.FirstOrDefault()?.Expression is ParenthesizedLambdaExpressionSyntax
            { Body: InvocationExpressionSyntax body } ? body : null;

    private static string? Name(InvocationExpressionSyntax? call) => call?.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null
    };

    // The referenced project builds first, before the test types can be bound. Only collect candidate names here.
    private static void EmitService(SourceProductionContext ctx, Compilation compilation, IEnumerable<Call> calls,
        AdditionalText manifest, IEnumerable<AdditionalText> files)
    {
        const string define = "#define ";
        var lines = manifest.GetText(ctx.CancellationToken)!.Lines.Select(l => l.ToString()).ToArray();
        var paths = new HashSet<string>(lines);
        var options = new CSharpParseOptions(preprocessorSymbols: lines
            .Where(l => l.StartsWith(define, StringComparison.Ordinal)).Select(l => l.Substring(define.Length)));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => paths.Contains(f.Path)))
        {
            var tree = CSharpSyntaxTree.ParseText(file.GetText(ctx.CancellationToken)!, options, file.Path,
                cancellationToken: ctx.CancellationToken);
            foreach (var setup in tree.GetRoot(ctx.CancellationToken).DescendantNodes().OfType<InvocationExpressionSyntax>())
                if (Name(setup) == "Intercept" && Name(Body(setup)) is { } name)
                    names.Add(name);
        }

        if (names.Count == 0) return;
        var code = new StringBuilder(Header);
        code.AppendLine($"    public static class {Bridge(compilation.Assembly)}\n    {{");
        var index = 0;
        foreach (var group in calls.Where(c => names.Contains(c.Method.Name)).GroupBy(c => Signature(c.Method)))
        {
            var method = group.First().Method;
            if (!Supported(method)) continue;
            var shape = new Shape(method);
            var id = index++;
            code.AppendLine($$"""
                        public const string Key{{id}} = {{SymbolDisplay.FormatLiteral(group.Key, true)}};
                        public static readonly global::System.Threading.AsyncLocal<global::System.Func<{{shape.ArgsType}}, (bool, {{shape.Result}})>> Slot{{id}} = new();

                        {{string.Join("\n        ", group.Select(c => c.Attribute))}}
                        internal static {{shape.Result}} Intercept{{id}}({{shape.Parameters}})
                        {
                            if (Slot{{id}}.Value is { } handler && handler({{shape.ArgsValue}}) is (true, var result))
                                return result;
                            return {{shape.Original}};
                        }
                """);
        }
        ctx.AddSource("MoqStatic.g.cs", code.AppendLine("    }\n}").ToString());
    }

    // Bind the actual overload, receiver, type arguments and optional parameters in the test compilation.
    private static void EmitTests(SourceProductionContext ctx, Compilation compilation, IEnumerable<Call> calls)
    {
        var bySyntax = calls.ToDictionary(c => c.Syntax);
        var setups = bySyntax.Values.Where(c => c.Method.Name == "Intercept" &&
            c.Method.ContainingType.ToDisplayString() == "MoqStaticGenerated.MoqStatic").ToArray();
        if (setups.Length == 0) return;
        var slots = compilation.SourceModule.ReferencedAssemblySymbols
            .Select(a => a.GetTypeByMetadataName("MoqStaticGenerated." + Bridge(a)))
            .Where(t => t != null)
            .SelectMany(t => t!.GetMembers().OfType<IFieldSymbol>())
            .Where(f => f.IsConst && f.Name.StartsWith("Key", StringComparison.Ordinal))
            .ToLookup(f => (string)f.ConstantValue!, f => f.ContainingType.Name + ".Slot" + f.Name.Substring(3));

        var code = new StringBuilder(Header);
        code.AppendLine("    internal static class Bindings\n    {");
        for (var i = 0; i < setups.Length; i++)
        {
            var setup = setups[i];
            if (Body(setup.Syntax) is not { } body || !bySyntax.TryGetValue(body, out var call) ||
                !Supported(call.Method) || !SymbolEqualityComparer.Default.Equals(call.Method.ReturnType, setup.Method.TypeArguments[0]))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidTarget, setup.Syntax.GetLocation(),
                    "Use MoqStatic.Intercept(() => receiver.Method(...)) with a direct, value-returning call."));
                continue;
            }

            var targets = slots[Signature(call.Method)].ToArray();
            if (targets.Length == 0)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidTarget, body.GetLocation(),
                    $"No matching interceptable call to '{call.Method}' in a referenced project."));
                continue;
            }

            var shape = new Shape(call.Method);
            code.AppendLine($$"""

                        {{setup.Attribute}}
                        internal static Setup<{{shape.Result}}> Start{{i}}(global::System.Func<{{shape.Result}}> call)
                            => Setup<{{shape.Result}}>.Capture(call);

                        {{call.Attribute}}
                        internal static {{shape.Result}} Bind{{i}}({{shape.Parameters}})
                            => Setup<{{shape.Result}}>.Bind<{{shape.ArgsType}}>(
                                args => {{shape.Match}}, {{string.Join(", ", targets)}});
                """);
        }
        ctx.AddSource("MoqStatic.Bindings.g.cs", code.AppendLine("    }\n}").ToString());
    }

    private static string Bridge(IAssemblySymbol assembly) =>
        "Hooks_" + new string(assembly.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static string TypeName(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static string Signature(IMethodSymbol method) =>
        $"{TypeName(method.ContainingType)}.{method.Name}<{string.Join(",", method.TypeArguments.Select(TypeName))}>" +
        $"({string.Join(",", method.Parameters.Select(p => p.RefKind + " " + TypeName(p.Type)))})";

    private static bool Supported(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary && !method.ReturnsVoid && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
        method.DeclaredAccessibility == Accessibility.Public && (method.IsStatic || !method.ContainingType.IsValueType) &&
        Usable(method.ContainingType) && Usable(method.ReturnType) && method.TypeArguments.All(Usable) &&
        method.Parameters.All(p => p.RefKind == RefKind.None && Usable(p.Type));

    private static bool Usable(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => Usable(array.ElementType),
        INamedTypeSymbol named => named.DeclaredAccessibility == Accessibility.Public && !named.IsRefLikeType &&
            (named.ContainingType == null || Usable(named.ContainingType)) && named.TypeArguments.All(Usable),
        _ => false
    };

    private sealed class Shape
    {
        internal readonly string Result, Parameters, ArgsType, ArgsValue, Match, Original;

        internal Shape(IMethodSymbol method)
        {
            Result = TypeName(method.ReturnType);
            var types = method.Parameters.Select(p => p.Type).ToList();
            if (!method.IsStatic) types.Insert(0, method.ContainingType);
            var hasReceiver = !method.IsStatic || method.IsExtensionMethod;
            var args = types.Select((_, i) => "a" + i).ToArray();
            Parameters = (hasReceiver ? "this " : "") + string.Join(", ", types.Select((t, i) => TypeName(t) + " " + args[i]));
            var receiver = method.IsStatic ? TypeName(method.ContainingType) : "a0";
            var generic = method.IsGenericMethod ? "<" + string.Join(", ", method.TypeArguments.Select(TypeName)) + ">" : "";
            Original = $"{receiver}.@{method.Name}{generic}({string.Join(", ", args.Skip(method.IsStatic ? 0 : 1))})";

            ArgsType = types.Count switch
            {
                0 => "global::System.ValueTuple",
                1 => $"global::System.ValueTuple<{TypeName(types[0])}>",
                _ => "(" + string.Join(", ", types.Select(TypeName)) + ")"
            };
            ArgsValue = types.Count switch
            {
                0 => "default",
                1 => $"new {ArgsType}(a0)",
                _ => "(" + string.Join(", ", args) + ")"
            };
            Match = types.Count == 0 ? "true" : string.Join(" && ", types.Select((t, i) =>
                i == 0 && hasReceiver && t.IsReferenceType
                    ? "global::System.Object.ReferenceEquals(args.Item1, a0)"
                    : $"global::System.Collections.Generic.EqualityComparer<{TypeName(t)}>.Default.Equals(args.Item{i + 1}, a{i})"));
        }
    }

    private const string Header = """
        // <auto-generated/>
        #nullable disable
        namespace System.Runtime.CompilerServices
        {
            [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]
            file sealed class InterceptsLocationAttribute : global::System.Attribute
            {
                public InterceptsLocationAttribute(int version, string data) { }
            }
        }

        namespace MoqStaticGenerated
        {

        """;
}
