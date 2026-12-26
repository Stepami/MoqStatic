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
                    new Call(call, operation, location);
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

    private sealed class Call(InvocationExpressionSyntax syntax, IInvocationOperation operation, InterceptableLocation location)
    {
        internal InvocationExpressionSyntax Syntax { get; } = syntax;
        internal IMethodSymbol Method => Operation.TargetMethod;
        internal IInvocationOperation Operation { get; } = operation;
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
            var handled = method.ReturnsVoid ? ".Item1" : " is (true, var result)";
            var onMatch = method.ReturnsVoid ? "return;" : "return result;";
            var fallback = method.ReturnsVoid ? shape.Original : "return " + shape.Original;
            code.AppendLine($$"""
                        public const string Key{{id}} = {{SymbolDisplay.FormatLiteral(group.Key, true)}};
                        public static readonly global::System.Threading.AsyncLocal<global::System.Func<{{shape.ArgsType}}, (bool, {{shape.Result}})>> Slot{{id}} = new();

                        {{string.Join("\n        ", group.Select(c => c.Attribute))}}
                        internal static {{shape.ReturnType}} Intercept{{id}}({{shape.Parameters}})
                        {
                            if (Slot{{id}}.Value is { } handler && handler({{shape.ArgsValue}}){{handled}})
                                {{onMatch}}
                            {{fallback}};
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
            c.Method.ContainingType.ToDisplayString() == "MoqStatic.Generated.MoqStaticRoot").ToArray();
        var anyType = compilation.GetTypeByMetadataName("MoqStatic.Generated.Param");
        var matchers = bySyntax.Values.Where(c => c.Method.Name == "Any" &&
            SymbolEqualityComparer.Default.Equals(c.Method.ContainingType, anyType)).ToDictionary(c => c.Syntax);
        if (setups.Length == 0 && matchers.Count == 0) return;
        var slots = compilation.SourceModule.ReferencedAssemblySymbols
            .Select(a => a.GetTypeByMetadataName("MoqStatic.Generated." + Bridge(a)))
            .Where(t => t != null)
            .SelectMany(t => t!.GetMembers().OfType<IFieldSymbol>())
            .Where(f => f.IsConst && f.Name.StartsWith("Key", StringComparison.Ordinal))
            .ToLookup(f => (string)f.ConstantValue!, f => f.ContainingType.Name + ".Slot" + f.Name.Substring(3));

        HashSet<string>? sourceCalls = null;
        var code = new StringBuilder(Header);
        code.AppendLine("    internal static class Bindings\n    {");
        for (var i = 0; i < setups.Length; i++)
        {
            var setup = setups[i];
            if (Body(setup.Syntax) is not { } body || !bySyntax.TryGetValue(body, out var call) ||
                !Supported(call.Method) || !MatchesReturnType(setup.Method, call.Method))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(InvalidTarget, setup.Syntax.GetLocation(),
                    "Use MoqStaticRoot.Intercept(() => receiver.Method(...)) with a direct method call."));
                continue;
            }

            var signature = Signature(call.Method);
            var targets = slots[signature].ToArray();
            var wildcards = BindMatchers(call, matchers, targets.Length == 0 ? null : code, i);
            if (targets.Length == 0)
            {
                // In the editor a project reference can be a live compilation without the test-only hooks.
                sourceCalls ??= GetSourceCalls(compilation, setups, ctx.CancellationToken);
                if (!sourceCalls.Contains(signature))
                    ctx.ReportDiagnostic(Diagnostic.Create(InvalidTarget, body.GetLocation(),
                        $"No matching interceptable call to '{call.Method}' in a referenced project."));
                continue;
            }

            var shape = new Shape(call.Method, wildcards);
            var start = call.Method.ReturnsVoid
                ? $"MockScope Start{i}(global::System.Action call) => MoqStaticRoot.CaptureVoid(call);"
                : $"Setup<{shape.Result}> Start{i}(global::System.Func<{shape.Result}> call) => Setup<{shape.Result}>.Capture(call);";
            var methodName = SymbolDisplay.FormatLiteral(call.Method.ContainingType.Name + "." + call.Method.Name, true);
            code.AppendLine($$"""

                        {{setup.Attribute}}
                        internal static {{start}}

                        {{call.Attribute}}
                        internal static {{shape.ReturnType}} Bind{{i}}({{shape.Parameters}})
                            => Setup<{{shape.Result}}>.Bind<{{shape.ArgsType}}>(
                                {{methodName}}, args => {{shape.Match}}, {{string.Join(", ", targets)}});
                """);
        }
        foreach (var invalid in matchers.Values)
            ctx.ReportDiagnostic(Diagnostic.Create(InvalidTarget, invalid.Syntax.GetLocation(),
                "Use Param.Any<T>() directly in a MoqStatic setup with the exact parameter type."));

        ctx.AddSource("MoqStatic.Bindings.g.cs", code.AppendLine("    }\n}").ToString());
    }

    private static HashSet<string> GetSourceCalls(Compilation compilation, Call[] setups, CancellationToken token)
    {
        var names = new HashSet<string?>(setups.Select(s => Name(Body(s.Syntax))), StringComparer.Ordinal);
        var signatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in compilation.References.OfType<CompilationReference>())
        {
            if (reference.Compilation is not CSharpCompilation project) continue;
            foreach (var tree in project.SyntaxTrees)
            {
                token.ThrowIfCancellationRequested();
                SemanticModel? model = null;
                foreach (var call in tree.GetRoot(token).DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (!names.Contains(Name(call))) continue;
                    model ??= project.GetSemanticModel(tree);
                    if (model.GetOperation(call, token) is IInvocationOperation op &&
                        Supported(op.TargetMethod) && model.GetInterceptableLocation(call, token) != null)
                        signatures.Add(Signature(op.TargetMethod));
                }
            }
        }
        return signatures;
    }

    private static bool MatchesReturnType(IMethodSymbol setup, IMethodSymbol target) =>
        target.ReturnsVoid ? setup.Arity == 0 :
        setup.Arity == 1 && SymbolEqualityComparer.Default.Equals(target.ReturnType, setup.TypeArguments[0]);

    private static HashSet<int> BindMatchers(Call call, Dictionary<InvocationExpressionSyntax, Call> matchers,
        StringBuilder? code, int setupIndex)
    {
        var wildcards = new HashSet<int>();
        void Bind(IOperation? value, ITypeSymbol parameterType, int index)
        {
            if (value is not IInvocationOperation { Syntax: InvocationExpressionSyntax syntax } ||
                !matchers.TryGetValue(syntax, out var matcher) ||
                !SymbolEqualityComparer.Default.Equals(matcher.Method.ReturnType, parameterType)) return;

            matchers.Remove(syntax);
            wildcards.Add(index);
            code?.AppendLine($$"""

                        {{matcher.Attribute}}
                        internal static {{TypeName(matcher.Method.ReturnType)}} Any{{setupIndex}}_{{index}}() => default;
                """);
        }

        // Named arguments are in evaluation order. Extension receivers already occupy ordinal zero.
        Bind(call.Operation.Instance, call.Method.ContainingType, 0);
        foreach (var argument in call.Operation.Arguments)
            if (argument.Parameter is { } parameter)
                Bind(argument.Value, parameter.Type, parameter.Ordinal + (call.Method.IsStatic ? 0 : 1));

        return wildcards;
    }

    private static string Bridge(IAssemblySymbol assembly) =>
        "Hooks_" + new string(assembly.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static string TypeName(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static string Signature(IMethodSymbol method) =>
        $"{TypeName(method.ContainingType)}.{method.Name}<{string.Join(",", method.TypeArguments.Select(TypeName))}>" +
        $"({string.Join(",", method.Parameters.Select(p => p.RefKind + " " + TypeName(p.Type)))})";

    private static bool Supported(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary && !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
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
        internal readonly string ReturnType, Result, Parameters, ArgsType, ArgsValue, Match, Original;

        internal Shape(IMethodSymbol method, HashSet<int>? wildcards = null)
        {
            ReturnType = TypeName(method.ReturnType);
            Result = method.ReturnsVoid ? "global::System.ValueTuple" : ReturnType;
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
            if (wildcards == null)
            {
                Match = "true";
                return;
            }

            var checks = new List<string>();
            for (var i = 0; i < types.Count; i++)
            {
                if (wildcards.Contains(i)) continue;
                checks.Add(i == 0 && hasReceiver && types[i].IsReferenceType
                    ? "global::System.Object.ReferenceEquals(args.Item1, a0)"
                    : $"global::System.Collections.Generic.EqualityComparer<{TypeName(types[i])}>.Default.Equals(args.Item{i + 1}, a{i})");
            }
            Match = checks.Count == 0 ? "true" : string.Join(" && ", checks);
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

        namespace MoqStatic.Generated
        {

        """;
}
