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

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MissingUsingCodeFixProvider)), Shared]
public sealed class MissingUsingCodeFixProvider : CodeFixProvider
{
    private const string Id = "MOQS005";

    public override ImmutableArray<string> FixableDiagnosticIds => [Id];

    public override FixAllProvider GetFixAllProvider() => FixAllProvider.Create((context, document, diagnostics) =>
        FixAsync(document, diagnostics, context.CancellationToken));

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var changed = await FixAsync(context.Document, context.Diagnostics, context.CancellationToken).ConfigureAwait(false);
        if (changed == null) return;

        context.RegisterCodeFix(CodeAction.Create("Dispose the mock with a using declaration",
            _ => Task.FromResult(changed), Id), context.Diagnostics);
    }

    private static async Task<Document?> FixAsync(Document document, ImmutableArray<Diagnostic> diagnostics,
        CancellationToken token)
    {
        var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
        if (root == null || model == null) return null;

        // A batch shares the original syntax tree. Reserve names before applying any edits.
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        var edits = new Dictionary<StatementSyntax, string?>();
        foreach (var diagnostic in diagnostics.OrderBy(d => d.Location.SourceSpan.Start))
        {
            token.ThrowIfCancellationRequested();
            var statement = DiagnosticLocation.FindNode(root, diagnostic)?.FirstAncestorOrSelf<StatementSyntax>();
            if (statement == null || statement.ContainsDirectives ||
                statement.Parent is not (BlockSyntax or GlobalStatementSyntax)) continue;

            switch (statement)
            {
                case LocalDeclarationStatementSyntax { Declaration.Variables.Count: 1 } local:
                    var variable = local.Declaration.Variables[0];
                    if (local.UsingKeyword == default && variable.Initializer != null &&
                        variable.Initializer.Value is not (ConditionalExpressionSyntax or SwitchExpressionSyntax) &&
                        model.GetDeclaredSymbol(variable, token) is ILocalSymbol symbol && CanDispose(symbol.Type) &&
                        !IsReassigned(local, symbol, model, token))
                        edits[local] = null;
                    break;

                case ExpressionStatementSyntax expression:
                    var value = expression.Expression;
                    if (value is AssignmentExpressionSyntax assignment)
                    {
                        if (model.GetOperation(assignment.Left, token) is not IDiscardOperation ||
                            assignment.DescendantTrivia().Any(t => t.Span.End <= assignment.Right.SpanStart &&
                                !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia))) continue;
                        value = assignment.Right;
                    }
                    if (CanDispose(model.GetTypeInfo(value, token).Type))
                        edits[expression] = FreeName(expression, model, reserved);
                    break;
            }
        }

        if (edits.Count == 0) return null;
        return document.WithSyntaxRoot(root.ReplaceNodes(edits.Keys, (original, current) =>
            AddUsing(current, edits[original])));
    }

    private static LocalDeclarationStatementSyntax AddUsing(StatementSyntax statement, string? name)
    {
        LocalDeclarationStatementSyntax declaration;
        if (statement is LocalDeclarationStatementSyntax local)
            declaration = local.WithoutLeadingTrivia();
        else
        {
            var expression = (ExpressionStatementSyntax)statement;
            var value = expression.Expression is AssignmentExpressionSyntax discard ? discard.Right : expression.Expression;
            var binding = SyntaxFactory.VariableDeclarator(name!)
                .WithInitializer(SyntaxFactory.EqualsValueClause(value.WithoutLeadingTrivia()));
            declaration = SyntaxFactory.LocalDeclarationStatement(
                SyntaxFactory.VariableDeclaration(SyntaxFactory.IdentifierName("var")).AddVariables(binding))
                .WithSemicolonToken(expression.SemicolonToken);
        }

        return declaration.WithUsingKeyword(SyntaxFactory.Token(SyntaxKind.UsingKeyword))
            .WithTriviaFrom(statement).WithAdditionalAnnotations(Formatter.Annotation);
    }

    private static bool CanDispose(ITypeSymbol? type) =>
        type?.ToDisplayString() is "MoqStatic.Generated.MockScope" or "System.IDisposable";

    private static bool IsReassigned(LocalDeclarationStatementSyntax statement, ILocalSymbol symbol,
        SemanticModel model, CancellationToken token)
    {
        var parent = statement.Parent is GlobalStatementSyntax global ? global.Parent! : statement.Parent!;
        foreach (var id in parent.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (id.SpanStart < statement.Span.End || id.Identifier.ValueText != symbol.Name ||
                !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id, token).Symbol, symbol)) continue;
            if (id.Parent is AssignmentExpressionSyntax a && a.Left == id ||
                id.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 } or RefExpressionSyntax)
                return true;
        }
        return false;
    }

    private static string FreeName(StatementSyntax statement, SemanticModel model, HashSet<string> reserved)
    {
        var parent = statement.Parent is GlobalStatementSyntax global ? global.Parent! : statement.Parent!;
        var used = new HashSet<string>(parent.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken))
            .Select(t => t.ValueText), StringComparer.Ordinal);
        for (var index = 0; ; index++)
        {
            var name = index == 0 ? "mock" : $"mock{index}";
            if (!used.Contains(name) && model.LookupSymbols(statement.SpanStart, name: name).Length == 0 && reserved.Add(name))
                return name;
        }
    }
}
