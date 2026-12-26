using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace MoqStatic;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InterceptionAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor InvalidExpression = new(
        "MOQS001", "Invalid interception expression",
        "Use MoqStaticRoot.Intercept(() => receiver.Method(...)) with a direct method call",
        "MoqStatic", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidMatcher = new(
        "MOQS004", "Invalid parameter matcher",
        "Use Param.{0}<T> directly in a MoqStatic setup with the exact parameter type",
        "MoqStatic", DiagnosticSeverity.Error, true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [InvalidExpression, InvalidMatcher];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var root = start.Compilation.GetTypeByMetadataName("MoqStatic.Generated.MoqStaticRoot");
            if (root == null) return;
            var param = start.Compilation.GetTypeByMetadataName("MoqStatic.Generated.Param");

            start.RegisterOperationAction(ctx =>
            {
                var call = (IInvocationOperation)ctx.Operation;
                if (call.Syntax is not InvocationExpressionSyntax syntax) return;
                var method = call.TargetMethod;
                if (method.Name == "Intercept" && SymbolEqualityComparer.Default.Equals(method.ContainingType, root))
                {
                    if (InterceptionRules.Body(syntax) is not { } body ||
                        call.SemanticModel?.GetOperation(body, ctx.CancellationToken) is not IInvocationOperation target ||
                        !InterceptionRules.MatchesReturnType(method, target.TargetMethod))
                        ctx.ReportDiagnostic(Diagnostic.Create(InvalidExpression, syntax.GetLocation()));
                }
                else if (InterceptionRules.IsMatcher(method, param) && !IsDirectMatcher(call, root, ctx.CancellationToken))
                    ctx.ReportDiagnostic(Diagnostic.Create(InvalidMatcher, syntax.GetLocation(), method.Name));
            }, OperationKind.Invocation);
        });
    }

    private static bool IsDirectMatcher(IInvocationOperation matcher, INamedTypeSymbol root, CancellationToken token)
    {
        var parent = matcher.Parent is IArgumentOperation argument ? argument.Parent : matcher.Parent;
        return parent is IInvocationOperation target &&
            target.Syntax.Parent is ParenthesizedLambdaExpressionSyntax { Parent.Parent.Parent: InvocationExpressionSyntax setup } &&
            matcher.SemanticModel?.GetOperation(setup, token) is IInvocationOperation { TargetMethod.Name: "Intercept" } outer &&
            SymbolEqualityComparer.Default.Equals(outer.TargetMethod.ContainingType, root) &&
            InterceptionRules.DirectMatchers(target).Any(pair => pair.Matcher.Syntax == matcher.Syntax);
    }
}
