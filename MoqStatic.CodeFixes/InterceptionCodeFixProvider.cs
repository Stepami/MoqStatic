using System.Collections.Immutable;
using System.Composition;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

namespace MoqStatic.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(InterceptionCodeFixProvider)), Shared]
public sealed class InterceptionCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ["MOQS001", "MOQS004"];

    public override FixAllProvider GetFixAllProvider() => FixAllProvider.Create((context, document, diagnostics) =>
        FixAsync(document, diagnostics, context.CancellationToken));

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var changed = await FixAsync(context.Document, context.Diagnostics, context.CancellationToken).ConfigureAwait(false);
        if (changed == null) return;

        var id = context.Diagnostics[0].Id;
        var title = id == "MOQS001"
            ? "Use a direct method call in the setup"
            : "Match the declared parameter type";
        context.RegisterCodeFix(CodeAction.Create(title, _ => Task.FromResult(changed), id), context.Diagnostics);
    }

    private static async Task<Document?> FixAsync(Document document, ImmutableArray<Diagnostic> diagnostics,
        CancellationToken token)
    {
        var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
        if (root == null || model == null) return null;

        var replacements = new Dictionary<InvocationExpressionSyntax, InvocationExpressionSyntax>();
        foreach (var diagnostic in diagnostics)
        {
            if (DiagnosticLocation.FindNode(root, diagnostic) is not InvocationExpressionSyntax invocation ||
                invocation.ContainsDiagnostics || invocation.ContainsDirectives) continue;
            var replacement = diagnostic.Id switch
            {
                "MOQS001" => SimplifySetup(invocation, model, token),
                "MOQS004" => CorrectMatcher(invocation, model, token),
                _ => null
            };
            if (replacement != null) replacements[invocation] = replacement.WithAdditionalAnnotations(Formatter.Annotation);
        }

        return replacements.Count == 0 ? null : document.WithSyntaxRoot(
            root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]));
    }

    private static InvocationExpressionSyntax? SimplifySetup(InvocationExpressionSyntax setup, SemanticModel model,
        CancellationToken token)
    {
        if (setup.ArgumentList.Arguments.FirstOrDefault()?.Expression is not ParenthesizedLambdaExpressionSyntax lambda ||
            lambda.AsyncKeyword != default || model.GetSymbolInfo(setup, token).Symbol is not IMethodSymbol method)
            return null;

        var expression = lambda.Body switch
        {
            BlockSyntax { Statements.Count: 1 } block when block.Statements[0] is ReturnStatementSyntax statement => statement.Expression,
            BlockSyntax { Statements.Count: 1 } block when block.Statements[0] is ExpressionStatementSyntax statement => statement.Expression,
            ParenthesizedExpressionSyntax parentheses => parentheses.Expression,
            _ => null
        };
        while (expression is ParenthesizedExpressionSyntax parentheses)
            expression = parentheses.Expression;
        if (expression is not InvocationExpressionSyntax call ||
            model.GetOperation(call, token) is not IInvocationOperation target ||
            (target.TargetMethod.ReturnsVoid ? method.Arity != 0 :
                !SymbolEqualityComparer.Default.Equals(method.TypeArguments.FirstOrDefault(), target.TargetMethod.ReturnType)))
            return null;

        // Preserve comments attached to removed braces, parentheses, return and semicolon.
        var trivia = lambda.Body.DescendantTrivia().ToArray();
        var body = call.WithLeadingTrivia(trivia.Where(t => t.Span.End <= call.SpanStart))
            .WithTrailingTrivia(trivia.Where(t => t.SpanStart >= call.Span.End));
        var updated = setup.ReplaceNode(lambda, lambda.WithBody(body));
        return SameOverload(model, setup, updated, token) ? updated : null;
    }

    private static InvocationExpressionSyntax? CorrectMatcher(InvocationExpressionSyntax matcher, SemanticModel model,
        CancellationToken token)
    {
        if (matcher.Parent is not ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } argument ||
            call.Parent is not ParenthesizedLambdaExpressionSyntax { Parent.Parent.Parent: InvocationExpressionSyntax setup } ||
            model.GetSymbolInfo(setup, token).Symbol is not IMethodSymbol { Name: "Intercept" } intercept ||
            intercept.ContainingType.ToDisplayString() != "MoqStatic.Generated.MoqStaticRoot" ||
            model.GetOperation(matcher, token) is not IInvocationOperation { TargetMethod.Name: "Any" } any ||
            any.TargetMethod.ContainingType.ToDisplayString() != "MoqStatic.Generated.Param" ||
            model.GetOperation(argument, token) is not IArgumentOperation { Parameter: { } parameter } arg ||
            arg.Value is IConversionOperation { OperatorMethod: not null } ||
            SymbolEqualityComparer.Default.Equals(parameter.Type, any.Type)) return null;

        var name = matcher.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name as GenericNameSyntax,
            GenericNameSyntax generic => generic,
            _ => null
        };
        if (name?.TypeArgumentList.Arguments.Count != 1) return null;
        var original = name.TypeArgumentList.Arguments[0];
        if (original.DescendantTrivia().Any(t => original.Span.Contains(t.Span) && !t.IsKind(SyntaxKind.WhitespaceTrivia)))
            return null;

        var text = parameter.Type.ToMinimalDisplayString(model, original.SpanStart);
        var type = SyntaxFactory.ParseTypeName(text).WithTriviaFrom(original);
        var updated = matcher.ReplaceNode(original, type);
        return SameOverload(model, call, call.ReplaceNode(matcher, updated), token) ? updated : null;
    }

    private static bool SameOverload(SemanticModel model, InvocationExpressionSyntax before,
        InvocationExpressionSyntax after, CancellationToken token) =>
        model.GetSymbolInfo(before, token).Symbol is IMethodSymbol original &&
        SymbolEqualityComparer.Default.Equals(original,
            model.GetSpeculativeSymbolInfo(before.SpanStart, after, SpeculativeBindingOption.BindAsExpression).Symbol);
}
